using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AdbToolkit.Models;
using AdbToolkit.Resources;

namespace AdbToolkit.Services;

public record AdbResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0;

    public string Combined => string.IsNullOrWhiteSpace(StdErr) ? StdOut : $"{StdOut}{Environment.NewLine}{StdErr}";
}

/// <summary>
/// adb.exe 的进程级封装。所有功能只通过 adb 命令实现，不依赖其他外部工具。
/// </summary>
public partial class AdbService
{
    public string AdbPath { get; set; } = "adb";

    /// <summary>未显式传入 CancellationToken 时的默认命令超时，防止 adb daemon 卡死导致 UI 永久挂起。</summary>
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(60);

    /// <summary>跟踪由本实例启动的所有活动子进程，退出应用或系统注销时统一清理。</summary>
    private readonly ConcurrentDictionary<int, Process> _activeProcesses = new();

    [GeneratedRegex(@"^(\S+)\s+(device|offline|unauthorized|recovery|bootloader|sideload)")]
    private static partial Regex DeviceLineRegex();

    [GeneratedRegex(@"(\w+):([^\s]+)")]
    private static partial Regex DevicePropRegex();

    [GeneratedRegex(@"^(\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\s+(\d+)\s+(\d+)\s+([VDIWEF])\s+(.+?)\s*:\s(.*)$")]
    internal static partial Regex LogcatLineRegex();

    [GeneratedRegex(@"^\[(.+?)\]:\s\[(.*)\]$")]
    private static partial Regex GetPropLineRegex();

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\s+(\S+)\s+\(")]
    private static partial Regex DropBoxLineRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9._-]+$")]
    private static partial Regex SafeTokenRegex();

    [GeneratedRegex(@"^\d{2,5}x\d{2,5}$")]
    private static partial Regex ScreenSizeRegex();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    /// <summary>结束所有仍在本服务跟踪下的子进程树（应用退出/关机时调用）。</summary>
    public void KillAllActiveProcesses()
    {
        foreach (var kv in _activeProcesses.ToArray())
        {
            try
            {
                if (!kv.Value.HasExited)
                    kv.Value.Kill(entireProcessTree: true);
            }
            catch { /* 进程可能已结束 */ }
            finally
            {
                _activeProcesses.TryRemove(kv.Key, out _);
            }
        }
    }

    private void TrackProcess(Process process)
    {
        try { _activeProcesses[process.Id] = process; }
        catch { /* 进程已退出 */ }
    }

    private void UntrackProcess(Process process)
    {
        try { _activeProcesses.TryRemove(process.Id, out _); }
        catch { }
    }

    /// <summary>解析前台应用：dumpsys 输出中形如 "包名/Activity" 的组件 token。</summary>
    internal static ForegroundInfo? ExtractForeground(string rawOutput, string source)
    {
        foreach (var rawToken in rawOutput.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // 去掉窗口行尾部粘连的 "}:" 等
            var token = rawToken.TrimEnd('}', ')', ':', ',', ';');
            var idx = token.IndexOf('/');
            if (idx <= 0) continue;
            var pkg = token[..idx];
            // 包名至少含一个点；排除 "Window{"、"u0"、"A=10345:com.x"（Android 12+ topResumedActivity 附加字段）等噪音
            if (!pkg.Contains('.') || pkg.Contains('{') || pkg.Contains(':') || pkg.Contains('=')) continue;
            var act = token[(idx + 1)..];
            if (act.Length == 0) continue;
            return new ForegroundInfo(pkg, token, source);
        }
        return null;
    }

    /// <summary>
    /// 获取当前前台应用与页面。两级探测：
    /// 1) Activity 栈顶（topResumedActivity / mResumedActivity / 老版本 mFocusedActivity）
    /// 2) 兜底：焦点窗口 mCurrentFocus（弹窗/对话框场景）
    /// </summary>
    public async Task<ForegroundInfo?> GetForegroundAsync(string serial, CancellationToken ct = default)
    {
        var act = await RunShellAsync(
            "dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity|mFocusedActivity'",
            serial, ct);
        var fg = ExtractForeground(act.StdOut, "Activity");
        if (fg != null) return fg;

        var win = await RunShellAsync("dumpsys window | grep mCurrentFocus", serial, ct);
        return ExtractForeground(win.StdOut, "Window");
    }

