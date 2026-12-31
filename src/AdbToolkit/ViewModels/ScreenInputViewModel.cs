using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using AdbToolkit.Resources;
using AdbToolkit.Services;

namespace AdbToolkit.ViewModels;

/// <summary>屏幕与输入页：截图、录屏、快捷键、文本/坐标注入、UI dump、Monkey。</summary>
public class ScreenInputViewModel : BusyViewModel
{
    private Process? _recordProcess;
    private Process? _monkeyProcess;

    /// <summary>录屏绑定启动时的设备；停止 / 拉取都作用于它，与当前选中的设备无关。</summary>
    private string? _recordSerial;

    /// <summary>用户主动停止录屏时置位；否则进程退出按自然结束处理（自动拉取）。</summary>
    private bool _recordUserStop;

    /// <summary>所有存活页面（页面缓存复用，VM 与应用同生命周期），应用退出时统一收尾。</summary>
    private static readonly List<ScreenInputViewModel> Alive = new();

    public ScreenInputViewModel()
    {
        ShotFolder = AppSession.Settings.ScreenShotDir is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "AdbToolkit");

        QuickKeys = new List<QuickKey>
        {
            new(Strings.Screen_KeyWake, "input keyevent 224"),
            new(Strings.Screen_KeySleep, "input keyevent 223"),
            new(Strings.Screen_KeyPower, "input keyevent 26"),
            new(Strings.Screen_KeyBack, "input keyevent 4"),
            new(Strings.Screen_KeyHome, "input keyevent 3"),
            new(Strings.Screen_KeyMenu, "input keyevent 82"),
            new(Strings.Screen_KeyVolUp, "input keyevent 24"),
            new(Strings.Screen_KeyVolDown, "input keyevent 25"),
            new(Strings.Screen_KeyMute, "input keyevent 164"),
            new(Strings.Screen_KeyScreenshot, "input keyevent 120"),
            new(Strings.Screen_KeyUnlock, "wm dismiss-keyguard"),
            new(Strings.Screen_KeyExpandNotify, "cmd statusbar expand-notifications"),
            new(Strings.Screen_KeyCollapsePanel, "cmd statusbar collapse"),
        };

        Bitrates = new List<string> { "4", "8", "12", "20" };
        Sizes = new List<string> { Strings.Screen_DefaultSize, "1280x720", "1920x1080" };
        Status = Strings.More_Ready;

        ShotCommand = new RelayCommand(async () => await RunBusyAsync(ShotAsync, cancellable: true));
        OpenFolderCommand = new RelayCommand(OpenFolder);
        RecordStartCommand = new RelayCommand(async () => await RunBusyAsync(RecordStartAsync), () => !IsRecording);
        RecordStopCommand = new RelayCommand(async () => await RunBusyAsync(ct => RecordStopAsync(auto: false, ct), cancellable: true), () => IsRecording);
        QuickKeyCommand = new RelayCommand(async p =>
        {
            if (p is string cmd) await RunQuietAsync(cmd);
        });
        SendTextCommand = new RelayCommand(async () => await RunBusyAsync(SendTextAsync));
        TapCommand = new RelayCommand(async () =>
        {
            if (!int.TryParse(TapX.Trim(), out var x) || !int.TryParse(TapY.Trim(), out var y))
            {
                SetError(Strings.Perf_EnterValidNumber);
                return;
            }
            await RunQuietAsync($"input tap {x} {y}");
        });
        SwipeCommand = new RelayCommand(async () =>
        {
            if (!int.TryParse(SwipeX1.Trim(), out var x1) || !int.TryParse(SwipeY1.Trim(), out var y1) ||
                !int.TryParse(SwipeX2.Trim(), out var x2) || !int.TryParse(SwipeY2.Trim(), out var y2) ||
                !int.TryParse(SwipeMs.Trim(), out var ms) || ms <= 0)
            {
                SetError(Strings.Perf_EnterValidNumber);
                return;
            }
            await RunQuietAsync($"input swipe {x1} {y1} {x2} {y2} {ms}");
        });
        UiDumpCommand = new RelayCommand(async () => await RunBusyAsync(UiDumpAsync, cancellable: true));
        MonkeyStartCommand = new RelayCommand(async () => await RunBusyAsync(MonkeyStartAsync), () => !IsMonkeyRunning);
        MonkeyStopCommand = new RelayCommand(MonkeyStop, () => IsMonkeyRunning);

