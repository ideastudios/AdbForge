using System.Diagnostics;
using System.IO;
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

    /// <summary>执行 adb 命令并等待结束。</summary>
    public async Task<AdbResult> RunAsync(string args, string? serial = null, CancellationToken ct = default)
    {
        var fullArgs = serial is null ? args : $"-s {serial} {args}";
        return await RunCoreAsync(fullArgs, ct);
    }

    /// <summary>执行 adb shell 命令并等待结束。</summary>
    public Task<AdbResult> RunShellAsync(string command, string? serial = null, CancellationToken ct = default)
        => RunAsync($"shell {command}", serial, ct);

    private async Task<AdbResult> RunCoreAsync(string args, CancellationToken ct)
    {
        var psi = CreatePsi(args);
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

        var outTask = process.StandardOutput.ReadToEndAsync(ct);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // 取消/超时时结束进程树，避免 adb 客户端残留
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        return new AdbResult(process.ExitCode, await outTask, await errTask);
    }

    private ProcessStartInfo CreatePsi(string args) => new()
    {
        FileName = AdbPath,
        Arguments = args,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        // adb 输出为 UTF-8，避免中文乱码
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    /// <summary>
    /// 启动一个长驻 adb shell 进程（monkey / screenrecord 等），onLine / onErrorLine 在线程池线程回调。
    /// stderr 默认丢弃；需要排查失败原因时传 onErrorLine（如 logcat 起不来的原因）。
    /// </summary>
    public Process StartShellProcess(string serial, string command,
        Action<string>? onLine = null, Action<int>? onExit = null, Action<string>? onErrorLine = null)
    {
        var psi = CreatePsi($"-s {serial} shell {command}");
        var process = new Process { StartInfo = psi };

        if (onLine != null)
        {
            process.OutputDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
        }
        if (onErrorLine != null)
        {
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) onErrorLine(e.Data); };
        }
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) =>
        {
            try { onExit?.Invoke(process.ExitCode); }
            catch { /* 进程已退出时 ExitCode 可能不可用 */ }
        };
        process.Start();
        if (onLine != null)
        {
            process.BeginOutputReadLine();
        }
        if (onErrorLine != null)
        {
            process.BeginErrorReadLine();
        }
        return process;
    }

    // ==================== 设备管理 ====================

    /// <summary>解析 adb devices -l 输出。</summary>
    public async Task<List<AdbDevice>> ListDevicesAsync(CancellationToken ct = default)
    {
        var result = await RunAsync("devices -l", null, ct);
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
        var result = await RunShellAsync($"pidof -s {package}", serial, ct);
        return int.TryParse(result.StdOut.Trim(), out var pid) ? pid : null;
    }

    // ==================== 文件传输 ====================

    public Task<AdbResult> PushAsync(string serial, string localPath, string devicePath, CancellationToken ct = default)
        => RunAsync($"push {QuoteLocal(localPath)} {Quote(devicePath)}", serial, ct);

    /// <summary>pull 统一带 -a 保留修改时间（创建时间在调用方另行还原）。</summary>
    public Task<AdbResult> PullAsync(string serial, string devicePath, string localPath, CancellationToken ct = default)
        => RunAsync($"pull -a {Quote(devicePath)} {QuoteLocal(localPath)}", serial, ct);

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

    private static string RemoteBaseName(string path)
    {
        var p = NormalizeRemote(path);
        return p == "/" ? "/" : p[(p.LastIndexOf('/') + 1)..];
    }

    private static bool ContainsNonAscii(string s) => s.Any(c => c > 0x7F);

    private static AdbResult NonAsciiUnsupported() => new(1, "", Strings.Files_NonAsciiUnsupported);

    /// <summary>
    /// 推送单个文件到远端目录：显式拼成 目录/文件名。Windows adb 不兼容中文/非 ASCII 路径，直接提示改名。
    /// </summary>
    public Task<AdbResult> PushFileToDirAsync(string serial, string localFile, string remoteDir, CancellationToken ct = default)
    {
        if (ContainsNonAscii(localFile) || ContainsNonAscii(remoteDir))
            return Task.FromResult(NonAsciiUnsupported());

        var name = Path.GetFileName(localFile.TrimEnd('\\', '/'));
        var target = JoinRemote(remoteDir, name);
        return RunAsync($"push {QuoteLocal(localFile)} {Quote(target)}", serial, ct);
    }

    /// <summary>
    /// 推送文件夹到目标目录下（语义为 目标目录/本地文件夹名）。仅支持纯 ASCII 路径；含中文/非 ASCII 路径直接提示改名。
    /// </summary>
    public async Task<AdbResult> PushFolderToDirAsync(string serial, string localFolder, string remoteDir, CancellationToken ct = default)
    {
        if (ContainsNonAscii(localFolder) || ContainsNonAscii(remoteDir))
            return NonAsciiUnsupported();

        var name = Path.GetFileName(localFolder.TrimEnd('\\', '/'));
        var target = JoinRemote(remoteDir, name);
        var mk = await RunShellAsync($"mkdir -p {ShellArg(target)}", serial, ct);
        if (ShellFailed(mk)) return mk;

        // adb 在 Windows 上接受正斜杠本地路径；"./" 让远端文件名来自目录枚举而不是 basename(name)
        var source = localFolder.TrimEnd('\\', '/').Replace('\\', '/') + "/.";
        return await RunAsync($"push {QuoteLocal(source)} {Quote(target + "/")}", serial, ct);
    }

    /// <summary>
    /// 拉取单个文件到完整本地路径：-a 保留修改时间；新文件创建时间取源文件时间（adb 不传创建时间，用 mtime），
    /// 覆盖已有本地文件时保留其原本地创建时间。仅支持纯 ASCII 路径。
    /// </summary>
    public async Task<AdbResult> PullFileToAsync(string serial, string remoteFile, string localFile, CancellationToken ct = default)
    {
        if (ContainsNonAscii(remoteFile) || ContainsNonAscii(localFile))
            return NonAsciiUnsupported();

        var local = Path.GetFullPath(localFile);
        var parent = Path.GetDirectoryName(local);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        var existed = File.Exists(local);
        DateTime? oldCreation = existed ? File.GetCreationTimeUtc(local) : null;

        var r = await RunAsync($"pull -a {Quote(remoteFile)} {QuoteLocal(local)}", serial, ct);
        if (r.Success) ApplyPulledFileTimes(local, oldCreation, File.GetLastWriteTimeUtc(local));
        return r;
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
    /// 仅支持纯 ASCII 路径：Windows adb 的递归 pull 在远端目录名或本地路径含非 ASCII 时会截断/报错或静默摊平，
    /// 因此预先检查并直接提示用户改名。
    /// </summary>
    public async Task<AdbResult> PullDirectoryToAsync(
        string serial, string remoteDir, string localDir, CancellationToken ct = default)
    {
        var remote = NormalizeRemote(remoteDir);
        var local = Path.GetFullPath(localDir);
        if (ContainsNonAscii(remote) || ContainsNonAscii(local))
            return NonAsciiUnsupported();
        if (File.Exists(local)) Directory.CreateDirectory(local); // 触发标准“已存在同名文件”异常

        var dirs = await FindRemoteDirectoriesAsync(serial, remote, ct);
        if (dirs.Any(ContainsNonAscii))
            return NonAsciiUnsupported();

        var targetExisted = Directory.Exists(local);
        if (targetExisted)
        {
            var oldCreation = SnapshotCreationTimes(local);
            // 目标已存在时交给父目录，由 adb 追加远端目录名，实现合并而不是嵌套
            var parent = Path.GetDirectoryName(local)
                         ?? throw new InvalidOperationException(Strings.Files_InvalidLocalDir);
            var r = await RunAsync($"pull -a {Quote(remote)} {QuoteLocal(parent)}", serial, ct);
            if (r.Success) ApplyCreationTimesToPulledTree(local, oldCreation);
            return r;
        }
        else
        {
            var parent = Path.GetDirectoryName(local);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            var r = await RunAsync($"pull -a {Quote(remote)} {QuoteLocal(local)}", serial, ct);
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
        var files = new List<DeviceFile>();
        foreach (var rawLine in result.StdOut.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 7 || tokens[0].Length < 10 ||
                !"-dlbcps".Contains(tokens[0][0])) continue;

            // 兼容带/不带硬链接数的两种格式
            var i = 1;
            if (tokens.Length >= 8 && uint.TryParse(tokens[1], out var links) && links <= 1024) i = 2;
            if (tokens.Length < i + 5) continue;
            if (!long.TryParse(tokens[i + 2], out var size)) continue;

            // 名称取时间之后的整段，保留空格
            var timeToken = tokens[i + 4];
            var timeEnd = line.IndexOf(timeToken, StringComparison.Ordinal);
            if (timeEnd < 0) continue;
            var name = line[(timeEnd + timeToken.Length)..].TrimStart();
            if (name.Length == 0 || name == "." || name == "..") continue;

            var symlinkTarget = "";
            if (name.Contains(" -> "))
            {
                var parts = name.Split(new[] { " -> " }, 2, StringSplitOptions.None);
                name = parts[0];
                symlinkTarget = parts.Length > 1 ? parts[1] : "";
            }

            files.Add(new DeviceFile
            {
                Perms = tokens[0],
                IsDir = tokens[0][0] == 'd',
                IsSymlink = tokens[0][0] == 'l',
                Size = size,
                Date = $"{tokens[i + 3]} {timeToken}",
                Name = name,
            });
        }

        if (files.Count == 0 && !result.Success)
            throw new InvalidOperationException(string.Format(Strings.Adb_ListDirFailedFormat, result.Combined.Trim()));

        return files
            .OrderByDescending(f => f.IsDir || f.IsSymlink) // 目录（含软链目录）排前
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ==================== 截图 / 录屏 ====================

    /// <summary>截图并返回 PNG 字节（必须走 exec-out，shell 会破坏二进制）。</summary>
    public async Task<byte[]> CaptureScreenAsync(string serial, CancellationToken ct = default)
    {
        var psi = CreatePsi($"-s {serial} exec-out screencap -p");
        using var process = new Process { StartInfo = psi };
        process.Start();
        using var ms = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0 || ms.Length == 0)
        {
            var err = await process.StandardError.ReadToEndAsync(ct);
            throw new InvalidOperationException(string.Format(Strings.Adb_ScreenshotFailedFormat, err.Trim()));
        }
        return ms.ToArray();
    }

    /// <summary>启动录屏。到时自动结束；提前停止请 Kill 进程树（设备端会正常收尾生成文件）。</summary>
    public Process StartScreenrecord(string serial, string devicePath,
        int bitRateMbps = 8, int timeLimitSec = 180, string? size = null, Action<int>? onExit = null)
    {
        var sb = new StringBuilder($"screenrecord --bit-rate {bitRateMbps * 1000000} --time-limit {timeLimitSec}");
        if (!string.IsNullOrWhiteSpace(size)) sb.Append($" --size {size}");
        sb.Append($" {ShellArg(devicePath)}");
        return StartShellProcess(serial, sb.ToString(), null, onExit);
    }

    // ==================== Logcat ====================

    /// <summary>启动 logcat 长驻流。onLine 在线程池线程回调，调用方自行调度到 UI 线程。</summary>
    public Process StartLogcat(string serial, IReadOnlyList<string> buffers, char minLevel,
        Action<string> onLine, Action<int>? onExit = null, Action<string>? onErrorLine = null)
    {
        var sb = new StringBuilder($"logcat -v threadtime");
        foreach (var b in buffers) sb.Append($" -b {b}");
        sb.Append($" *:{minLevel}");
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
        var result = await RunAsync($"shell pm list packages -f {flag}", serial, ct);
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
        var sb = new StringBuilder("install");
        if (replace) sb.Append(" -r");
        if (grantPermissions) sb.Append(" -g");
        if (allowTest) sb.Append(" -t");
        sb.Append(' ').Append(QuoteLocal(apkPath));
        return RunAsync(sb.ToString(), serial, ct);
    }

    public Task<AdbResult> UninstallAsync(string serial, string package, bool keepData = false, CancellationToken ct = default)
        => RunAsync($"uninstall{(keepData ? " -k" : "")} {package}", serial, ct);

    /// <summary>查询应用的全部 APK 路径（App Bundle 安装的应用会有 base + 多个 split）。</summary>
    public async Task<List<string>> GetApkPathsAsync(string serial, string package, CancellationToken ct = default)
    {
        var r = await RunShellAsync($"pm path {package}", serial, ct);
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
    /// 只在含空格时才加引号，会让 & ; ( ) $ | 等字符被 shell 解释（文件名、网址里很常见）。
    /// 统一用单引号包裹，内部单引号按 sh 惯例拆成 '\''（关闭引号、转义单引号、重开引号）。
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
    /// 只适用于"成功时不会输出这些词"的命令（mkdir / rm / settings put / am start / setprop 等）。
    /// </summary>
    public static bool ShellFailed(AdbResult r) =>
        r.ExitCode != 0 ||
        FailureMarkers.Any(m => r.Combined.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 取 dumpsys package 输出里的 requested permissions 块。条目比标题多一层缩进，
    /// 缩进回退或空行即结束（部分 ROM 各块之间没有空行，只靠空行判断会把后面几段也收进来）。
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

    /// <summary>
    /// 本地路径交给 adb 时统一转成正斜杠：Windows adb 在部分中文/长路径下用反斜杠会报
    /// "cannot create file/directory ... No such file or directory"，正斜杠路径不受影响。
    /// </summary>
    private static string QuoteLocal(string path) => Quote(path.Replace('\\', '/'));

    /// <summary>给 adb 自身的参数加引号（push / pull / install 的本地与设备路径，不经过设备端 shell）。</summary>
    private static string Quote(string path) =>
        string.IsNullOrWhiteSpace(path) || (!path.Contains(' ') && !path.Contains('\t'))
            ? path
            : $"\"{path}\"";

    /// <summary>自动探测 adb.exe：设置路径 → 程序目录 → LOCALAPPDATA SDK → PATH。</summary>
    public static string DetectAdbPath()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"),
            Path.Combine(AppContext.BaseDirectory, "adb.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Android", "Sdk", "platform-tools", "adb.exe"),
        };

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
            Arguments = "version",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        var outTask = process.StandardOutput.ReadToEndAsync(ct);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        var output = (await outTask + await errTask).Trim();
        return (process.ExitCode == 0, output);
    }
}