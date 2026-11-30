using System.Windows.Controls;
using AdbToolkit.ViewModels;

namespace AdbToolkit.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // 缓存统计只在进入页面时刷新，避免显示过期数字
        Loaded += (_, _) => (DataContext as SettingsViewModel)?.RefreshCacheInfo();
    }
}
