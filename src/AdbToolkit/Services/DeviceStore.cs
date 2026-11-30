using System.Collections.ObjectModel;
using AdbToolkit.Models;

namespace AdbToolkit.Services;

/// <summary>
/// 全局设备上下文（灵魂设计）：顶部设备栏选择后，所有页面共用当前设备。
/// 选中的设备变化时会广播，各页面据此停掉绑在旧设备上的任务并清掉旧数据。
/// </summary>
public static class DeviceStore
{
    public static ObservableCollection<AdbDevice> Devices { get; } = new();

    private static AdbDevice? _selected;

    /// <summary>
    /// 当前设备。两处选择器（顶栏下拉、设备管理页列表）都写这里，并各自订阅 SelectionChanged 同步显示。
    /// </summary>
    public static AdbDevice? Selected
    {
        get => _selected;
        set
        {
            if (ReferenceEquals(_selected, value)) return;
            var oldSerial = _selected?.Serial;
            _selected = value;
            SelectionChanged?.Invoke(oldSerial, value?.Serial);
        }
    }

    public static string? SelectedSerial => _selected?.Serial;

    /// <summary>
    /// 选中项变化（UI 线程触发），参数为旧、新序列号。
    /// 设备列表每次刷新都会生成新对象，此时新旧序列号相同；序列号不同才是真正的设备切换
    /// （用户切换、选中的设备断开后自动改选、全部断开时新序列号为 null）。
    /// </summary>
    public static event Action<string?, string?>? SelectionChanged;
}
