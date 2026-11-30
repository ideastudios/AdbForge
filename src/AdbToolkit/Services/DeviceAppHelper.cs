using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AdbToolkit.Models;

namespace AdbToolkit.Services;

/// <summary>设备端 helper 返回的应用详情（版本 / SDK / 时间 / 安装来源 / 权限 / 四大组件）。</summary>
public sealed record DeviceAppDetail
{
    public required string Package { get; init; }

    public required string Label { get; init; }

    public string VersionName { get; init; } = "";

    public long VersionCode { get; init; }

    /// <summary>取不到时为 -1（Android 7.0 以下系统不提供 minSdk）。</summary>
    public int MinSdk { get; init; } = -1;

    public int TargetSdk { get; init; } = -1;

    public string ApkPath { get; init; } = "";

    public long ApkSize { get; init; }

    /// <summary>Unix 毫秒时间戳。</summary>
    public long FirstInstallTime { get; init; }

    public long LastUpdateTime { get; init; }

    public string? Installer { get; init; }

    /// <summary>ApplicationInfo.flags 原值。</summary>
    public int Flags { get; init; }

    public IReadOnlyList<string> Permissions { get; init; } = Array.Empty<string>();

    /// <summary>组件名 + 是否 exported。</summary>
    public IReadOnlyList<KeyValuePair<string, bool>> Activities { get; init; } =
        Array.Empty<KeyValuePair<string, bool>>();

    public IReadOnlyList<KeyValuePair<string, bool>> Services { get; init; } =
        Array.Empty<KeyValuePair<string, bool>>();

    public IReadOnlyList<KeyValuePair<string, bool>> Receivers { get; init; } =
        Array.Empty<KeyValuePair<string, bool>>();

    public IReadOnlyList<KeyValuePair<string, bool>> Providers { get; init; } =
        Array.Empty<KeyValuePair<string, bool>>();
}

/// <summary>
/// 设备端应用信息 helper：把内置的 dex jar push 到 /data/local/tmp，经 app_process 启动，
/// 让系统 PackageManager 直接给出应用名与元数据（系统安装时已解析过 manifest，不必拉取整个 APK）。
/// 设备不支持或调用失败时返回 null，调用方回退到 adb 命令 + 本地解析 APK。
/// 源码与构建脚本见 tools/device-helper/。
/// </summary>
public static partial class DeviceAppHelper
{
    /// <summary>设备上的 jar 路径。helper 内容变更时递增版本号，设备上的旧文件自然失效。</summary>
    public const string DeviceJar = "/data/local/tmp/adbforge-appinfo-v1.jar";

    private const string MainClass = "com.adbforge.helper.AppInfoHelper";

    /// <summary>helper 输出的首行哨兵，其后一行是 JSON。</summary>
    private const string Sentinel = "#ADBForge-AppInfo/1";

    private const string JarResourceSuffix = "appinfo-helper.jar";

    private static readonly TimeSpan InvokeTimeout = TimeSpan.FromSeconds(30);

    private static readonly SemaphoreSlim PushLock = new(1, 1);

    /// <summary>本次运行里已经 push 成功的设备，避免每次调用都重推。</summary>
    private static readonly HashSet<string> PushedTo = new(StringComparer.OrdinalIgnoreCase);

    private static string LocalJarPath => Path.Combine(AppMetaCache.TempApkDir, Path.GetFileName(DeviceJar));

