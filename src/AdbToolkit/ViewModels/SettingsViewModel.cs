using System.Diagnostics;
using System.Windows;
using AdbToolkit.Models;
using System.IO;
using System.Text;
using AdbToolkit.Resources;
using AdbToolkit.Services;
using AdbToolkit.Views;

namespace AdbToolkit.ViewModels;

/// <summary>设置选项（主题 / 语言下拉的条目）。</summary>
public class SettingOption
{
    public string Code { get; init; } = "";

    public string DisplayName { get; init; } = "";
}

/// <summary>设置页：adb 路径、主题、语言、托盘行为、更新检查、应用缓存清理、关于与隐私。</summary>
public class SettingsViewModel : BusyViewModel
{
    /// <summary>发现新版时的 Release 页面地址（"打开发布页"用）。</summary>
    private string? _releasePageUrl;

    public SettingsViewModel()
    {
        Status = "";

        BrowseCommand = new RelayCommand(Browse);
        SaveCommand = new RelayCommand(Save);
        TestCommand = new RelayCommand(async () => await RunBusyAsync(TestAsync));
        RefreshCacheCommand = new RelayCommand(RefreshCacheInfo);
        ClearPcCacheCommand = new RelayCommand(async () => await RunBusyAsync(ClearPcCacheAsync));
        ClearDeviceFilesCommand = new RelayCommand(async () => await RunBusyAsync(ClearDeviceFilesAsync));
        CheckUpdateCommand = new RelayCommand(async () =>
            await RunBusyAsync(ct => CheckUpdateAsync(ct), cancellable: true));
        OpenLogsCommand = new RelayCommand(OpenLogs);
        OpenReleasePageCommand = new RelayCommand(OpenReleasePage);

        // 选中项必须引用 ItemsSource 列表中的实例，否则 ComboBox 显示空白
        _selectedTheme = Themes.FirstOrDefault(t => t.Code.Equals(AppSession.Settings.Theme, StringComparison.OrdinalIgnoreCase))
                         ?? Themes[0];
        _selectedLanguage = Languages.FirstOrDefault(l => l.Code.Equals(AppSession.Settings.Language, StringComparison.OrdinalIgnoreCase))
                            ?? Languages[0];
        RefreshCacheInfo();
    }

    private string _adbPath = AppSession.Adb.AdbPath;
    public string AdbPath
    {
        get => _adbPath;
        set => SetProperty(ref _adbPath, value);
    }

    /// <summary>右侧输出框：adb version 输出等长文本。</summary>
    private string _testResult = "";
    public string TestResult
    {
        get => _testResult;
        set => SetProperty(ref _testResult, value);
    }

    private string _cacheInfoText = "";
    public string CacheInfoText
    {
        get => _cacheInfoText;
        private set => SetProperty(ref _cacheInfoText, value);
    }

    // ---------- 外观 ----------

    public List<SettingOption> Themes { get; } = new()
    {
        new() { Code = ThemeManager.Light, DisplayName = Strings.Settings_ThemeLight },
        new() { Code = ThemeManager.Dark, DisplayName = Strings.Settings_ThemeDark },
    };