    /// <summary>
    /// 获取当前所有可见窗口（含 SystemUI/桌面等系统窗口）。
    /// 依据：窗口有 Surface（mHasSurface=true）且视图可见（mViewVisibility=0x0）。
    /// </summary>
    public async Task<List<ForegroundInfo>> GetVisibleWindowsAsync(string serial, CancellationToken ct = default)
    {
        const string grep = "grep -E 'Window #[0-9]+|mHasSurface=true|mViewVisibility=0x0'";

        var r = await RunShellAsync($"dumpsys window windows | {grep}", serial, ct);
        var list = ParseVisibleWindows(r.StdOut);
        if (list.Count == 0)
        {
            // 兜底：老版本或子命令不可用时直接 dump 全量窗口
            var r2 = await RunShellAsync($"dumpsys window | {grep}", serial, ct);
            list = ParseVisibleWindows(r2.StdOut);
        }
        return list;
    }

    internal static List<ForegroundInfo> ParseVisibleWindows(string output)
    {
        var result = new List<ForegroundInfo>();
        string? currentLine = null;
        var hasSurface = false;
        var viewVisible = false;

        void Flush()
        {
            if (currentLine == null) return;
            if (hasSurface && viewVisible)
            {
                var fg = ExtractForeground(currentLine, Strings.DevMgr_SourceWindow);
                if (fg != null) result.Add(fg);
            }
            currentLine = null;
            hasSurface = false;
            viewVisible = false;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Contains("Window #") && line.Contains("Window{"))
            {
                Flush();
                currentLine = line;
            }
            else if (currentLine != null)
            {
                if (line.Contains("mHasSurface=true")) hasSurface = true;
                else if (line.Contains("mViewVisibility=0x0")) viewVisible = true;
            }
        }
        Flush();

