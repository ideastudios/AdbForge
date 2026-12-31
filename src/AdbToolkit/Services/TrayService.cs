using System.Drawing;
using System.Reflection;
using System.Windows;
using AdbToolkit.Resources;

namespace AdbToolkit.Services;

/// <summary>
/// 系统托盘图标：启用"关闭窗口时隐藏到托盘"后，主窗口关闭时隐藏到托盘并常驻图标。
/// 使用 WinForms NotifyIcon（WindowsDesktop 共享框架自带，不引入 NuGet 依赖）。
/// </summary>
public static class TrayService
{
    private static System.Windows.Forms.NotifyIcon? _icon;
    private static Icon? _ownedAppIcon;
    private static System.Windows.Forms.ContextMenuStrip? _menu;

    /// <summary>确保托盘图标已创建并显示（已存在时不重复创建、不重复弹气泡）。</summary>
    public static void Ensure(Window window)
    {
        if (_icon != null) return;

        var (appIcon, owned) = LoadAppIcon();
        _ownedAppIcon = owned ? appIcon : null;

        var icon = new System.Windows.Forms.NotifyIcon
        {
            Text = Strings.App_Title,
            Visible = true,
            Icon = appIcon,
        };
        icon.DoubleClick += (_, _) => ShowMainWindow(window);

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Strings.Tray_ShowMainWindow, null, (_, _) => ShowMainWindow(window));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(Strings.Tray_Exit, null, (_, _) =>
        {
            if (window is MainWindow main) main.ExitFromTray();
        });
        icon.ContextMenuStrip = menu;
        _menu = menu;

        // 本版本首次隐藏到托盘时弹一次气泡（版本号持久化到设置，重启后同版本不再弹）
        var version = Assembly.GetEntryAssembly()?.GetName().Version;
        if (version != null)
        {
            var versionText = version.ToString(3);
            if (AppSession.Settings.TrayTipShownVersion != versionText)
            {
                AppSession.Settings.TrayTipShownVersion = versionText;
                AppSession.Settings.Save();
                icon.BalloonTipTitle = Strings.Tray_HiddenBalloonTitle;
                icon.BalloonTipText = Strings.Tray_HiddenBalloonText;
                icon.ShowBalloonTip(1500);
            }
        }

        _icon = icon;
    }

    /// <summary>移除并释放托盘图标及 GDI 资源（真实退出时调用）。</summary>
    public static void Dispose()
    {
        if (_icon != null)
        {
            _icon.Visible = false;
            _icon.Dispose();
            _icon = null;
        }
        _menu?.Dispose();
        _menu = null;
        _ownedAppIcon?.Dispose();
        _ownedAppIcon = null;
    }

    /// <summary>显示并置顶激活主窗口（供托盘双击与单实例唤醒复用）。</summary>
    public static void ShowMainWindow(Window window)
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        // 短暂置顶再恢复，确保从后台/托盘唤醒时能够真正切到前台
        var prevTopmost = window.Topmost;
        window.Topmost = true;
        window.Topmost = prevTopmost;
    }

    private static (Icon Icon, bool Owned) LoadAppIcon()
    {
        // 优先用打包进程序集的 app.ico，失败再从 exe 提取
        try
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/assets/app.ico"))?.Stream;
            if (stream != null) return (new Icon(stream), true);
        }
        catch { /* 资源不可用时回退 */ }
        try
        {
            var exe = Environment.ProcessPath;
            if (exe != null)
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted != null) return (extracted, true);
            }
        }
        catch { /* 最终回退系统图标 */ }
        return (SystemIcons.Application, false);
    }
}