        lock (Alive) Alive.Add(this);

        // 录屏绑定启动时的设备：切换选择只提示，不杀录制；Monkey 切设备时停止避免误导
        DeviceStore.SelectionChanged += (oldSerial, newSerial) =>
        {
            if (oldSerial == newSerial) return;
            if (IsMonkeyRunning) MonkeyStop();
            if (IsRecording && _recordSerial != null && _recordSerial != newSerial)
                SetStatus(string.Format(Strings.Screen_RecordingOnOtherDeviceFormat, _recordSerial), StatusKind.Error);
        };
    }

    /// <summary>应用退出时结束录屏 / Monkey 进程，避免残留 adb 客户端。</summary>
    public static void ShutdownAll()
    {
        lock (Alive)
        {
            foreach (var vm in Alive)
            {
                vm.KillProcess(ref vm._monkeyProcess);
                var recording = vm._recordProcess;
                vm._recordProcess = null;
                vm.IsRecording = false;
                vm.KillProcess(ref recording);
            }
            Alive.Clear();
        }
    }

    private void KillProcess(ref Process? p)
    {
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* 可能已退出 */ }
        p.Dispose();
        p = null;
    }

    public record QuickKey(string Label, string Command);

    public List<QuickKey> QuickKeys { get; }
    public ObservableCollection<string> MonkeyLog { get; } = new();

    public string ShotFolder { get => _shotFolder; private set => SetProperty(ref _shotFolder, value); }
    private string _shotFolder = "";

    public List<string> Bitrates { get; }
    public List<string> Sizes { get; }

    private string _selectedBitrate = "8";
    public string SelectedBitrate
    {
        get => _selectedBitrate;
        set => SetProperty(ref _selectedBitrate, value);
    }

    private int _timeLimit = 180;
    public int TimeLimit
    {
        get => _timeLimit;
        set => SetProperty(ref _timeLimit, value);
    }

    private string _selectedSize = Strings.Screen_DefaultSize;
    public string SelectedSize
    {
        get => _selectedSize;
        set => SetProperty(ref _selectedSize, value);
    }

    private bool _isRecording;
    public bool IsRecording
    {
        get => _isRecording;
        private set => SetProperty(ref _isRecording, value);
    }

    private string _inputText = "";
    public string InputText
    {
        get => _inputText;
        set => SetProperty(ref _inputText, value);
    }

    private string _tapX = "500";
    public string TapX { get => _tapX; set => SetProperty(ref _tapX, value); }
    private string _tapY = "500";
    public string TapY { get => _tapY; set => SetProperty(ref _tapY, value); }
    private string _swipeX1 = "500";
    public string SwipeX1 { get => _swipeX1; set => SetProperty(ref _swipeX1, value); }
    private string _swipeY1 = "800";
    public string SwipeY1 { get => _swipeY1; set => SetProperty(ref _swipeY1, value); }
    private string _swipeX2 = "500";
    public string SwipeX2 { get => _swipeX2; set => SetProperty(ref _swipeX2, value); }
    private string _swipeY2 = "300";
    public string SwipeY2 { get => _swipeY2; set => SetProperty(ref _swipeY2, value); }
    private string _swipeMs = "300";
    public string SwipeMs { get => _swipeMs; set => SetProperty(ref _swipeMs, value); }

    private string _monkeyPackage = "";
    public string MonkeyPackage { get => _monkeyPackage; set => SetProperty(ref _monkeyPackage, value); }
    private string _monkeyCount = "500";
    public string MonkeyCount { get => _monkeyCount; set => SetProperty(ref _monkeyCount, value); }
    private string _monkeyThrottle = "100";
    public string MonkeyThrottle { get => _monkeyThrottle; set => SetProperty(ref _monkeyThrottle, value); }
    private string _monkeySeed = "";
    public string MonkeySeed { get => _monkeySeed; set => SetProperty(ref _monkeySeed, value); }

    private bool _isMonkeyRunning;
    public bool IsMonkeyRunning
    {
        get => _isMonkeyRunning;
        private set => SetProperty(ref _isMonkeyRunning, value);
    }

    public RelayCommand ShotCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand RecordStartCommand { get; }
    public RelayCommand RecordStopCommand { get; }
    public RelayCommand QuickKeyCommand { get; }
    public RelayCommand SendTextCommand { get; }
    public RelayCommand TapCommand { get; }
    public RelayCommand SwipeCommand { get; }
    public RelayCommand UiDumpCommand { get; }
    public RelayCommand MonkeyStartCommand { get; }
    public RelayCommand MonkeyStopCommand { get; }

    private async Task RunQuietAsync(string shellCommand)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        try
        {
            var r = await AppSession.Adb.RunShellAsync(shellCommand, serial);
            if (r.Success)
                SetStatus(string.Format(Strings.Screen_ExecutedFormat, shellCommand), StatusKind.Success);
            else
                SetFailed(r.Combined.Trim());
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_FailedFormat, ex.Message);
        }
    }

    private async Task ShotAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        Directory.CreateDirectory(ShotFolder);
        var file = Path.Combine(ShotFolder, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        Status = Strings.Screen_TakingShot;
        var png = await AppSession.Adb.CaptureScreenAsync(serial, ct);
        await File.WriteAllBytesAsync(file, png, ct);
        SetStatus(string.Format(Strings.Common_SavedFormat, file), StatusKind.Success);
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(ShotFolder);
            AppSession.Settings.ScreenShotDir = ShotFolder;
            AppSession.Settings.Save();
            Process.Start(new ProcessStartInfo { FileName = ShotFolder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_OpenFailedFormat, ex.Message);
        }
    }

    private Task RecordStartAsync()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return Task.CompletedTask; }

        var devicePath = "/sdcard/adbtoolkit_record.mp4";
        var size = SelectedSize == Strings.Screen_DefaultSize ? null : SelectedSize;
        var limit = Math.Clamp(TimeLimit, 3, 180);
        _recordSerial = serial;
        _recordUserStop = false;
        IsRecording = true;

        // 退出回调必须比对进程引用：旧录屏被杀后回调晚到时，不能落到新一轮录制上
        Process? proc = null;
        proc = AppSession.Adb.StartScreenrecord(
            serial, devicePath,
            int.TryParse(SelectedBitrate, out var br) ? br : 8,
            limit,
            size,
            code => System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (proc is null || !ReferenceEquals(_recordProcess, proc)) return;
                OnRecordProcessExited(code);
            }));
        _recordProcess = proc;
        Status = string.Format(Strings.Screen_RecordingFormat, limit);
        return Task.CompletedTask;
    }

    /// <summary>录屏进程退出：用户停止 → 静默（停止流程自己拉取）；到时自然结束 → 自动拉取；异常退出 → 报错。</summary>
    private async void OnRecordProcessExited(int code)
    {
        if (!IsRecording) return;

        if (_recordUserStop) return; // RecordStopAsync 负责收尾

        _recordProcess = null;
        IsRecording = false;

        try
        {
            if (code == 0)
            {
                // 到时自然结束：文件留在设备上，自动拉回来
                SetStatus(Strings.Screen_RecordTimeUp);
                await RecordStopAsync(auto: true, CancellationToken.None);
            }
            else
            {
                SetErrorFormat(Strings.Screen_RecordFailedFormat, code);
            }
        }
        catch (Exception ex)
        {
            LogService.Error("录屏自动收尾失败", ex);
            SetErrorFormat(Strings.Common_FailedFormat, ex.Message);
        }
    }

    /// <summary>停止录屏（杀进程等设备收尾）并拉取视频到本机。auto=true 表示到时自然结束后的自动拉取。</summary>
    private async Task RecordStopAsync(bool auto, CancellationToken ct)
    {
        var serial = _recordSerial;
        var p = _recordProcess;
        _recordProcess = null;
        IsRecording = false;
        _recordUserStop = true;
        if (p is not null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
        }
        if (serial is null) return;

        // 设备端需要一点时间写入文件尾
        await Task.Delay(1500, ct);

        Directory.CreateDirectory(ShotFolder);
        var local = Path.Combine(ShotFolder, $"record_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
        Status = Strings.Screen_PullingRecord;
        var r = await AppSession.Adb.PullAsync(serial, "/sdcard/adbtoolkit_record.mp4", local, ct);
        if (r.Success)
        {
            SetStatus(string.Format(Strings.Screen_RecordSavedFormat, local), StatusKind.Success);
            await AppSession.Adb.RunShellAsync("rm -f /sdcard/adbtoolkit_record.mp4", serial, ct);
        }
        else if (!auto)
        {
            SetFailed(r.Combined.Trim());
        }
        else
        {
            SetError(Strings.Screen_RecordNoFile);
        }
    }

    private async Task SendTextAsync()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        var text = InputText;
        if (text.Length == 0) return;

        if (text.Any(c => c > 127))
        {
            Status = Strings.Screen_TextAsciiOnly;
            return;
        }
        var r = await AppSession.Adb.RunShellAsync($"input text {AdbService.ShellArg(text)}", serial);
        if (r.Success)
            SetStatus(Strings.Screen_TextInjected, StatusKind.Success);
        else
            SetFailed(r.Combined.Trim());
    }

    private async Task UiDumpAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        Status = Strings.Screen_UiDumping;
        var dump = await AppSession.Adb.RunShellAsync("uiautomator dump /sdcard/uidump.xml", serial, ct);
        if (AdbService.ShellFailed(dump))
        {
            SetErrorFormat(Strings.Screen_UiDumpFailedFormat, dump.Combined.Trim());
            return;
        }

        Directory.CreateDirectory(ShotFolder);
        var local = Path.Combine(ShotFolder, $"uidump_{DateTime.Now:yyyyMMdd_HHmmss}.xml");
        var pull = await AppSession.Adb.PullAsync(serial, "/sdcard/uidump.xml", local, ct);
        await AppSession.Adb.RunShellAsync("rm -f /sdcard/uidump.xml", serial, ct);
        if (pull.Success)
            SetStatus(string.Format(Strings.Screen_UiDumpSavedFormat, local), StatusKind.Success);
        else
            SetFailed(pull.Combined.Trim());
    }

    private Task MonkeyStartAsync()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return Task.CompletedTask; }
        var pkg = MonkeyPackage.Trim();
        if (pkg.Length == 0) { Status = Strings.Screen_EnterMonkeyPkg; return Task.CompletedTask; }

        if (!int.TryParse(MonkeyThrottle.Trim(), out var throttle) || throttle < 0 ||
            !int.TryParse(MonkeyCount.Trim(), out var count) || count <= 0)
        {
            SetError(Strings.Perf_EnterValidNumber);
            return Task.CompletedTask;
        }

        var seedPart = int.TryParse(MonkeySeed, out var seed) && seed > 0 ? $"-s {seed} " : "";
        var cmd = $"monkey -p {AdbService.ShellArg(pkg)} {seedPart}--throttle {throttle} -v {count}";

        MonkeyLog.Clear();
        IsMonkeyRunning = true;

        // 退出回调比对进程引用：停止（Kill）后的回调不再覆盖"已停止"提示
        Process? proc = null;
        proc = AppSession.Adb.StartShellProcess(serial, cmd,
            line =>
            {
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    MonkeyLog.Add(line);
                    if (MonkeyLog.Count > 300) MonkeyLog.RemoveAt(0);
                });
            },
            code =>
            {
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (proc is null || !ReferenceEquals(_monkeyProcess, proc)) return;
                    IsMonkeyRunning = false;
                    if (code == 0)
                        SetStatus(Strings.Screen_MonkeyDone, StatusKind.Success);
                    else
                        SetErrorFormat(Strings.Screen_MonkeyEndedFormat, code);
                });
            });
        _monkeyProcess = proc;
        Status = string.Format(Strings.Screen_MonkeyRunningFormat, pkg, count);
        return Task.CompletedTask;
    }

    private void MonkeyStop()
    {
        KillProcess(ref _monkeyProcess);
        IsMonkeyRunning = false;
        SetStatus(Strings.Screen_MonkeyStopped, StatusKind.Success);
    }
}
