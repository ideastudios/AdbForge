using System.Windows;
using System.Windows.Controls;
using AdbToolkit.Models;
using AdbToolkit.ViewModels;

namespace AdbToolkit.Views;

public partial class LogcatView : UserControl
{
    public LogcatView()
    {
        InitializeComponent();
    }

    private LogcatViewModel? Vm => DataContext as LogcatViewModel;

    /// <summary>切走页面：暂停上屏（抓取继续）；切回来：恢复。</summary>
    private void View_Loaded(object sender, RoutedEventArgs e) => Vm?.ResumeDisplay();

    private void View_Unloaded(object sender, RoutedEventArgs e) => Vm?.SuspendDisplay();

    /// <summary>右键复制整行（长行读不全时用）。</summary>
    private void CopyLine_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is null || LogsList.SelectedItem is not LogEntry entry) return;
        try
        {
            Clipboard.SetText(entry.Raw.Length > 0 ? entry.Raw : entry.Message);
        }
        catch { /* 剪贴板被占用等极端情况 */ }
    }
}