        // dump 顺序为底层→顶层，反转后最上层窗口在前
        result.Reverse();
        return result;
    }

    /// <summary>使用 ArgumentList 安全执行 adb 命令（推荐，不受 Windows 引号解析与注入影响）。</summary>
    public Task<AdbResult> RunArgsAsync(
        IEnumerable<string> args, string? serial = null, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var psi = CreatePsiBase();
        if (!string.IsNullOrWhiteSpace(serial))
        {
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(serial);
        }
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        return RunCoreAsync(psi, ct, timeout);
    }

    /// <summary>执行 adb 命令并等待结束（兼容旧字符串参数调用）。</summary>
    public Task<AdbResult> RunAsync(string args, string? serial = null, CancellationToken ct = default)
    {
        var fullArgs = string.IsNullOrWhiteSpace(serial) ? args : $"-s {Quote(serial)} {args}";
        var psi = CreatePsi(fullArgs);
        return RunCoreAsync(psi, ct, timeout: null);
    }

    /// <summary>执行 adb shell 命令并等待结束（经 ArgumentList 传入，避免 Windows 层破坏设备端引号）。</summary>
    public Task<AdbResult> RunShellAsync(string command, string? serial = null, CancellationToken ct = default)
        => RunArgsAsync(["shell", command], serial, ct);

    private async Task<AdbResult> RunCoreAsync(ProcessStartInfo psi, CancellationToken ct, TimeSpan? timeout)
    {
        using var timeoutCts = !ct.CanBeCanceled && timeout != Timeout.InfiniteTimeSpan
            ? new CancellationTokenSource(timeout ?? DefaultCommandTimeout)
            : (timeout.HasValue && timeout.Value != Timeout.InfiniteTimeSpan
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null);

        if (timeoutCts != null && ct.CanBeCanceled && timeout.HasValue && timeout.Value != Timeout.InfiniteTimeSpan)
            timeoutCts.CancelAfter(timeout.Value);

        var effectiveCt = timeoutCts?.Token ?? ct;

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                string.Format(Strings.Adb_CannotStartFormat, AdbPath), ex);
        }

        TrackProcess(process);
        var outTask = process.StandardOutput.ReadToEndAsync(effectiveCt);
        var errTask = process.StandardError.ReadToEndAsync(effectiveCt);
        try
        {
            await process.WaitForExitAsync(effectiveCt);
            return new AdbResult(process.ExitCode, await outTask, await errTask);
        }
        catch (OperationCanceledException)
        {
            // 取消/超时时结束进程树，避免 adb 客户端残留
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            // 安全观察挂起任务，避免触发 UnobservedTaskException
            _ = outTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

            if (!ct.IsCancellationRequested && timeoutCts is { IsCancellationRequested: true })
                throw new TimeoutException($"adb command timed out after {(timeout ?? DefaultCommandTimeout).TotalSeconds:0}s.");
            throw;
        }
        finally
        {
            UntrackProcess(process);
        }
    }

    private ProcessStartInfo CreatePsiBase() => new()
    {
        FileName = AdbPath,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        // adb 输出为 UTF-8，避免中文乱码
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    private ProcessStartInfo CreatePsi(string args)
    {
        var psi = CreatePsiBase();
        psi.Arguments = args;
        return psi;
    }

    /// <summary>
    /// 启动一个长驻 adb shell 进程（monkey / screenrecord / logcat 等），onLine / onErrorLine 在线程池线程回调。
    /// 始终消费 stdout 和 stderr 防止 OS 管道缓冲区写满死锁。
    /// </summary>
    public Process StartShellProcess(string serial, string command,
        Action<string>? onLine = null, Action<int>? onExit = null, Action<string>? onErrorLine = null)
    {
        var psi = CreatePsiBase();
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("shell");
        psi.ArgumentList.Add(command);

        var process = new Process { StartInfo = psi };

        process.OutputDataReceived += (_, e) => { if (e.Data != null) onLine?.Invoke(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) onErrorLine?.Invoke(e.Data); };
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            UntrackProcess(process);
            try { onExit?.Invoke(process.ExitCode); }
            catch { /* 进程已退出时 ExitCode 可能不可用 */ }
        };
        process.Start();
        TrackProcess(process);
        // 无论调用方是否传回调，必须始终 BeginRead，否则管道写满 4KB 后子进程永久死锁
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    // ==================== 设备管理 ====================

    /// <summary>解析 adb devices -l 输出。</summary>
    public async Task<List<AdbDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        var result = await RunArgsAsync(["devices", "-l"], null, ct, TimeSpan.FromSeconds(10));
        var devices = new List<AdbDevice>();
        foreach (var rawLine in result.StdOut.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            var m = DeviceLineRegex().Match(line);
            if (!m.Success) continue;

            var device = new AdbDevice
            {
                Serial = m.Groups[1].Value,
                State = m.Groups[2].Value switch
                {
                    "device" => AdbDeviceState.Device,
                    "offline" => AdbDeviceState.Offline,
                    "unauthorized" => AdbDeviceState.Unauthorized,
                    "recovery" => AdbDeviceState.Recovery,
                    "bootloader" => AdbDeviceState.Bootloader,
                    "sideload" => AdbDeviceState.Sideload,
                    _ => AdbDeviceState.Unknown,
                },
            };

            foreach (Match p in DevicePropRegex().Matches(line))
            {
                switch (p.Groups[1].Value)
                {
                    case "model": device.Model = p.Groups[2].Value; break;
                    case "product": device.Product = p.Groups[2].Value; break;
                    case "transport_id": device.TransportId = p.Groups[2].Value; break;
                }
            }

            devices.Add(device);
        }
        return devices;
    }

    /// <summary>根据包名取 PID（logcat --pid 过滤用）。</summary>
    public async Task<int?> PidOfAsync(string serial, string package, CancellationToken ct = default)
    {
        var result = await RunShellAsync($"pidof -s {ShellArg(package)}", serial, ct);
        return int.TryParse(result.StdOut.Trim(), out var pid) ? pid : null;
    }

    // ==================== 文件传输 ====================

    public Task<AdbResult> PushAsync(string serial, string localPath, string devicePath, CancellationToken ct = default)
        => RunArgsAsync(["push", NormalizeLocalForAdb(localPath), devicePath], serial, ct, Timeout.InfiniteTimeSpan);

    /// <summary>pull 统一带 -a 保留修改时间（创建时间在调用方另行还原）。</summary>
    public Task<AdbResult> PullAsync(string serial, string devicePath, string localPath, CancellationToken ct = default)
        => RunArgsAsync(["pull", "-a", devicePath, NormalizeLocalForAdb(localPath)], serial, ct, Timeout.InfiniteTimeSpan);

    /// <summary>远端路径统一用 '/'；父目录去掉尾部斜杠后拼名字。</summary>
    private static string JoinRemote(string dir, string name)
    {
        var d = dir.Replace('\\', '/').TrimEnd('/');
        return $"{d}/{name}";
    }

    private static string NormalizeRemote(string path)
    {
        var p = path.Replace('\\', '/');
        if (p.Length > 1) p = p.TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }

    private static bool ContainsNonAscii(string s) => s.Any(c => c > 0x7F);

    private static AdbResult NonAsciiUnsupported() => new(1, "", Strings.Files_NonAsciiUnsupported);

    /// <summary>
    /// 将本地路径转为 adb 兼容的纯 ASCII 路径：优先尝试 Windows 8.3 短路径（针对中文用户名如 C:\Users\张三\Desktop）。
    /// </summary>
    private static string TryToAsciiLocalPath(string localPath)
    {
        if (!ContainsNonAscii(localPath)) return localPath;
        try
        {
            if (File.Exists(localPath) || Directory.Exists(localPath))
            {
                var sb = new StringBuilder(1024);
                var len = GetShortPathName(localPath, sb, (uint)sb.Capacity);
                if (len > 0 && len < sb.Capacity)
                {
                    var shortPath = sb.ToString();
                    if (!ContainsNonAscii(shortPath)) return shortPath;
                }
            }
        }
        catch { /* 回退原路径或中转 */ }
        return localPath;
    }

    /// <summary>创建一个纯 ASCII 临时目录，用于 8.3 短路径不可用时的中文路径中转。</summary>
    private static string CreateAsciiStagingDir()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "AdbForge", "staging");
        if (ContainsNonAscii(root))
            root = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "AdbForgeTmp");
        var dir = Path.Combine(root, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 推送单个文件到远端目录：显式拼成 目录/文件名。
    /// 若本地路径含中文/非 ASCII（如中文 Windows 用户名），自动通过 8.3 短路径或纯 ASCII 临时目录中转；
    /// 仅当远端路径或远端目标文件名本身含非 ASCII 时提示改名。
    /// </summary>
    public async Task<AdbResult> PushFileToDirAsync(string serial, string localFile, string remoteDir, CancellationToken ct = default)
    {
        var name = Path.GetFileName(localFile.TrimEnd('\\', '/'));
        if (ContainsNonAscii(remoteDir) || ContainsNonAscii(name))
            return NonAsciiUnsupported();

        var target = JoinRemote(remoteDir, name);
        var effectiveLocal = TryToAsciiLocalPath(localFile);
        string? stagingDir = null;
        try
        {
            if (ContainsNonAscii(effectiveLocal))
            {
                stagingDir = CreateAsciiStagingDir();
                var stagedFile = Path.Combine(stagingDir, name);
                File.Copy(localFile, stagedFile, overwrite: true);
                effectiveLocal = stagedFile;
            }
            return await RunArgsAsync(["push", NormalizeLocalForAdb(effectiveLocal), target], serial, ct, Timeout.InfiniteTimeSpan);
        }
        finally
        {
            if (stagingDir != null)
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 推送文件夹到目标目录下（语义为 目标目录/本地文件夹名）。
    /// 本地父路径含中文时自动尝试 8.3 短路径。
    /// </summary>
    public async Task<AdbResult> PushFolderToDirAsync(string serial, string localFolder, string remoteDir, CancellationToken ct = default)
    {
        var name = Path.GetFileName(localFolder.TrimEnd('\\', '/'));
        if (ContainsNonAscii(remoteDir) || ContainsNonAscii(name))
            return NonAsciiUnsupported();

        var effectiveLocal = TryToAsciiLocalPath(localFolder);
        if (ContainsNonAscii(effectiveLocal))
            return NonAsciiUnsupported();

        var target = JoinRemote(remoteDir, name);
        var mk = await RunShellAsync($"mkdir -p {ShellArg(target)}", serial, ct);
        if (ShellFailed(mk)) return mk;

        // adb 在 Windows 上接受正斜杠本地路径；"./" 让远端文件名来自目录枚举而不是 basename(name)
        var source = effectiveLocal.TrimEnd('\\', '/').Replace('\\', '/') + "/.";
        return await RunArgsAsync(["push", source, target + "/"], serial, ct, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// 拉取单个文件到完整本地路径：-a 保留修改时间；新文件创建时间取源文件时间，
    /// 覆盖已有本地文件时保留其原本地创建时间。本地路径含中文时自动通过 ASCII 临时目录中转。
    /// </summary>
    public async Task<AdbResult> PullFileToAsync(string serial, string remoteFile, string localFile, CancellationToken ct = default)
    {
        if (ContainsNonAscii(remoteFile))
            return NonAsciiUnsupported();

        var local = Path.GetFullPath(localFile);
        var parent = Path.GetDirectoryName(local);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        var existed = File.Exists(local);
        DateTime? oldCreation = existed ? File.GetCreationTimeUtc(local) : null;

        if (!ContainsNonAscii(local))
        {
            var r = await RunArgsAsync(["pull", "-a", remoteFile, NormalizeLocalForAdb(local)], serial, ct, Timeout.InfiniteTimeSpan);
            if (r.Success) ApplyPulledFileTimes(local, oldCreation, File.GetLastWriteTimeUtc(local));
            return r;
        }

        // 本地路径含中文：拉取到纯 ASCII 临时目录后移回目标路径
        string? stagingDir = null;
        try
        {
            stagingDir = CreateAsciiStagingDir();
            var stagedFile = Path.Combine(stagingDir, "pulled.bin");
            var r = await RunArgsAsync(["pull", "-a", remoteFile, NormalizeLocalForAdb(stagedFile)], serial, ct, Timeout.InfiniteTimeSpan);
            if (r.Success && File.Exists(stagedFile))
            {
                var mtime = File.GetLastWriteTimeUtc(stagedFile);
                File.Move(stagedFile, local, overwrite: true);
                ApplyPulledFileTimes(local, oldCreation, mtime);
            }
            return r;
        }
        finally
        {
            if (stagingDir != null)
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    private static void ApplyPulledFileTimes(string localFile, DateTime? oldCreation, DateTime sourceWriteTime)
    {
        if (!File.Exists(localFile)) return;
        try
        {
            File.SetLastWriteTimeUtc(localFile, sourceWriteTime);
            File.SetCreationTimeUtc(localFile, oldCreation ?? sourceWriteTime);
        }
        catch (IOException) { /* 时间戳元数据设置失败不影响已拉取的文件内容 */ }
        catch (UnauthorizedAccessException) { }
    }

    private async Task<List<string>> FindRemoteDirectoriesAsync(string serial, string remoteRoot, CancellationToken ct)
    {
        var r = await RunShellAsync($"find {ShellArg(remoteRoot)} -mindepth 1 -type d -print0", serial, ct);
        if (!r.Success)
            throw new InvalidOperationException(string.Format(Strings.Adb_ListDirFailedFormat, r.Combined.Trim()));

        var prefix = remoteRoot == "/" ? "/" : remoteRoot + "/";
        var result = new List<string>();
        foreach (var full in r.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var rel = remoteRoot == "/"
                ? full.TrimStart('/')
                : (full.StartsWith(prefix, StringComparison.Ordinal) ? full[prefix.Length..] : full);
            if (rel.Length > 0) result.Add(rel);
        }
        return result;
    }

    /// <summary>
    /// 拉取整个目录到指定的本地目标目录（目标已存在时合并，与 adb pull 语义一致）。
    /// 本地父路径含中文时尝试 8.3 短路径。
    /// </summary>
    public async Task<AdbResult> PullDirectoryToAsync(
        string serial, string remoteDir, string localDir, CancellationToken ct = default)
    {
        var remote = NormalizeRemote(remoteDir);
        var local = Path.GetFullPath(localDir);
        if (ContainsNonAscii(remote))
            return NonAsciiUnsupported();
        if (File.Exists(local)) Directory.CreateDirectory(local); // 触发标准“已存在同名文件”异常

        var dirs = await FindRemoteDirectoriesAsync(serial, remote, ct);
        if (dirs.Any(ContainsNonAscii))
            return NonAsciiUnsupported();

        var targetExisted = Directory.Exists(local);
        if (targetExisted)
        {
            var oldCreation = SnapshotCreationTimes(local);
            var parent = Path.GetDirectoryName(local)
                         ?? throw new InvalidOperationException(Strings.Files_InvalidLocalDir);
            var effectiveParent = TryToAsciiLocalPath(parent);
            if (ContainsNonAscii(effectiveParent)) return NonAsciiUnsupported();
            var r = await RunArgsAsync(["pull", "-a", remote, NormalizeLocalForAdb(effectiveParent)], serial, ct, Timeout.InfiniteTimeSpan);
            if (r.Success) ApplyCreationTimesToPulledTree(local, oldCreation);
            return r;
        }
        else
        {
            var parent = Path.GetDirectoryName(local);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            var effectiveLocal = local;
            if (ContainsNonAscii(local))
            {
                var shortParent = parent != null ? TryToAsciiLocalPath(parent) : null;
                var leaf = Path.GetFileName(local);
                if (shortParent != null && !ContainsNonAscii(shortParent) && !ContainsNonAscii(leaf))
                    effectiveLocal = Path.Combine(shortParent, leaf);
                else
                    return NonAsciiUnsupported();
            }
            var r = await RunArgsAsync(["pull", "-a", remote, NormalizeLocalForAdb(effectiveLocal)], serial, ct, Timeout.InfiniteTimeSpan);
            if (r.Success) ApplyCreationTimesToPulledTree(local, null);
            return r;
        }
    }

    private static Dictionary<string, DateTime> SnapshotCreationTimes(string directory)
    {
        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            result[file] = File.GetCreationTimeUtc(file);
        return result;
    }

    private static void ApplyCreationTimesToPulledTree(string directory, Dictionary<string, DateTime>? oldCreation)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            DateTime? old = oldCreation != null && oldCreation.TryGetValue(file, out var t) ? t : null;
            ApplyPulledFileTimes(file, old, File.GetLastWriteTimeUtc(file));
        }
    }

    /// <summary>列出设备目录（ls -la 解析，兼容 toybox/toolbox 两种格式）。</summary>
    public async Task<List<DeviceFile>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default)
    {
        var result = await RunShellAsync($"ls -la {ShellArg(path)}", serial, ct);
        var files = ParseLsOutput(result.StdOut);

        if (files.Count == 0 && !result.Success)
            throw new InvalidOperationException(string.Format(Strings.Adb_ListDirFailedFormat, result.Combined.Trim()));

        return files;
    }

    /// <summary>解析 ls -la 输出（按精确 token 偏移截取文件名，避免 IndexOf 误命中 size/owner）。</summary>
    internal static List<DeviceFile> ParseLsOutput(string output)
    {
        var files = new List<DeviceFile>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var spans = SplitTokenSpans(line);
            if (spans.Count < 7) continue;

            var perms = line[spans[0].Start..spans[0].End];
            if (perms.Length < 10 || !"-dlbcps".Contains(perms[0])) continue;

            // 兼容带/不带硬链接数的两种格式
            var i = 1;
            var second = line[spans[1].Start..spans[1].End];
            if (spans.Count >= 8 && uint.TryParse(second, out var links) && links <= 1024) i = 2;
            if (spans.Count < i + 6) continue;

            var sizeToken = line[spans[i + 2].Start..spans[i + 2].End];
            if (!long.TryParse(sizeToken, out var size)) continue;

            var dateToken = line[spans[i + 3].Start..spans[i + 3].End];
            var timeSpan = spans[i + 4];
            var timeToken = line[timeSpan.Start..timeSpan.End];

            // 从第 i+4 个 token（时间/年份）结束处直接截断，保留文件名中的前导/中间空格
            var name = line[timeSpan.End..].TrimStart();
            if (name.Length == 0 || name == "." || name == "..") continue;

            if (name.Contains(" -> "))
            {
                var parts = name.Split(new[] { " -> " }, 2, StringSplitOptions.None);
                name = parts[0];
            }

            files.Add(new DeviceFile
            {
                Perms = perms,
                IsDir = perms[0] == 'd',
                IsSymlink = perms[0] == 'l',
                Size = size,
                Date = $"{dateToken} {timeToken}",
                Name = name,
            });
        }

        return files
            .OrderByDescending(f => f.IsDir || f.IsSymlink) // 目录（含软链目录）排前
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<(int Start, int End)> SplitTokenSpans(string line)
    {
        var spans = new List<(int, int)>(10);
        int i = 0, n = line.Length;
        while (i < n && spans.Count < 10)
        {
            while (i < n && (line[i] == ' ' || line[i] == '\t')) i++;
            if (i >= n) break;
            int start = i;
            while (i < n && line[i] != ' ' && line[i] != '\t') i++;
            spans.Add((start, i));
        }
        return spans;
    }

    // ==================== 截图 / 录屏 ====================

    /// <summary>截图并返回 PNG 字节（走 exec-out，并发读取 stderr 防死锁，取消时杀进程树）。</summary>
    public async Task<byte[]> CaptureScreenAsync(string serial, CancellationToken ct = default)
    {
        var psi = CreatePsiBase();
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("exec-out");
        psi.ArgumentList.Add("screencap");
        psi.ArgumentList.Add("-p");

        using var process = new Process { StartInfo = psi };
        process.Start();
        TrackProcess(process);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            using var ms = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(ms, ct);
            await process.WaitForExitAsync(ct);
            var err = await errTask;
            if (process.ExitCode != 0 || ms.Length == 0)
                throw new InvalidOperationException(string.Format(Strings.Adb_ScreenshotFailedFormat, err.Trim()));
            return ms.ToArray();
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
        finally
        {
            UntrackProcess(process);
        }
    }

    /// <summary>启动录屏。到时自动结束；提前停止请 Kill 进程树（设备端会正常收尾生成文件）。</summary>
    public Process StartScreenrecord(string serial, string devicePath,
        int bitRateMbps = 8, int timeLimitSec = 180, string? size = null, Action<int>? onExit = null)
    {
        var mbps = Math.Clamp(bitRateMbps, 1, 50);
        var limit = Math.Clamp(timeLimitSec, 1, 180);
        var sb = new StringBuilder($"screenrecord --bit-rate {mbps * 1000000} --time-limit {limit}");
        if (!string.IsNullOrWhiteSpace(size))
        {
            var trimmed = size.Trim();
            if (!ScreenSizeRegex().IsMatch(trimmed))
                throw new ArgumentException($"Invalid screen size: {size}", nameof(size));
            sb.Append($" --size {trimmed}");
        }
        sb.Append($" {ShellArg(devicePath)}");
        return StartShellProcess(serial, sb.ToString(), null, onExit);
    }

    // ==================== Logcat ====================

    /// <summary>启动 logcat 长驻流。onLine 在线程池线程回调，调用方自行调度到 UI 线程。</summary>
    public Process StartLogcat(string serial, IReadOnlyList<string> buffers, char minLevel,
        Action<string> onLine, Action<int>? onExit = null, Action<string>? onErrorLine = null)
    {
        var safeLevel = "VDIWEFS".Contains(char.ToUpperInvariant(minLevel)) ? char.ToUpperInvariant(minLevel) : 'V';
        var sb = new StringBuilder("logcat -v threadtime");
        foreach (var b in buffers)
        {
            if (SafeTokenRegex().IsMatch(b))
                sb.Append($" -b {b}");
        }
        sb.Append($" *:{safeLevel}");
        return StartShellProcess(serial, sb.ToString(), onLine, onExit, onErrorLine);
    }

    /// <summary>清空设备端 logcat 缓冲区。</summary>
    public Task<AdbResult> ClearLogcatAsync(string serial, CancellationToken ct = default)
        => RunShellAsync("logcat -b all -c", serial, ct);

    // ==================== 应用管理 ====================

    /// <summary>列出应用包。system=false 列第三方（-3），true 列系统应用（-s）。</summary>
    public async Task<List<AppInfo>> ListPackagesAsync(string serial, bool system, CancellationToken ct = default)
    {
        var flag = system ? "-s" : "-3";
        var result = await RunShellAsync($"pm list packages -f {flag}", serial, ct);
        var apps = new List<AppInfo>();
        foreach (var rawLine in result.StdOut.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (!line.StartsWith("package:")) continue;
            var body = line["package:".Length..];
            var idx = body.LastIndexOf('=');
            if (idx < 0) continue;
            apps.Add(new AppInfo
            {
                ApkPath = body[..idx],
                Package = body[(idx + 1)..],
                IsSystem = system,
            });
        }
        return apps.OrderBy(a => a.Package, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task<AdbResult> InstallAsync(string serial, string apkPath, bool replace = true,
        bool grantPermissions = false, bool allowTest = false, CancellationToken ct = default)
    {
        var args = new List<string> { "install" };
        if (replace) args.Add("-r");
        if (grantPermissions) args.Add("-g");
        if (allowTest) args.Add("-t");
        args.Add(NormalizeLocalForAdb(TryToAsciiLocalPath(apkPath)));
        return RunArgsAsync(args, serial, ct, Timeout.InfiniteTimeSpan);
    }

    public Task<AdbResult> UninstallAsync(string serial, string package, bool keepData = false, CancellationToken ct = default)
    {
        var args = new List<string> { "uninstall" };
        if (keepData) args.Add("-k");
        args.Add(package);
        return RunArgsAsync(args, serial, ct);
    }

    /// <summary>查询应用的全部 APK 路径（App Bundle 安装的应用会有 base + 多个 split）。</summary>
    public async Task<List<string>> GetApkPathsAsync(string serial, string package, CancellationToken ct = default)
    {
        var r = await RunShellAsync($"pm path {ShellArg(package)}", serial, ct);
        return r.StdOut.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("package:"))
            .Select(l => l["package:".Length..])
            .Where(p => p.Length > 0)
            .ToList();
    }

    // ==================== 属性 / 设置 ====================

    /// <summary>getprop 全量属性（[key]: [value] 解析）。</summary>
    public async Task<List<KeyValuePair<string, string>>> ListPropsAsync(string serial, CancellationToken ct = default)
    {
        var result = await RunShellAsync("getprop", serial, ct);
        var props = new List<KeyValuePair<string, string>>();
        foreach (var rawLine in result.StdOut.Split('\n'))
        {
            var m = GetPropLineRegex().Match(rawLine.TrimEnd('\r'));
            if (m.Success)
                props.Add(new KeyValuePair<string, string>(m.Groups[1].Value, m.Groups[2].Value));
        }
        return props.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>settings 列表（system/secure/global，key=value）。</summary>
    public async Task<List<KeyValuePair<string, string>>> ListSettingsAsync(string serial, string ns, CancellationToken ct = default)
    {
        if (ns is not ("system" or "secure" or "global"))
            throw new ArgumentException($"Invalid settings namespace: {ns}", nameof(ns));

        var result = await RunShellAsync($"settings list {ns}", serial, ct);
        var items = new List<KeyValuePair<string, string>>();
        foreach (var rawLine in result.StdOut.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            items.Add(new KeyValuePair<string, string>(line[..idx], line[(idx + 1)..]));
        }
        return items.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>DropBox 历史条目（崩溃/ANR 列表）。</summary>
    public async Task<List<DropBoxEntry>> ListDropBoxAsync(string serial, CancellationToken ct = default)
    {
        var result = await RunShellAsync("dumpsys dropbox", serial, ct);
        var entries = new List<DropBoxEntry>();
        foreach (var rawLine in result.StdOut.Split('\n'))
        {
            var m = DropBoxLineRegex().Match(rawLine.TrimEnd('\r'));
            if (m.Success)
                entries.Add(new DropBoxEntry { Time = m.Groups[1].Value, Tag = m.Groups[2].Value });
        }
        return entries;
    }

    // ==================== 工具 ====================

    /// <summary>
    /// 给设备端 shell 的一个参数加引号。adb shell 不做转义，参数会被设备上的 sh 再解析一次；
    /// 统一用单引号包裹，内部单引号按 sh 惯例拆成 '\''。
    /// </summary>
    public static string ShellArg(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private static readonly string[] FailureMarkers =
    {
        "error", "failed", "failure", "permission denied", "read-only", "not found", "unknown",
        "exception", "invalid argument", "cannot ", "no such", "not allowed",
    };

    /// <summary>
    /// 设备端 shell 命令是否失败。旧版本 Android 上命令出错时 adb shell 也返回 0，
    /// 所以除退出码外，再看输出里有没有典型的错误字样。
    /// </summary>
    public static bool ShellFailed(AdbResult r) =>
        r.ExitCode != 0 ||
        FailureMarkers.Any(m => r.Combined.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 取 dumpsys package 输出里的 requested permissions 块。
    /// </summary>
    public static List<string> ExtractDumpsysPermissions(string output)
    {
        var result = new List<string>();
        var lines = output.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var header = lines[i].TrimEnd('\r');
            if (header.Trim() != "requested permissions:") continue;

            var headerIndent = header.Length - header.TrimStart().Length;
            for (var j = i + 1; j < lines.Length; j++)
            {
                var entry = lines[j].TrimEnd('\r');
                var text = entry.Trim();
                if (text.Length == 0) break;
                if (entry.Length - entry.TrimStart().Length <= headerIndent) break;
                result.Add(text);
            }
            break;
        }
        return result;
    }

    /// <summary>本地路径交给 adb 时统一转成正斜杠。</summary>
    private static string NormalizeLocalForAdb(string path) => path.Replace('\\', '/');

    /// <summary>给 Windows 宿主端命令行参数安全加引号（转义内部双引号与尾部反斜杠）。</summary>
    public static string QuoteLocal(string path) => Quote(NormalizeLocalForAdb(path));

    /// <summary>给 adb 自身的字符串参数加引号。</summary>
    private static string Quote(string path)
    {
        if (string.IsNullOrEmpty(path)) return "\"\"";
        if (!path.Contains(' ') && !path.Contains('\t') && !path.Contains('"'))
            return path;
        var escaped = path.Replace("\"", "\\\"");
        if (escaped.EndsWith('\\')) escaped += "\\";
        return $"\"{escaped}\"";
    }

    /// <summary>自动探测 adb.exe：程序目录 → ANDROID_HOME / ANDROID_SDK_ROOT → LOCALAPPDATA SDK → PATH。</summary>
    public static string DetectAdbPath()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
            Path.Combine(AppContext.BaseDirectory, "adb.exe"),
        };

        foreach (var envName in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var sdk = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(sdk))
                candidates.Add(Path.Combine(sdk.Trim(), "platform-tools", "adb.exe"));
        }

        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android", "Sdk", "platform-tools", "adb.exe"));

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try { candidates.Add(Path.Combine(dir, "adb.exe")); }
            catch { /* 忽略非法 PATH 项 */ }
        }

        return candidates.FirstOrDefault(File.Exists) ?? "adb";
    }

    /// <summary>
    /// 探测指定路径的 adb 是否可用（运行 adb version），不改动当前全局设置。
    /// 返回 (是否成功, version 输出或错误信息)。
    /// </summary>
    public static async Task<(bool Ok, string Output)> ProbeVersionAsync(string adbPath, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = adbPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("version");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        var outTask = process.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            _ = outTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = errTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (ct.IsCancellationRequested) throw;
            return (false, "Timeout");
        }
        var output = (await outTask + await errTask).Trim();
        return (process.ExitCode == 0, output);
    }
}
