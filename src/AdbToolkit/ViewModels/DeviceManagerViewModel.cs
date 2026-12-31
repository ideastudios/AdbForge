using System.Collections.ObjectModel;
using AdbToolkit.Models;
using AdbToolkit.Resources;
using AdbToolkit.Services;
using AdbToolkit.Views;

namespace AdbToolkit.ViewModels;

/// <summary>设备管理页：设备列表、无线连接/配对、重启模式。</summary>
public class DeviceManagerViewModel : ObservableObject
{
    public ObservableCollection<AdbDevice> Devices => DeviceStore.Devices;

    private AdbDevice? _selectedDevice;
    public AdbDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
                DeviceStore.Selected = value;
        }
    }

    /// <summary>无线连接目标，形如 192.168.11.148:5555（无线调试页显示的端口）。</summary>
    private string _connectTarget = "";
    public string ConnectTarget
    {
        get => _connectTarget;
        set => SetProperty(ref _connectTarget, value);
    }

    /// <summary>配对目标（「使用配对码配对设备」弹窗显示的 IP:配对端口），与连接端口不同。</summary>
    private string _pairTarget = "";
    public string PairTarget
    {
        get => _pairTarget;
        set => SetProperty(ref _pairTarget, value);
    }

    /// <summary>Android 11+ 无线配对码（可选）。</summary>
    private string _pairCode = "";
    public string PairCode
    {
        get => _pairCode;
        set => SetProperty(ref _pairCode, value);
    }

    private string _resultText = "";
    public string ResultText
    {
        get => _resultText;
        set => SetProperty(ref _resultText, value);
    }

    private bool _busy;
    public bool IsBusy
    {
        get => _busy;
        private set => SetProperty(ref _busy, value);
    }

    public RelayCommand ConnectCommand { get; }
    public RelayCommand DisconnectCommand { get; }
    public RelayCommand RebootCommand { get; }
    public RelayCommand RecoveryCommand { get; }
    public RelayCommand BootloaderCommand { get; }

    public DeviceManagerViewModel()
    {
        ConnectCommand = new RelayCommand(async () => await RunBusyAsync(ConnectAsync));
        PairCommand = new RelayCommand(async () => await RunBusyAsync(PairAsync));
        DisconnectCommand = new RelayCommand(async () => await RunBusyAsync(DisconnectAsync));
        RebootCommand = new RelayCommand(async () => await RunBusyAsync(() => RebootAsync("")));
        RecoveryCommand = new RelayCommand(async () => await RunBusyAsync(() => RebootAsync("recovery")));
        BootloaderCommand = new RelayCommand(async () => await RunBusyAsync(() => RebootAsync("bootloader")));

        _selectedDevice = DeviceStore.Selected;
        DeviceStore.SelectionChanged += (_, _) =>
        {
            var current = DeviceStore.Selected;
            if (!ReferenceEquals(_selectedDevice, current))
            {
                _selectedDevice = current;
                OnPropertyChanged(nameof(SelectedDevice));
            }
        };
    }

    public RelayCommand PairCommand { get; }

    private async Task RunBusyAsync(Func<Task> work)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            ResultText = string.Format(Strings.Common_ErrorFormat, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ConnectAsync()
    {
        var target = ConnectTarget.Trim();
        if (target.Length == 0)
        {
            ResultText = Strings.DevMgr_EnterAddr;
            return;
        }

        var r = await AppSession.Adb.RunArgsAsync(["connect", target]);
        ResultText = string.Format(Strings.DevMgr_ConnectResultFormat, r.Combined.Trim());
    }

    /// <summary>配对：单独打到配对地址（IP:配对端口），成功后再点「连接」。</summary>
    private async Task PairAsync()
    {
        var target = PairTarget.Trim();
        var code = PairCode.Trim();
        if (target.Length == 0 || code.Length == 0)
        {
            ResultText = Strings.DevMgr_PairNeedBoth;
            return;
        }

        ResultText = "";
        var pair = await AppSession.Adb.RunArgsAsync(["pair", target, code]);
        ResultText = string.Format(Strings.DevMgr_PairResultFormat, pair.Combined.Trim());
        // 配对成功时提示下一步
        if (pair.Combined.Contains("ok", StringComparison.OrdinalIgnoreCase))
            ResultText += Environment.NewLine + Strings.DevMgr_PairOkNextConnect;
    }

    private async Task DisconnectAsync()
    {
        var target = ConnectTarget.Trim();
        var r = target.Length == 0
            ? await AppSession.Adb.RunArgsAsync(["disconnect"])
            : await AppSession.Adb.RunArgsAsync(["disconnect", target]);
        ResultText = string.Format(Strings.DevMgr_DisconnectResultFormat, r.Combined.Trim());
    }

    private async Task RebootAsync(string mode)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null)
        {
            ResultText = Strings.Common_SelectDeviceFirst;
            return;
        }

        var label = mode.Length == 0 ? Strings.DevMgr_RebootModeSystem : mode;
        var confirm = ConfirmWindow.Show(
            label,
            $"{serial} -> {label}",
            label,
            danger: mode.Length > 0);
        if (confirm is not { Ok: true })
        {
            ResultText = Strings.Common_Cancelled;
            return;
        }

        var args = mode.Length == 0 ? new[] { "reboot" } : new[] { "reboot", mode };
        var r = await AppSession.Adb.RunArgsAsync(args, serial);
        ResultText = r.Success
            ? string.Format(Strings.DevMgr_RebootSentFormat, label)
            : r.Combined.Trim();
    }
}
