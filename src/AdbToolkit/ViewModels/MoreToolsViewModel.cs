using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using AdbToolkit.Resources;
using AdbToolkit.Services;
using AdbToolkit.Views;

namespace AdbToolkit.ViewModels;

/// <summary>更多工具页：输入法、通知、代理、多用户、权限、Bugreport、Sideload、后台日志、ADB Server。</summary>
public class MoreToolsViewModel : BusyViewModel
{
    /// <summary>首次加载过哪台设备；换设备后重载。</summary>
    private string? _loadedSerial;

    public MoreToolsViewModel()
    {
        Status = Strings.More_Ready;

        ImeRefreshCommand = new RelayCommand(async () => await RunBusyAsync(() => LoadImeAsync()));
        ImeSetCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            if (SelectedIme is null) { Status = Strings.More_PickImeFirst; return; }
            var r = await RunShell($"ime set {AdbService.ShellArg(SelectedIme)}");
            if (AdbService.ShellFailed(r))
                SetFailed(r.Combined.Trim());
            else
                SetStatus(string.Format(Strings.More_ImeSwitchedFormat, SelectedIme), StatusKind.Success);
        }));

        NotifyPostCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var r = await RunShell(
                $"cmd notification post -S bigtext -t {AdbService.ShellArg(NotifyTitle.Trim())} {AdbService.ShellArg(NotifyTag.Trim())} {AdbService.ShellArg(NotifyContent.Trim())}");
            if (AdbService.ShellFailed(r))
                SetFailed(r.Combined.Trim());
            else
                SetStatus(Strings.More_NotifySent, StatusKind.Success);
        }));
        NotifyViewCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var r = await RunShell("dumpsys notification --noredact");
            NotifyOutput = r.Combined.Length > 8000 ? r.Combined[..8000] + Strings.More_TruncatedSuffix : r.Combined;
            Status = Strings.More_NotifyDumped;
        }));

        ProxySetCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var target = ProxyTarget.Trim();
            if (target.Length == 0) { Status = Strings.More_ProxyEnter; return; }
            var r = await RunShell($"settings put global http_proxy {AdbService.ShellArg(target)}");
            await LoadProxyAsync();
            if (AdbService.ShellFailed(r))
                SetFailed(r.Combined.Trim());
            else
                SetStatus(string.Format(Strings.More_ProxySetFormat, target), StatusKind.Success);
        }));
        ProxyClearCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var r = await RunShell("settings delete global http_proxy");
            await LoadProxyAsync();
            if (AdbService.ShellFailed(r))
                SetFailed(r.Combined.Trim());
            else
                SetStatus(Strings.More_ProxyCleared, StatusKind.Success);
        }));

        UserRefreshCommand = new RelayCommand(async () => await RunBusyAsync(() => LoadUsersAsync()));
        UserCreateCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var name = NewUserName.Trim();
            if (name.Length == 0) { Status = Strings.More_EnterUserName; return; }
            var r = await RunShell($"pm create-user {AdbService.ShellArg(name)}");
            if (AdbService.ShellFailed(r))
                SetFailed(r.Combined.Trim());
            else
                SetStatus(r.Combined.Trim(), StatusKind.Success);
            await LoadUsersAsync();
        }));
        UserRemoveCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            if (SelectedUserText is null) { Status = Strings.More_PickUserFirst; return; }
            var id = ExtractUserId(SelectedUserText);
            if (id is null) { SetError(Strings.More_UsersParseFailed); return; }

            // 删用户连带该用户的全部数据，必须确认
            var confirm = ConfirmWindow.Show(Strings.More_UserRemoveCaption,
                string.Format(Strings.More_UserRemoveConfirmFormat, id),
                Strings.Common_Delete, danger: true);
            if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

            var r = await RunShell($"pm remove-user {id}");
            if (AdbService.ShellFailed(r))
                SetFailed(r.Combined.Trim());
            else
                SetStatus(string.Format(Strings.More_UserRemovedFormat, id), StatusKind.Success);
            await LoadUsersAsync();
        }));

        PermissionGrantCommand = new RelayCommand(async p =>
        {
            var grant = p as string == "grant";
            await RunBusyAsync(async () =>
            {
                var pkg = PermPackage.Trim();
                var perm = PermName.Trim();
                if (pkg.Length == 0 || perm.Length == 0) { Status = Strings.More_PermEnterBoth; return; }
                var r = await RunShell($"pm {(grant ? "grant" : "revoke")} {AdbService.ShellArg(pkg)} {AdbService.ShellArg(perm)}");
                if (AdbService.ShellFailed(r))
                    SetFailed(r.Combined.Trim());
                else
                    SetStatus(string.Format(grant ? Strings.More_PermGrantedFormat : Strings.More_PermRevokedFormat,
                        perm, pkg), StatusKind.Success);
            });
        });

        BugreportCommand = new RelayCommand(async () => await RunBusyAsync(ct => BugreportAsync(ct), cancellable: true));
        OpenBugreportFolderCommand = new RelayCommand(OpenBugreportFolder);
        ServerKillCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var r = await AppSession.Adb.RunAsync("kill-server");
            if (r.ExitCode != 0)
                SetFailed(r.Combined.Trim());
            else
                SetStatus(Strings.More_ServerKilled, StatusKind.Success);
        }));
        ServerStartCommand = new RelayCommand(async () => await RunBusyAsync(async () =>
        {
            var r = await AppSession.Adb.RunAsync("start-server");
            if (r.ExitCode != 0)
                SetFailed(r.Combined.Trim());
            else
                SetStatus(Strings.More_ServerStarted, StatusKind.Success);
        }));

        SideloadCommand = new RelayCommand(async () => await RunBusyAsync(SideloadAsync, cancellable: true));

        LogBufStartCommand = new RelayCommand(async () => await RunBusyAsync(DeviceLogStartAsync));
        LogBufStopCommand = new RelayCommand(async () => await RunBusyAsync(DeviceLogStopAsync));
        LogBufPullCommand = new RelayCommand(async () => await RunBusyAsync(DeviceLogPullAsync, cancellable: true));

        // 换设备后输入法 / 用户 / 代理都是旧设备的，清掉重载
        DeviceStore.SelectionChanged += (oldSerial, newSerial) =>
        {
            if (oldSerial == newSerial) return;
            _loadedSerial = null;
            Imes.Clear();
            Users.Clear();
            ProxyCurrent = "";
            OnPropertyChanged(nameof(ProxyCurrentDisplay));
            if (oldSerial is null) return;
            Status = Strings.Common_DeviceChanged;
        };
    }

    // ---------- 输入法 ----------
    public ObservableCollection<string> Imes { get; } = new();
    private string? _selectedIme;
    public string? SelectedIme { get => _selectedIme; set => SetProperty(ref _selectedIme, value); }

    // ---------- 通知 ----------
    private string _notifyTitle = Strings.More_NotifyDefaultTitle;
    public string NotifyTitle { get => _notifyTitle; set => SetProperty(ref _notifyTitle, value); }
    private string _notifyContent = Strings.More_NotifyDefaultContent;
    public string NotifyContent { get => _notifyContent; set => SetProperty(ref _notifyContent, value); }
    private string _notifyTag = "adbtoolkit";
    public string NotifyTag { get => _notifyTag; set => SetProperty(ref _notifyTag, value); }
    private string _notifyOutput = "";
    public string NotifyOutput { get => _notifyOutput; private set => SetProperty(ref _notifyOutput, value); }

    // ---------- 代理 ----------
    private string _proxyTarget = "";
    public string ProxyTarget { get => _proxyTarget; set => SetProperty(ref _proxyTarget, value); }
    private string _proxyCurrent = "";
    public string ProxyCurrent { get => _proxyCurrent; private set => SetProperty(ref _proxyCurrent, value); }

    /// <summary>带"当前："前缀的显示文本（语言相关，不走 StringFormat）。</summary>
    public string ProxyCurrentDisplay => string.Format(Strings.More_ProxyCurrentFormat, ProxyCurrent);

    // ---------- 多用户 ----------
    public ObservableCollection<string> Users { get; } = new();
    private string? _selectedUserText;
    public string? SelectedUserText { get => _selectedUserText; set => SetProperty(ref _selectedUserText, value); }
    private string _newUserName = "";
    public string NewUserName { get => _newUserName; set => SetProperty(ref _newUserName, value); }

    // ---------- 权限 ----------
    private string _permPackage = "";
    public string PermPackage { get => _permPackage; set => SetProperty(ref _permPackage, value); }
    private string _permName = "";
    public string PermName { get => _permName; set => SetProperty(ref _permName, value); }

    // ---------- Bugreport ----------
    private string _bugreportPath = "";
    public string BugreportPath { get => _bugreportPath; private set => SetProperty(ref _bugreportPath, value); }

    // ---------- Sideload ----------
    private string _sideloadZip = "";
    public string SideloadZip { get => _sideloadZip; set => SetProperty(ref _sideloadZip, value); }

    // ---------- 后台日志 ----------
    public ObservableCollection<string> LogBuffers { get; } = new() { "main", "system", "crash", "kernel", "all" };
    private string _selectedLogBuffer = "main";
    public string SelectedLogBuffer { get => _selectedLogBuffer; set => SetProperty(ref _selectedLogBuffer, value); }
    private bool _isDeviceLogRunning;
    public bool IsDeviceLogRunning
    {
        get => _isDeviceLogRunning;
        private set => SetProperty(ref _isDeviceLogRunning, value);
    }

    public RelayCommand ImeRefreshCommand { get; }
    public RelayCommand ImeSetCommand { get; }
    public RelayCommand NotifyPostCommand { get; }
    public RelayCommand NotifyViewCommand { get; }
    public RelayCommand ProxySetCommand { get; }
    public RelayCommand ProxyClearCommand { get; }
    public RelayCommand UserRefreshCommand { get; }
    public RelayCommand UserCreateCommand { get; }
    public RelayCommand UserRemoveCommand { get; }
    public RelayCommand PermissionGrantCommand { get; }
    public RelayCommand BugreportCommand { get; }
    public RelayCommand OpenBugreportFolderCommand { get; }
    public RelayCommand ServerKillCommand { get; }
    public RelayCommand ServerStartCommand { get; }
    public RelayCommand SideloadCommand { get; }
    public RelayCommand LogBufStartCommand { get; }
    public RelayCommand LogBufStopCommand { get; }
    public RelayCommand LogBufPullCommand { get; }

    private async Task<AdbResult> RunShell(string cmd, CancellationToken ct = default)
    {
        var serial = DeviceStore.SelectedSerial ?? throw new InvalidOperationException(Strings.Common_SelectDeviceFirst);
        return await AppSession.Adb.RunShellAsync(cmd, serial, ct);
    }

    /// <summary>首次进入加载输入法 / 代理 / 用户；换设备后重新加载。</summary>
    public Task LoadOnNavigateAsync() => RunBusyAsync(async ct =>
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (_loadedSerial == serial && Imes.Count > 0) return;

        Status = Strings.Common_Busy;
        _loadedSerial = serial;
        await LoadImeAsync(ct);
        await LoadProxyAsync(ct);
        await LoadUsersAsync(ct);
        await RefreshDeviceLogStateAsync(serial, ct);
    });

    // ---------- 输入法 ----------

    private async Task LoadImeAsync(CancellationToken ct = default)
    {
        var r = await RunShell("ime list -s", ct);
        Imes.Clear();
        foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Imes.Add(line.Trim());
        Status = string.Format(Strings.More_ImeCountFormat, Imes.Count);
    }

    // ---------- 代理 ----------

    private async Task LoadProxyAsync(CancellationToken ct = default)
    {
        var r = await RunShell("settings get global http_proxy", ct);
        var value = r.StdOut.Trim();
        ProxyCurrent = value.Length == 0 || value == ":0" || value == "null"
            ? Strings.More_ProxyNotSet
            : value;
        OnPropertyChanged(nameof(ProxyCurrentDisplay));
    }

    // ---------- 多用户 ----------

    private async Task LoadUsersAsync(CancellationToken ct = default)
    {
        var users = await RunShell("pm list users", ct);
        var current = await RunShell("am get-current-user", ct);
        Users.Clear();
        foreach (var raw in users.StdOut.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("UserInfo{")) continue;
            Users.Add(line + (line.Contains($":{current.StdOut.Trim()}:") ? Strings.More_UserCurrentSuffix : ""));
        }
        if (Users.Count == 0) Users.Add(Strings.More_UsersParseFailed);
    }

    private static int? ExtractUserId(string userInfo)
    {
        var start = userInfo.IndexOf('{');
        var end = userInfo.IndexOf(':', start);
        return start >= 0 && end > start && int.TryParse(userInfo[(start + 1)..end], out var id) ? id : null;
    }

    // ---------- Bugreport ----------

    private async Task BugreportAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial
                     ?? throw new InvalidOperationException(Strings.Common_SelectDeviceFirst);
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "AdbToolkit");
        Directory.CreateDirectory(dir);
        var zip = Path.Combine(dir, $"bugreport_{DateTime.Now:yyyyMMdd_HHmmss}.zip");

        Status = Strings.More_BugreportRunning;
        var r = await AppSession.Adb.RunArgsAsync(["bugreport", zip], serial, ct, Timeout.InfiniteTimeSpan);
        BugreportPath = zip;
        if (r.Success)
            SetStatus(string.Format(Strings.More_BugreportSavedFormat, zip), StatusKind.Success);
        else
            SetErrorFormat(Strings.More_BugreportFailedFormat, r.Combined.Trim());
    }

    private void OpenBugreportFolder()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "AdbToolkit");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_OpenFailedFormat, ex.Message);
        }
    }

    // ---------- Sideload ----------

    private async Task SideloadAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        var zip = SideloadZip.Trim().Trim('"');
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (zip.Length == 0 || !File.Exists(zip)) { Status = Strings.More_PickValidOta; return; }

        var confirm = ConfirmWindow.Show("Sideload", Strings.More_SideloadConfirm,
            Strings.More_SideloadRun, danger: true);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        var rb = await AppSession.Adb.RunAsync("reboot sideload", serial, ct);
        if (rb.ExitCode != 0)
        {
            SetErrorFormat(Strings.More_RebootFailedFormat, rb.Combined.Trim());
            return;
        }

        Status = Strings.More_WaitingSideload;
        // wait-for-sideload 可能一直等下去：最多等 90 秒，超时给出明确提示（应用取消同样走"已取消"）
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await AppSession.Adb.RunAsync("wait-for-sideload", serial, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            SetError(Strings.More_SideloadTimeout);
            return;
        }

        Status = Strings.More_SideloadPushing;
        var r = await AppSession.Adb.RunArgsAsync(["sideload", zip], serial, ct, Timeout.InfiniteTimeSpan);
        if (r.Success)
            SetStatus(Strings.More_SideloadDone, StatusKind.Success);
        else
            SetErrorFormat(Strings.More_SideloadFailedFormat, r.Combined.Trim());
    }

    // ---------- 设备端后台日志 ----------

    private const string DeviceLogPidFile = "/data/local/tmp/adbforge_bglog.pid";

    private async Task DeviceLogStartAsync()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        var buf = SelectedLogBuffer == "all" ? "-b all" : $"-b {SelectedLogBuffer}";
        await AppSession.Adb.RunShellAsync(
            $"sh -c 'nohup logcat -v time {buf} > /sdcard/adbtoolkit_logcat.txt 2>&1 & echo $! > {DeviceLogPidFile}'", serial);
        // nohup 起进程需要一点时间，立刻检查会误判为没起来
        await Task.Delay(600);
        var running = await RefreshDeviceLogStateAsync(serial);
        if (running)
            SetStatus(Strings.More_DeviceLogStarted, StatusKind.Success);
        else
            SetError(Strings.More_DeviceLogStartFailed);
    }

    private async Task DeviceLogStopAsync()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        // 优先精准停止由本功能启动的 PID，避免误杀 Logcat 页面正在运行的 logcat 进程
        await AppSession.Adb.RunShellAsync(
            $"sh -c 'if [ -f {DeviceLogPidFile} ]; then kill $(cat {DeviceLogPidFile}) 2>/dev/null; rm -f {DeviceLogPidFile}; else pkill -f \"adbtoolkit_logcat.txt\" 2>/dev/null; fi'",
            serial);
        var running = await RefreshDeviceLogStateAsync(serial);
        if (running)
            SetError(Strings.More_DeviceLogStopFailed);
        else
            SetStatus(Strings.More_DeviceLogStopped, StatusKind.Success);
    }

    /// <summary>检查记录的后台日志 PID 是否存活（应用重启后也能恢复真实状态）。</summary>
    private async Task<bool> RefreshDeviceLogStateAsync(string serial, CancellationToken ct = default)
    {
        var r = await AppSession.Adb.RunShellAsync(
            $"sh -c 'if [ -f {DeviceLogPidFile} ]; then kill -0 $(cat {DeviceLogPidFile}) 2>/dev/null && echo RUNNING; fi'",
            serial, ct);
        IsDeviceLogRunning = r.StdOut.Contains("RUNNING", StringComparison.Ordinal);
        return IsDeviceLogRunning;
    }

    private async Task DeviceLogPullAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "AdbToolkit");
        Directory.CreateDirectory(dir);
        var local = Path.Combine(dir, $"device_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        var r = await AppSession.Adb.PullAsync(serial, "/sdcard/adbtoolkit_logcat.txt", local, ct);
        if (r.Success)
            SetStatus(string.Format(Strings.More_DeviceLogPulledFormat, local), StatusKind.Success);
        else
            SetErrorFormat(Strings.Common_FailedFormat, r.Combined.Trim());
    }
}
