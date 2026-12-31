using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using AdbToolkit.Models;
using AdbToolkit.Resources;
using AdbToolkit.Services;
using AdbToolkit.Views;

namespace AdbToolkit.ViewModels;

/// <summary>应用管理页：包列表（含应用名）、搜索、安装 APK、卸载、右键详情。</summary>
public partial class AppsViewModel : BusyViewModel
{
    /// <summary>超过此大小的 APK 不拉取解析应用名（省流量）。</summary>
    private const long MaxApkBytes = 150L * 1024 * 1024;

    /// <summary>详情页展示的 ApplicationInfo 标记。INSTALLED 对列表里的应用恒为真，不展示。</summary>
    private static readonly string[] ShownFlags = { "DEBUGGABLE", "SYSTEM", "PERSISTENT", "STOPPED" };

    /// <summary>是否加载过列表。首次进入页面自动加载一次，之后靠刷新与设备切换触发。</summary>
    private bool _loaded;

    [GeneratedRegex(@"versionName=(\S+)")]
    private static partial Regex VersionNameRegex();

    [GeneratedRegex(@"versionCode=(\d+)")]
    private static partial Regex VersionCodeRegex();

    [GeneratedRegex(@"minSdk=(\d+)")]
    private static partial Regex MinSdkRegex();

    [GeneratedRegex(@"targetSdk=(\d+)")]
    private static partial Regex TargetSdkRegex();

    [GeneratedRegex(@"firstInstallTime=([0-9\- :]+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex FirstInstallRegex();

    [GeneratedRegex(@"lastUpdateTime=([0-9\- :]+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex LastUpdateRegex();

    [GeneratedRegex(@"installerPackageName=(\S+)")]
    private static partial Regex InstallerRegex();

    [GeneratedRegex(@"pkgFlags=\[([^\]]*)\]")]
    private static partial Regex PkgFlagsRegex();

    public AppsViewModel()
    {
        AppsView = CollectionViewSource.GetDefaultView(Apps);
        AppsView.Filter = FilterApp;
        Status = Strings.Apps_ClickRefreshHint;

        LoadCommand = new RelayCommand(async () => await RunBusyAsync(ct => LoadAsync(ct), cancellable: true));
        InstallCommand = new RelayCommand(async () => await RunBusyAsync(ct => InstallAsync(ct), cancellable: true));
        ExportCommand = new RelayCommand(ExportList, () => Apps.Count > 0);
        UninstallCommand = new RelayCommand(async p =>
        {
            if (p is AppInfo app) await RunBusyAsync(() => UninstallAsync(app));
        });

        // 换了一台设备：旧列表不能留着（操作会打到新设备上），清掉并重新加载
        DeviceStore.SelectionChanged += (oldSerial, newSerial) =>
        {
            if (oldSerial == newSerial) return;
            Apps.Clear();
            SelectedApp = null;
            if (!_loaded) return;
            if (IsBusy) { Status = Strings.Common_DeviceChanged; return; }
            _ = RunBusyAsync(ct => LoadAsync(ct));
        };
    }

    public ObservableCollection<AppInfo> Apps { get; } = new();

    public ICollectionView AppsView { get; }

    public RelayCommand LoadCommand { get; }
    public RelayCommand InstallCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand UninstallCommand { get; }

    /// <summary>当前选中（含右键选中）的应用。</summary>
    private AppInfo? _selectedApp;
    public AppInfo? SelectedApp
    {
        get => _selectedApp;
        set => SetProperty(ref _selectedApp, value);
    }

    private string _searchText = "";
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value)) AppsView.Refresh();
        }
    }

    private bool _showSystem;
    public bool ShowSystem
    {
        get => _showSystem;
        set
        {
            if (SetProperty(ref _showSystem, value) && _loaded)
                _ = RunBusyAsync(ct => LoadAsync(ct));
        }
    }

    private bool FilterApp(object obj)
    {
        if (obj is not AppInfo app) return false;
        return SearchText.Length == 0 ||
               app.Package.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) >= 0 ||
               app.Label.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    // ---------- 导出列表 ----------

