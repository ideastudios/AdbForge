using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AdbToolkit.Services;

/// <summary>
/// 主题切换：替换 Application.Resources 中的 Colors 字典，并同步刷新所有已打开窗口的标题栏深浅色。
/// </summary>
public static class ThemeManager
{
    public const string Light = "light";
    public const string Dark = "dark";

    private static bool IsDark => AppSession.Settings.Theme.Equals(Dark, StringComparison.OrdinalIgnoreCase);

    public static void ApplyFromSettings() => Apply(AppSession.Settings.Theme);

    public static void Apply(string theme)
    {
        var app = Application.Current;
        if (app == null) return;

        var source = new Uri(
            theme.Equals(Dark, StringComparison.OrdinalIgnoreCase)
                ? "Themes/Colors.Dark.xaml"
                : "Themes/Colors.Light.xaml",
            UriKind.Relative);

        var dicts = app.Resources.MergedDictionaries;
        var replaced = false;
        for (var i = 0; i < dicts.Count; i++)
        {
            if (dicts[i].Source?.OriginalString.Contains("Colors.") == true)
            {
                dicts[i] = new ResourceDictionary { Source = source };
                replaced = true;
                break;
            }
        }
        if (!replaced)
            dicts.Insert(0, new ResourceDictionary { Source = source });

        // 同步刷新所有已打开窗口的标题栏
        foreach (Window win in app.Windows)
            ApplyWindowTheme(win);
    }

    /// <summary>按当前主题设置窗口标题栏为深色/浅色（兼容 Win10 1809+ 与 Win11）。</summary>
    public static void ApplyWindowTheme(Window? window)
    {
        try
        {
            if (window == null) return;
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dark = IsDark ? 1 : 0;
            // Win10 20H1+ / Win11 使用属性 20；失败时回退 Win10 1809/1903 使用的属性 19
            if (DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkModeBefore20H1, ref dark, sizeof(int));
        }
        catch
        {
            // DWM 不可用等场景忽略
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const int DwmUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmUseImmersiveDarkMode = 20;
}