    private SettingOption _selectedTheme = null!;
    public SettingOption SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (!SetProperty(ref _selectedTheme, value)) return;
            AppSession.Settings.Theme = value.Code;
            AppSession.Settings.Save();
            ThemeManager.Apply(value.Code);
            SetStatus(string.Format(Strings.Settings_ThemeRestartFormat, value.DisplayName), StatusKind.Success);
        }
    }

    // ---------- 语言 ----------

    public List<SettingOption> Languages { get; } = new()
    {
        new() { Code = "zh", DisplayName = Strings.Settings_LangZh },
        new() { Code = "en", DisplayName = Strings.Settings_LangEn },
    };

    private SettingOption _selectedLanguage = null!;
    public SettingOption SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (!SetProperty(ref _selectedLanguage, value)) return;
            AppSession.Settings.Language = value.Code;
            AppSession.Settings.Save();
            Status = Strings.Settings_LanguageRestartHint;
        }
    }

    // ---------- 托盘 ----------

    private bool _hideToTrayOnClose = AppSession.Settings.HideToTrayOnClose;
    public bool HideToTrayOnClose
    {
        get => _hideToTrayOnClose;
        set
        {
            if (SetProperty(ref _hideToTrayOnClose, value))
            {
                AppSession.Settings.HideToTrayOnClose = value;
                AppSession.Settings.Save();
            }
        }
    }

    // ---------- 更新 ----------

    public string VersionText => $"v{UpdateService.CurrentVersion}";

    private string _updateUrl = AppSession.Settings.UpdateUrl;
    public string UpdateUrl
    {
        get => _updateUrl;
        set
        {
            if (SetProperty(ref _updateUrl, value))
            {
                AppSession.Settings.UpdateUrl = value;
                AppSession.Settings.Save();
            }
        }
    }

    // ---------- 命令 ----------

    public RelayCommand BrowseCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand TestCommand { get; }
    public RelayCommand RefreshCacheCommand { get; }
    public RelayCommand ClearPcCacheCommand { get; }
    public RelayCommand ClearDeviceFilesCommand { get; }
    public RelayCommand CheckUpdateCommand { get; }
    public RelayCommand OpenLogsCommand { get; }
    public RelayCommand OpenReleasePageCommand { get; }

    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.Settings_BrowseTitle,
            Filter = "adb.exe|adb.exe",
            InitialDirectory = Path.GetDirectoryName(AdbPath) ?? "C:\\",
        };
        if (dialog.ShowDialog() == true) AdbPath = dialog.FileName;
    }

    /// <summary>
    /// 保存 adb 路径。留空 = 自动探测（与界面说明一致）；填了但文件不存在则不保存，
    /// 避免一个错误路径让所有页面立刻失效。
    /// </summary>
    private void Save()
    {
        var path = AdbPath.Trim();
        if (path.Length == 0)
        {
            path = AdbService.DetectAdbPath();
            if (path == "adb")
            {
                SetError(Strings.Settings_AdbNotFound);
                return;
            }
            AdbPath = path;
            AppSession.ApplyAdbPath(path);
            SetStatus(string.Format(Strings.Settings_AdbDetectedFormat, path), StatusKind.Success);
            return;
        }

        if (!File.Exists(path))
        {
            SetError(Strings.Settings_AdbPathInvalid);
            return;
        }

        AppSession.ApplyAdbPath(path);
        SetStatus(string.Format(Strings.Settings_SavedFormat, path), StatusKind.Success);
    }

    /// <summary>检测：只运行该路径下的 adb version，不改动全局设置。</summary>
    private async Task TestAsync()
    {
        var path = AdbPath.Trim();
        if (path.Length == 0) path = AdbService.DetectAdbPath();

        Status = Strings.Settings_AdbTesting;
        TestResult = "";
        var (ok, output) = await AdbService.ProbeVersionAsync(path);
        TestResult = output;
        if (ok)
            SetStatus(string.Format(Strings.Settings_SavedFormat, path), StatusKind.Success);
        else
            SetErrorFormat(Strings.Settings_TestFailedFormat, output);
    }

    private async Task CheckUpdateAsync(CancellationToken ct)
    {
        var url = UpdateUrl.Trim();
        if (url.Length == 0)
        {
            await CheckGitHubUpdateAsync(ct);
            return;
        }

        Status = Strings.Settings_CheckingUpdate;
        var result = await UpdateService.CheckAsync(url, ct);
        Status = result.Message;
        if (result.HasNewVersion && !string.IsNullOrEmpty(result.DownloadUrl))
        {
            var open = ConfirmWindow.Show(Strings.Settings_NewVersionFound, Strings.Settings_OpenDownloadPrompt);
            if (open is { Ok: true }) UpdateService.OpenDownloadUrl(result.DownloadUrl);
        }
    }

    /// <summary>默认来源：GitHub Releases（发现新版直接下载安装包）。</summary>
    private async Task CheckGitHubUpdateAsync(CancellationToken ct)
    {
        Status = Strings.Update_GitHubChecking;
        TestResult = "";
        var result = await UpdateService.CheckGitHubAsync(ct);
        Status = result.Message;
        _releasePageUrl = result.PageUrl;

        if (!result.HasNewVersion) return;

        if (string.IsNullOrEmpty(result.AssetUrl) || string.IsNullOrEmpty(result.AssetName))
        {
            // Release 未附带安装包：提示手动打开发布页（不自动弹浏览器）
            SetStatus(string.Format(Strings.Update_OpenPageHintFormat, result.PageUrl));
            return;
        }

        var sizeMb = result.AssetSize / 1024.0 / 1024.0;
        var go = ConfirmWindow.Show(
            Strings.Settings_NewVersionFound,
            string.Format(Strings.Update_DownloadPromptFormat,
                result.AssetName, sizeMb.ToString("F1"),
                string.IsNullOrEmpty(result.Notes) ? "" : "\n" + result.Notes + "\n"));

        if (go is not { Ok: true })
        {
            SetStatus(string.Format(Strings.Update_OpenPageHintFormat, result.PageUrl));
            return;
        }

        try
        {
            var lastPct = -1L;
            var dest = await UpdateService.DownloadReleaseAsync(result.AssetUrl, result.AssetName, (read, total) =>
            {
                if (total > 0)
                {
                    var pct = read * 100 / total;
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        var msg = string.Format(Strings.Update_DownloadingFormat,
                            pct, read / 1024.0 / 1024.0, total / 1024.0 / 1024.0);
                        Application.Current?.Dispatcher.BeginInvoke(() => Status = msg);
                    }
                }
                else
                {
                    var mb = read / (1024 * 1024);
                    if (mb != lastPct)
                    {
                        lastPct = mb;
                        var msg = $"{read / 1024.0 / 1024.0:F1} MB";
                        Application.Current?.Dispatcher.BeginInvoke(() => Status = msg);
                    }
                }
            }, ct, result.ChecksumUrl);
            SetStatus(string.Format(Strings.Update_DownloadedFormat, dest), StatusKind.Success);
            Process.Start("explorer.exe", $"/select,\"{dest}\"");
        }
        catch (OperationCanceledException)
        {
            SetError(Strings.Update_DownloadCancelled);
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Update_DownloadFailedFormat, ex.Message);
        }
    }

    private void OpenReleasePage()
    {
        if (string.IsNullOrEmpty(_releasePageUrl))
        {
            Status = Strings.Update_NoReleasePageKnown;
            return;
        }
        UpdateService.OpenDownloadUrl(_releasePageUrl);
    }

    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(LogService.LogDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = LogService.LogDir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Settings_OpenLogsFailedFormat, ex.Message);
        }
    }

    // ---------- 应用缓存 ----------

    /// <summary>刷新缓存统计（页面进入时由视图触发，避免显示过期数字）。</summary>
    public void RefreshCacheInfo()
    {
        var sb = new StringBuilder();

        var metaPath = AppMetaCache.CacheFilePath;
        if (File.Exists(metaPath))
        {
            var fi = new FileInfo(metaPath);
            sb.AppendLine(string.Format(Strings.Settings_CacheMetaFormat,
                DeviceFile.FormatSize(fi.Length), AppMetaCache.Map.Count));
        }
        else
        {
            sb.AppendLine(Strings.Settings_CacheMetaNone);
        }

        var tempDir = AppMetaCache.TempApkDir;
        if (Directory.Exists(tempDir))
        {
            var files = Directory.GetFiles(tempDir);
            var total = files.Sum(f => new FileInfo(f).Length);
            sb.AppendLine(string.Format(Strings.Settings_CacheTempFormat,
                DeviceFile.FormatSize(total), files.Length));
        }
        else
        {
            sb.AppendLine(Strings.Settings_CacheTempNone);
        }

        CacheInfoText = sb.ToString();
    }

    private async Task ClearPcCacheAsync()
    {
        var confirm = ConfirmWindow.Show(
            Strings.Settings_ClearPcCacheCaption,
            Strings.Settings_ClearPcCacheConfirm,
            Strings.Common_Delete, danger: true);
        if (confirm is not { Ok: true }) return;

        AppMetaCache.ClearAndReset();

        var tempDir = AppMetaCache.TempApkDir;
        try
        {
            if (Directory.Exists(tempDir))
                await Task.Run(() => Directory.Delete(tempDir, true));
        }
        catch (Exception ex)
        {
            SetFailed(ex.Message);
            return;
        }

        RefreshCacheInfo();
        SetStatus(Strings.Settings_CacheCleared, StatusKind.Success);
    }

    private async Task ClearDeviceFilesAsync()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null)
        {
            Status = Strings.Common_SelectDeviceFirst;
            return;
        }

        // 本工具会在设备端创建这些文件（后台日志 / 录屏残留 / 设备端应用信息 helper），删除前列出让用户确认
        var ls = await AppSession.Adb.RunShellAsync(
            "ls /sdcard/adbtoolkit_logcat.txt /sdcard/adbtoolkit_record.mp4 /data/local/tmp/adbforge-appinfo-*.jar /data/local/tmp/adbforge_bglog.pid 2>/dev/null",
            serial);
        var names = ls.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).ToList();
        if (names.Count == 0)
        {
            Status = Strings.Settings_NoToolFilesOnDevice;
            return;
        }

        var confirm = ConfirmWindow.Show(Strings.Settings_CacheTitle,
            string.Format(Strings.Settings_ClearDeviceConfirmFormat, string.Join("\n", names)),
            Strings.Common_Delete, danger: true);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        var r = await AppSession.Adb.RunShellAsync(
            "rm -f /sdcard/adbtoolkit_logcat.txt /sdcard/adbtoolkit_record.mp4 /data/local/tmp/adbforge-appinfo-*.jar /data/local/tmp/adbforge_bglog.pid",
            serial);
        if (AdbService.ShellFailed(r))
            SetFailed(r.Combined.Trim());
        else
            SetStatus(string.Format(Strings.Settings_CleanedDeviceFilesFormat, string.Join(", ", names)),
                StatusKind.Success);
    }
}