    /// <summary>把当前列表所见（含搜索过滤与排序）导出为 CSV：应用名、包名两列；勾选了系统应用时系统应用一并导出。</summary>
    private void ExportList()
    {
        // ICollectionView 枚举即过滤 + 排序后的屏显内容；搜索无结果时不导出，避免写出只有表头的空文件
        var apps = AppsView.OfType<AppInfo>().ToArray();
        if (apps.Length == 0) { Status = Strings.Apps_ExportNoMatch; return; }

        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"apps_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                Filter = Strings.Apps_ExportFilter,
                DefaultExt = "csv",
            };
            // 取消时不改动状态栏，保留"已加载 N 个"的提示
            if (dialog.ShowDialog() != true) return;

            var sb = new StringBuilder();
            sb.AppendLine(Strings.Apps_ExportHeader);
            foreach (var app in apps)
                sb.AppendLine($"{CsvEscape(string.IsNullOrWhiteSpace(app.Label) ? app.Package : app.Label)},{CsvEscape(app.Package)}");

            File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
            SetStatus(string.Format(Strings.Apps_ExportedFormat, apps.Length, dialog.FileName), StatusKind.Success);
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_ErrorFormat, ex.Message);
        }
    }

    /// <summary>CSV 转义：含逗号 / 引号 / 换行的字段用引号包裹，内部引号翻倍。</summary>
    private static string CsvEscape(string s) =>
        s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
            ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    /// <summary>首次进入页面时自动加载一次（有设备的话）。</summary>
    public Task LoadOnNavigateAsync() =>
        _loaded || Apps.Count > 0 ? Task.CompletedTask : RunBusyAsync(ct => LoadAsync(ct));

    private async Task LoadAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null)
        {
            Status = Strings.Common_SelectDeviceFirst;
            return;
        }

        Status = ShowSystem ? Strings.Apps_LoadingSystemList : Strings.Apps_LoadingThirdPartyList;

        // 优先走设备端 helper：系统已解析好应用名，一次调用拿全表
        var apps = await DeviceAppHelper.ListAppsAsync(serial, ShowSystem, ct);
        var namesLoaded = apps != null;
        if (apps == null)
        {
            // helper 不可用：退回包列表，应用名用本地缓存
            apps = await AppSession.Adb.ListPackagesAsync(serial, ShowSystem, ct);
            foreach (var app in apps)
            {
                var cached = AppMetaCache.Get(app.Package);
                if (cached?.Label != null) app.Label = cached.Label;
            }
        }
        else
        {
            CacheLabels(apps);
        }

        Apps.Clear();
        foreach (var app in apps) Apps.Add(app);
        _loaded = true;
        Status = string.Format(
            namesLoaded ? Strings.Apps_LoadedCountFormat : Strings.Apps_LoadedCountFallbackFormat, apps.Count);
    }

    /// <summary>把应用名写入本地缓存（设备端 helper 不可用时回退显示用）。</summary>
    private static void CacheLabels(IEnumerable<AppInfo> apps)
    {
        var changed = false;
        foreach (var app in apps)
        {
            if (app.Label.Length == 0) continue;
            var meta = AppMetaCache.Get(app.Package);
            if (meta?.Label == app.Label) continue;

            meta ??= new CachedAppMeta();
            meta.Label = app.Label;
            AppMetaCache.Put(app.Package, meta);
            changed = true;
        }
        if (changed) AppMetaCache.Save();
    }

    /// <summary>
    /// 回退路径：设备端 helper 不可用时，拉取 APK 并字节解析 manifest（含应用名与组件）。
    /// 优先缓存，未缓存时现场拉取；超过 MaxApkBytes 的 APK 不拉取。
    /// </summary>
    private async Task<CachedAppMeta> EnsureMetaAsync(AppInfo app, string serial, CancellationToken ct)
    {
        var meta = AppMetaCache.Get(app.Package);
        if (meta != null) return meta;

        var wc = await AppSession.Adb.RunShellAsync($"wc -c < {Quote(app.ApkPath)}", serial, ct);
        long size = long.TryParse(wc.StdOut.Trim(), out var s) ? s : 0;
        if (size > MaxApkBytes)
        {
            Status = string.Format(Strings.Apps_ApkTooLargeFormat, app.Package);
            return new CachedAppMeta();
        }

        Status = string.Format(Strings.Apps_PullingApkFormat, app.Package, DeviceFile.FormatSize(size));
        var tmp = Path.Combine(AppMetaCache.TempApkDir, $"apk_{Guid.NewGuid():N}.apk");
        Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
        try
        {
            var pull = await AppSession.Adb.PullAsync(serial, app.ApkPath, tmp, ct);
            if (!pull.Success)
            {
                SetFailed(pull.Combined.Trim());
                return new CachedAppMeta();
            }

            var manifest = ApkParser.ParseFile(tmp);
            if (manifest != null)
            {
                meta = new CachedAppMeta
                {
                    Label = manifest.Label,
                    Activities = manifest.Activities,
                    Services = manifest.Services,
                    Receivers = manifest.Receivers,
                    Providers = manifest.Providers,
                    ManifestPermissions = manifest.Permissions,
                };
                AppMetaCache.Put(app.Package, meta);
                AppMetaCache.Save();
                if (manifest.Label != null) app.Label = manifest.Label;
            }
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
        meta ??= new CachedAppMeta();
        return meta;
    }

    /// <summary>右键「获取应用名」：解析选中应用并回填第一列。</summary>
    public async Task GetLabelForSelectedAsync()
    {
        if (SelectedApp is not { } app) { Status = Strings.Apps_SelectAppFirst; return; }
        await RunBusyAsync(() => ResolveLabelAsync(app));
    }

    /// <summary>应用名：优先设备端 helper，不可用时回退拉 APK 解析。</summary>
    private async Task ResolveLabelAsync(AppInfo app)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        var d = await DeviceAppHelper.DetailAsync(serial, app.Package);
        if (d?.Label.Length > 0)
        {
            app.Label = d.Label;
            CacheLabels(new[] { app });
            SetStatus(string.Format(Strings.Apps_LabelResultFormat, d.Label, app.Package), StatusKind.Success);
            return;
        }

        var meta = await EnsureMetaAsync(app, serial, CancellationToken.None);
        if (meta.Label != null)
            SetStatus(string.Format(Strings.Apps_LabelResultFormat, meta.Label, app.Package), StatusKind.Success);
        else
            SetErrorFormat(Strings.Apps_LabelParseFailedFormat, app.Package);
    }

    /// <summary>右键「提取 APK 到本地」：拉取应用全部 APK（含 split）到选择的文件夹。</summary>
    public async Task ExtractApkAsync()
    {
        if (SelectedApp is not { } app) { Status = Strings.Apps_SelectAppFirst; return; }
        await RunBusyAsync(ct => ExtractCoreAsync(app, ct), cancellable: true);
    }

    private async Task ExtractCoreAsync(AppInfo app, CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        Status = string.Format(Strings.Apps_QueryApkPathsFormat, app.Package);
        var paths = await AppSession.Adb.GetApkPathsAsync(serial, app.Package, ct);
        if (paths.Count == 0)
        {
            SetErrorFormat(Strings.Apps_NoApkPathsFormat, app.Package);
            return;
        }

        var folder = Dialogs.PickFolder(
            Strings.Apps_PickExtractFolder,
            string.IsNullOrEmpty(AppSession.Settings.LastExtractDir) ? null : AppSession.Settings.LastExtractDir);
        if (folder is null) { Status = Strings.Common_Cancelled; return; }
        AppSession.Settings.LastExtractDir = folder;
        AppSession.Settings.Save();

        // 命名：应用名_版本（应用名优先列表里已有的，其次缓存，取不到用包名）
        var dump = await AppSession.Adb.RunShellAsync($"dumpsys package {app.Package}", serial, ct);
        var verName = VersionNameRegex().Match(dump.StdOut) is { Success: true } m
            ? m.Groups[1].Value : "";
        var label = string.IsNullOrWhiteSpace(app.Label)
            ? AppMetaCache.Get(app.Package)?.Label ?? app.Package
            : app.Label;
        var baseName = string.Join("", $"{label}_{verName}".Split(Path.GetInvalidFileNameChars()));
            if (string.IsNullOrWhiteSpace(baseName)) baseName = app.Package;

        var saved = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            Status = string.Format(Strings.Apps_ExtractingFormat, i + 1, paths.Count,
                Path.GetFileName(paths[i]));
            var fileName = paths.Count == 1
                ? $"{baseName}.apk"
                : i == 0 ? $"{baseName}_base.apk"
                : $"{baseName}_{Path.GetFileName(paths[i])}";
            var r = await AppSession.Adb.PullAsync(serial, paths[i], Path.Combine(folder, fileName), ct);
            if (r.Success) saved++;
        }

        if (saved == paths.Count)
            SetStatus(string.Format(Strings.Apps_ExtractedFormat, saved, folder), StatusKind.Success);
        else
            SetErrorFormat(Strings.Apps_ExtractDoneFormat, saved, paths.Count, folder);
    }

    // ---------- 详情 / 复制 / 跳转（右键菜单） ----------

    private static string Quote(string path) => AdbService.ShellArg(path);

    /// <summary>复制应用名 / 包名 / APK 路径。</summary>
    public void CopyAppInfo(bool copyPath = false, bool copyLabel = false)
    {
        var app = SelectedApp;
        if (app is null) { Status = Strings.Apps_SelectAppFirst; return; }
        var text = copyPath ? app.ApkPath
            : copyLabel ? (string.IsNullOrWhiteSpace(app.Label) ? app.Package : app.Label)
            : app.Package;
        try
        {
            Clipboard.SetText(text);
            SetStatus(string.Format(Strings.Common_CopiedFormat, text), StatusKind.Success);
        }
        catch { /* 剪贴板被占用等极端情况 */ }
    }

    /// <summary>打开系统的应用详情页。</summary>
    public async Task OpenSystemDetailAsync()
    {
        var app = SelectedApp;
        var serial = DeviceStore.SelectedSerial;
        if (app is null || serial is null) { Status = Strings.Apps_SelectAppFirst; return; }
        try
        {
            var r = await AppSession.Adb.RunShellAsync(
                $"am start -a android.settings.APPLICATION_DETAILS_SETTINGS -d {AdbService.ShellArg($"package:{app.Package}")}", serial);
            if (r.Success && !r.Combined.Contains("Error", StringComparison.OrdinalIgnoreCase))
                SetStatus(string.Format(Strings.Apps_SystemDetailOpenedFormat, app.Package), StatusKind.Success);
            else
                SetErrorFormat(Strings.Common_OpenFailedFormat, r.Combined.Trim());
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_OpenFailedFormat, ex.Message);
        }
    }

    /// <summary>弹出应用详情窗口（应用名/版本/时间/权限/页面/服务/广播）。</summary>
    public async Task ShowAppDetailAsync()
    {
        var app = SelectedApp;
        if (app is null) { Status = Strings.Apps_SelectAppFirst; return; }
        await RunBusyAsync(ct => ShowAppDetailCoreAsync(app, ct), cancellable: true);
    }

    private async Task ShowAppDetailCoreAsync(AppInfo app, CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        Status = string.Format(Strings.Apps_FetchingDetailFormat, app.Package);
        var data = await LoadDetailAsync(app, serial, ct);

        var sb = new StringBuilder();
        sb.AppendLine(string.Format(Strings.Apps_DtlNameFormat, data.Label ?? app.Label));
        sb.AppendLine(string.Format(Strings.Apps_DtlPkgFormat, app.Package));
        sb.AppendLine(string.Format(Strings.Apps_DtlVersionFormat, data.VersionName, data.VersionCode));
        sb.AppendLine(string.Format(Strings.Apps_DtlSdkFormat, data.MinSdk, data.TargetSdk));
        sb.AppendLine(string.Format(Strings.Apps_DtlApkPathFormat, data.ApkPath));
        sb.AppendLine(string.Format(Strings.Apps_DtlApkSizeFormat, data.ApkSizeText));
        sb.AppendLine(string.Format(Strings.Apps_DtlFirstInstallFormat, data.FirstInstall));
        sb.AppendLine(string.Format(Strings.Apps_DtlLastUpdateFormat, data.LastUpdate));
        sb.AppendLine(string.Format(Strings.Apps_DtlInstallerFormat, data.Installer));
        sb.AppendLine(string.Format(Strings.Apps_DtlFlagsFormat, data.FlagsText));

        AppendSection(sb, string.Format(Strings.Apps_SecPermsFormat, data.Permissions.Count), data.Permissions);
        AppendSection(sb, string.Format(Strings.Apps_SecActivitiesFormat, data.Activities.Count), data.Activities);
        AppendSection(sb, string.Format(Strings.Apps_SecServicesFormat, data.Services.Count), data.Services);
        AppendSection(sb, string.Format(Strings.Apps_SecReceiversFormat, data.Receivers.Count), data.Receivers);
        AppendSection(sb, string.Format(Strings.Apps_SecProvidersFormat, data.Providers.Count), data.Providers);

        new AppDetailWindow(
            string.Format(Strings.Apps_DtlWindowTitleFormat, data.Label ?? app.Package),
            sb.ToString())
        { Owner = Application.Current.MainWindow }
        .ShowDialog();

        SetStatus(string.Format(Strings.Apps_DtlOpenedFormat, app.Package), StatusKind.Success);
    }

    /// <summary>详情数据：优先设备端 helper（不拉 APK）；helper 不可用时回退拉 APK + dumpsys 解析。</summary>
    private async Task<AppDetailData> LoadDetailAsync(AppInfo app, string serial, CancellationToken ct)
    {
        var d = await DeviceAppHelper.DetailAsync(serial, app.Package, ct);
        if (d != null)
        {
            if (d.Label.Length > 0 && d.Label != app.Label)
            {
                app.Label = d.Label;
                CacheLabels(new[] { app });
            }
            return FromHelper(app, d);
        }

        var meta = await EnsureMetaAsync(app, serial, ct);
        return await FromDumpsysAsync(app, serial, meta, ct);
    }

    private static AppDetailData FromHelper(AppInfo app, DeviceAppDetail d) => new()
    {
        Label = d.Label.Length > 0 ? d.Label : null,
        ApkPath = d.ApkPath.Length > 0 ? d.ApkPath : app.ApkPath,
        VersionName = d.VersionName.Length > 0 ? d.VersionName : "—",
        VersionCode = d.VersionCode > 0 ? d.VersionCode.ToString() : "—",
        MinSdk = d.MinSdk > 0 ? d.MinSdk.ToString() : "—",
        TargetSdk = d.TargetSdk > 0 ? d.TargetSdk.ToString() : "—",
        ApkSizeText = d.ApkSize > 0 ? DeviceFile.FormatSize(d.ApkSize) : "—",
        FirstInstall = FormatTime(d.FirstInstallTime),
        LastUpdate = FormatTime(d.LastUpdateTime),
        Installer = d.Installer ?? "—",
        FlagsText = FormatFlags(d.Flags),
        Permissions = d.Permissions.OrderBy(x => x, StringComparer.Ordinal).ToList(),
        Activities = MarkExported(d.Activities),
        Services = MarkExported(d.Services),
        Receivers = MarkExported(d.Receivers),
        Providers = MarkExported(d.Providers),
    };

    /// <summary>回退路径：dumpsys package 取版本 / 时间 / 安装来源 / 权限，APK 解析结果取四大组件。</summary>
    private async Task<AppDetailData> FromDumpsysAsync(AppInfo app, string serial, CachedAppMeta meta,
        CancellationToken ct)
    {
        var dump = await AppSession.Adb.RunShellAsync($"dumpsys package {app.Package}", serial, ct);
        var outText = dump.StdOut;
        string G(Regex rx) => rx.Match(outText) is { Success: true } m ? m.Groups[1].Value : "—";

        // dumpsys 里的 requested permissions 块
        var dumpPerms = AdbService.ExtractDumpsysPermissions(outText);

        // 合并 manifest 与 dumpsys 的权限并去重
        var allPerms = meta.ManifestPermissions
            .Concat(dumpPerms)
            .Distinct()
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var wc2 = await AppSession.Adb.RunShellAsync($"wc -c < {Quote(app.ApkPath)}", serial, ct);
        var flags = PkgFlagsRegex().Match(outText) is { Success: true } fm ? fm.Groups[1].Value : "";

        return new AppDetailData
        {
            Label = meta.Label,
            ApkPath = app.ApkPath,
            VersionName = G(VersionNameRegex()),
            VersionCode = G(VersionCodeRegex()),
            MinSdk = G(MinSdkRegex()),
            TargetSdk = G(TargetSdkRegex()),
            ApkSizeText = long.TryParse(wc2.StdOut.Trim(), out var sz) ? DeviceFile.FormatSize(sz) : "—",
            FirstInstall = G(FirstInstallRegex()).Trim(),
            LastUpdate = G(LastUpdateRegex()).Trim(),
            Installer = G(InstallerRegex()),
            FlagsText = FormatFlagNames(flags),
            Permissions = allPerms,
            Activities = meta.Activities,
            Services = meta.Services,
            Receivers = meta.Receivers,
            Providers = meta.Providers,
        };
    }

    /// <summary>从 dumpsys 的 pkgFlags 标记里挑出详情页展示的几项。</summary>
    private static string FormatFlagNames(string flags)
    {
        var joined = string.Join(" ", flags.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(ShownFlags.Contains));
        return joined.Length > 0 ? joined : "—";
    }

    /// <summary>ApplicationInfo.flags → 与 dumpsys pkgFlags 相同的标记名。</summary>
    private static string FormatFlags(int flags)
    {
        // ApplicationInfo.FLAG_*；STOPPED 是 @hide 常量，按位值写死
        var names = new List<string>();
        if ((flags & 0x1) != 0) names.Add("SYSTEM");
        if ((flags & 0x2) != 0) names.Add("DEBUGGABLE");
        if ((flags & 0x8) != 0) names.Add("PERSISTENT");
        if ((flags & (1 << 25)) != 0) names.Add("STOPPED");
        return names.Count == 0 ? "—" : string.Join(" ", names);
    }

    /// <summary>Unix 毫秒 → yyyy-MM-dd HH:mm:ss（本机时区），与 dumpsys 的写法一致。</summary>
    private static string FormatTime(long ms) =>
        ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";

    private static List<string> MarkExported(IReadOnlyList<KeyValuePair<string, bool>> components) =>
        components.Select(c => c.Value ? $"{c.Key} [exported]" : c.Key).ToList();

    private static void AppendSection(StringBuilder sb, string title, List<string> items)
    {
        sb.AppendLine();
        sb.AppendLine(string.Format(Strings.Apps_SectionHeaderFormat, title));
        if (items.Count == 0)
        {
            sb.AppendLine(Strings.Apps_SectionEmpty);
            return;
        }
        foreach (var item in items.Take(80)) sb.AppendLine($"  {item}");
        if (items.Count > 80) sb.AppendLine(string.Format(Strings.Apps_SectionTruncatedFormat, items.Count - 80));
    }

    private async Task InstallAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.Apps_PickApkTitle,
            Filter = Strings.Apps_ApkFilter,
            Multiselect = true,
        };
        if (dialog.ShowDialog() != true) return;

        await InstallBatchCoreAsync(serial, dialog.FileNames, ct);
    }

    /// <summary>拖拽入口：批量安装拖进页面的 APK 文件（文件夹会展开取其中全部 APK）。</summary>
    public Task InstallFilesFromDropAsync(IReadOnlyList<string> apkFiles) =>
        RunBusyAsync(ct => InstallBatchCoreAsync(DeviceStore.SelectedSerial, apkFiles, ct), cancellable: true);

    private async Task InstallBatchCoreAsync(string? serial, IReadOnlyList<string> apkFiles, CancellationToken ct)
    {
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (apkFiles.Count == 0) return;

        // "自动授权"只对这一批安装有意义，放进确认框里而不是常驻工具栏
        var confirm = ConfirmWindow.Show(Strings.Apps_PickApkTitle,
            string.Format(Strings.Apps_InstallConfirmFormat, apkFiles.Count),
            Strings.Apps_InstallOk, checkText: Strings.Apps_GrantPermissions);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        var ok = new List<string>();
        var failed = new List<string>();

        for (var i = 0; i < apkFiles.Count; i++)
        {
            var name = Path.GetFileName(apkFiles[i]);
            Status = string.Format(Strings.Apps_InstallingFormat, i + 1, apkFiles.Count, name);
            var result = await AppSession.Adb.InstallAsync(
                serial, apkFiles[i], replace: true, grantPermissions: confirm.Checked, ct: ct);

            if (result.Success) ok.Add(name);
            else failed.Add(string.Format(Strings.Apps_InstallFailedItemFormat, name,
                TranslateInstallError(result.Combined)));
        }

        var summary = failed.Count == 0
            ? string.Format(Strings.Apps_BatchInstallOkFormat, ok.Count, apkFiles.Count)
            : string.Format(Strings.Apps_BatchInstallFailFormat, ok.Count, apkFiles.Count, failed.Count,
                string.Join(Strings.Apps_BatchFailSeparator, failed));

        // 装完刷新列表，新装的应用直接出现；刷新会改写状态栏，所以最后再把结果写回去
        if (_loaded) await LoadAsync(ct);
        SetStatus(summary, failed.Count == 0 ? StatusKind.Success : StatusKind.Error);
    }

    private async Task UninstallAsync(AppInfo app)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        // "保留数据"只对这一次卸载有意义，放进确认框里
        var confirm = ConfirmWindow.Show(
            Strings.Apps_UninstallConfirmCaption,
            string.Format(Strings.Apps_UninstallConfirmNamedFormat,
                string.IsNullOrWhiteSpace(app.Label) ? app.Package : app.Label, app.Package),
            Strings.Apps_Uninstall, danger: true, checkText: Strings.Apps_KeepData);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        Status = string.Format(Strings.Apps_UninstallingFormat, app.Package);
        var result = await AppSession.Adb.UninstallAsync(serial, app.Package, confirm.Checked);

        if (result.Success)
        {
            if (ReferenceEquals(SelectedApp, app)) SelectedApp = null;
            Apps.Remove(app);
            SetStatus(string.Format(Strings.Apps_UninstalledFormat, app.Package), StatusKind.Success);
        }
        else
        {
            SetErrorFormat(Strings.Apps_UninstallFailedFormat, result.Combined.Trim());
        }
    }

    /// <summary>把 adb 安装错误码翻译成人话。</summary>
    internal static string TranslateInstallError(string output)
    {
        if (output.Contains("INSTALL_FAILED_ALREADY_EXISTS")) return Strings.Apps_ErrAlreadyExists;
        if (output.Contains("INSTALL_FAILED_INVALID_APK")) return Strings.Apps_ErrInvalidApk;
        if (output.Contains("INSTALL_FAILED_INSUFFICIENT_STORAGE")) return Strings.Apps_ErrStorage;
        if (output.Contains("INSTALL_FAILED_VERSION_DOWNGRADE")) return Strings.Apps_ErrDowngrade;
        if (output.Contains("INSTALL_PARSE_FAILED_NO_CERTIFICATES")) return Strings.Apps_ErrNoCert;
        if (output.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE")) return Strings.Apps_ErrUpdateIncompatible;
        if (output.Contains("INCOMPATIBLE")) return Strings.Apps_ErrIncompatible;
        return output.Trim();
    }
}