    /// <summary>应用列表（含应用名）；includeSystem=true 时系统应用与第三方应用一起返回。失败返回 null。</summary>
    public static async Task<List<AppInfo>?> ListAppsAsync(string serial, bool includeSystem,
        CancellationToken ct = default)
    {
        var json = await InvokeAsync(serial, includeSystem ? "list all" : "list third", ct);
        if (json is null) return null;
        try
        {
            return ParseList(json);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>单个应用的详情；失败返回 null。</summary>
    public static async Task<DeviceAppDetail?> DetailAsync(string serial, string package,
        CancellationToken ct = default)
    {
        // 包名直接拼进 shell 命令，只放行合法包名
        if (!IsPackageName(package)) return null;

        var json = await InvokeAsync(serial, $"detail {package}", ct);
        if (json is null) return null;
        try
        {
            return ParseDetail(json);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 调用 helper 并取回 JSON；失败返回 null。
    /// 首次失败时重新 push 再试一次，应对设备上的 jar 丢失或过期。
    /// </summary>
    private static async Task<string?> InvokeAsync(string serial, string arguments, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!await EnsurePushedAsync(serial, force: attempt > 0, ct)) return null;
            var output = await RunOnceAsync(serial, arguments, ct);
            if (ExtractJson(output) is { } json) return json;
        }
        return null;
    }

    private static async Task<string> RunOnceAsync(string serial, string arguments, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(InvokeTimeout);
        try
        {
            var r = await AppSession.Adb.RunShellAsync(
                $"CLASSPATH={DeviceJar} app_process /system/bin {MainClass} {arguments}", serial, timeout.Token);
            return r.Combined;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ""; // 超时：按 helper 不可用处理
        }
    }

    private static async Task<bool> EnsurePushedAsync(string serial, bool force, CancellationToken ct)
    {
        await PushLock.WaitAsync(ct);
        try
        {
            if (!force && PushedTo.Contains(serial)) return true;

            WriteLocalJar();
            var push = await AppSession.Adb.PushAsync(serial, LocalJarPath, DeviceJar, ct);
            if (!push.Success) return false;

            PushedTo.Add(serial);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            PushLock.Release();
        }
    }

    /// <summary>把内置的 jar 解到临时目录（每次重写，避免用到旧版本的残留文件）。</summary>
    private static void WriteLocalJar()
    {
        var assembly = typeof(DeviceAppHelper).Assembly;
        var name = Array.Find(assembly.GetManifestResourceNames(),
            n => n.EndsWith(JarResourceSuffix, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Embedded resource '{JarResourceSuffix}' not found.");

        Directory.CreateDirectory(AppMetaCache.TempApkDir);
        using var src = assembly.GetManifestResourceStream(name)!;
        using var dst = File.Create(LocalJarPath);
        src.CopyTo(dst);
    }

    /// <summary>取哨兵之后的那一行 JSON；adb 在 TTY 模式下会把换行变成 CRLF，一并处理。</summary>
    private static string? ExtractJson(string output)
    {
        var idx = output.IndexOf(Sentinel, StringComparison.Ordinal);
        if (idx < 0) return null;

        var start = output.IndexOf('\n', idx);
        if (start < 0) return null;

        var end = output.IndexOf('\n', start + 1);
        var line = end < 0 ? output[(start + 1)..] : output[(start + 1)..end];
        line = line.Replace("\r", "").Trim();
        return line.Length == 0 ? null : line;
    }

    // ==================== JSON 解析 ====================

    private static List<AppInfo> ParseList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var apps = new List<AppInfo>();
        foreach (var el in doc.RootElement.GetProperty("apps").EnumerateArray())
        {
            var pkg = Str(el, "package");
            if (pkg.Length == 0) continue;
            apps.Add(new AppInfo
            {
                Package = pkg,
                ApkPath = Str(el, "sourceDir"),
                IsSystem = Flag(el, "system"),
                Label = Str(el, "label"),
            });
        }
        return apps.OrderBy(a => a.Package, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static DeviceAppDetail ParseDetail(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var el = doc.RootElement.GetProperty("app");
        return new DeviceAppDetail
        {
            Package = Str(el, "package"),
            Label = Str(el, "label"),
            VersionName = Str(el, "versionName"),
            VersionCode = Long(el, "versionCode"),
            MinSdk = (int)Long(el, "minSdk"),
            TargetSdk = (int)Long(el, "targetSdk"),
            ApkPath = Str(el, "sourceDir"),
            ApkSize = Long(el, "apkSize"),
            FirstInstallTime = Long(el, "firstInstallTime"),
            LastUpdateTime = Long(el, "lastUpdateTime"),
            Installer = Str(el, "installer") is { Length: > 0 } installer ? installer : null,
            Flags = (int)Long(el, "flags"),
            Permissions = Strings(el, "permissions"),
            Activities = Components(el, "activities"),
            Services = Components(el, "services"),
            Receivers = Components(el, "receivers"),
            Providers = Components(el, "providers"),
        };
    }

    private static string Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Long(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n
            : 0;

    private static bool Flag(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<string> Strings(JsonElement el, string name)
    {
        var list = new List<string>();
        if (!el.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var v in arr.EnumerateArray())
        {
            if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) list.Add(s);
        }
        return list;
    }

    private static List<KeyValuePair<string, bool>> Components(JsonElement el, string name)
    {
        var list = new List<KeyValuePair<string, bool>>();
        if (!el.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var v in arr.EnumerateArray())
        {
            var comp = Str(v, "name");
            if (comp.Length > 0) list.Add(new KeyValuePair<string, bool>(comp, Flag(v, "exported")));
        }
        return list;
    }

    /// <summary>允许单段包名（系统应用就有叫 android 的）；只放行字母数字下划线和点，拼进 shell 命令是安全的。</summary>
    private static bool IsPackageName(string package) => PackageNameRegex().IsMatch(package);

    [GeneratedRegex(@"^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)*$")]
    private static partial Regex PackageNameRegex();
}
