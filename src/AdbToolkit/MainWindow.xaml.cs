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

    /// <summary>恢复上次关闭时的窗口位置与大小（越界或没记录时用 XAML 默认值）。</summary>
    private void RestoreWindowPlacement()
    {
        var s = AppSession.Settings;
        if (double.IsNaN(s.WindowWidth) || double.IsNaN(s.WindowHeight)) return;

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        if (s.WindowLeft >= virtualLeft && s.WindowTop >= virtualTop
            && s.WindowLeft + s.WindowWidth <= virtualRight
            && s.WindowTop + s.WindowHeight <= virtualBottom
            && s.WindowWidth >= MinWidth && s.WindowHeight >= MinHeight)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = s.WindowLeft;
            Top = s.WindowTop;
            Width = s.WindowWidth;
            Height = s.WindowHeight;
        }
        if (s.WindowMaximized) WindowState = WindowState.Maximized;
    }

    /// <summary>记录当前窗口位置与大小（真实退出或隐藏到托盘时都保存）。</summary>
    private void SaveWindowPlacement()
    {
        var s = AppSession.Settings;
        if (WindowState == WindowState.Maximized)
        {
            s.WindowMaximized = true;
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
        if (firstRun.OpenSettingsRequested && DataContext is ViewModels.MainViewModel vm)
        {
            vm.SelectedNav = vm.NavItems.FirstOrDefault(n => n.PageType == typeof(Views.SettingsView));
        }
    }

    /// <summary>
    /// 关闭窗口：若开启"关闭时隐藏到托盘"则拦截关闭、隐藏窗口并常驻托盘；
    /// 否则正常退出并清理托盘图标。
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
        TrayService.Dispose();
    }

    /// <summary>托盘菜单"退出"：真正关闭应用。</summary>
    public void ExitFromTray()
    {
        _realExit = true;
        Close();
    }
}
