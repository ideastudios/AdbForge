using System.ComponentModel;
using System.Linq;
using System.Windows;
using AdbToolkit.Services;
using AdbToolkit.ViewModels;

namespace AdbToolkit;

public partial class MainWindow : Window
{
    /// <summary>托盘菜单"退出"时置 true，OnClosing 不再拦截。</summary>
    private bool _realExit;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainViewModel();
        Loaded += MainWindow_Loaded;
        RestoreWindowPlacement();
    }

    /// <summary>恢复上次关闭时的窗口位置与大小（允许 Win10/11 贴边 -7px 阴影，只要足够区域在屏幕内即恢复）。</summary>
    private void RestoreWindowPlacement()
    {
        var s = AppSession.Settings;
        if (double.IsNaN(s.WindowWidth) || double.IsNaN(s.WindowHeight)
            || double.IsNaN(s.WindowLeft) || double.IsNaN(s.WindowTop)) return;

        if (s.WindowWidth < MinWidth || s.WindowHeight < MinHeight) return;

        var virtualRect = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        var savedRect = new Rect(s.WindowLeft, s.WindowTop, s.WindowWidth, s.WindowHeight);
        var intersection = Rect.Intersect(virtualRect, savedRect);

        // 只要至少有 200x100 区域处于可见虚拟桌面内即可安全恢复
        if (!intersection.IsEmpty && intersection.Width >= 200 && intersection.Height >= 100)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = s.WindowLeft;
            Top = s.WindowTop;
            Width = s.WindowWidth;
            Height = s.WindowHeight;
        }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>记录当前窗口位置与大小（最小化/最大化时保存 RestoreBounds，避免写入 -32000）。</summary>
    private void SaveWindowPlacement()
    {
        var s = AppSession.Settings;
        if (WindowState == WindowState.Maximized)
        {
            s.WindowMaximized = true;
            var rb = RestoreBounds;
            if (!rb.IsEmpty && rb.Width >= MinWidth && rb.Height >= MinHeight)
            {
                s.WindowLeft = rb.Left;
                s.WindowTop = rb.Top;
                s.WindowWidth = rb.Width;
                s.WindowHeight = rb.Height;
            }
        }
        else if (WindowState == WindowState.Minimized)
        {
            s.WindowMaximized = false;
            var rb = RestoreBounds;
            if (!rb.IsEmpty && rb.Width >= MinWidth && rb.Height >= MinHeight)
            {
                s.WindowLeft = rb.Left;
                s.WindowTop = rb.Top;
                s.WindowWidth = rb.Width;
                s.WindowHeight = rb.Height;
            }
        }
        else
        {
            s.WindowMaximized = false;
            s.WindowLeft = Left;
            s.WindowTop = Top;
            s.WindowWidth = Width;
            s.WindowHeight = Height;
        }
        s.Save();
    }

    /// <summary>首次运行时弹出引导窗口（只弹一次）。</summary>
    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (AppSession.Settings.FirstRunDone) return;
        AppSession.Settings.FirstRunDone = true;
        AppSession.Settings.Save();
        var firstRun = new Views.FirstRunWindow { Owner = this };
        firstRun.ShowDialog();
        if (firstRun.OpenSettingsRequested && DataContext is MainViewModel vm)
        {
            vm.SelectedNav = vm.NavItems.FirstOrDefault(n => n.PageType == typeof(Views.SettingsView));
        }
    }

    /// <summary>
    /// 关闭窗口：若开启"关闭时隐藏到托盘"则拦截关闭、隐藏窗口并常驻托盘；
    /// 否则正常退出并清理托盘图标与后台轮询。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        if (!_realExit && AppSession.Settings.HideToTrayOnClose)
        {
            e.Cancel = true;
            SaveWindowPlacement();
            Hide();
            TrayService.Ensure(this);
            return;
        }

        SaveWindowPlacement();
        if (DataContext is MainViewModel vm)
            vm.Shutdown();
        TrayService.Dispose();
    }

    /// <summary>托盘菜单"退出"：真正关闭应用。</summary>
    public void ExitFromTray()
    {
        _realExit = true;
        Close();
    }
}
