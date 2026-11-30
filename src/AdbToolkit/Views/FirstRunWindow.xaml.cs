using System.IO;
using System.Windows;
using AdbToolkit.Resources;
using AdbToolkit.Services;

namespace AdbToolkit.Views;

/// <summary>首次运行引导：欢迎、adb 环境检测、手机端准备、隐私与使用提示。</summary>
public partial class FirstRunWindow : Window
{
    /// <summary>用户点了「打开设置」：主窗口导航到设置页。</summary>
    public bool OpenSettingsRequested { get; private set; }

    /// <summary>adb 未找到时才显示「打开设置」按钮。</summary>
    public bool HasOpenSettings { get; }

    public FirstRunWindow()
    {
        InitializeComponent();

        var adbPath = AppSession.Adb.AdbPath;
        if (File.Exists(adbPath))
        {
            AdbStatusText.Text = string.Format(Strings.FirstRun_AdbFoundFormat, adbPath);
            AdbStatusText.Foreground = FindBrush("Status.OK");
            HasOpenSettings = false;
        }
        else
        {
            AdbStatusText.Text = string.Format(Strings.FirstRun_AdbNotFoundFormat, adbPath);
            AdbStatusText.Foreground = FindBrush("Status.Error");
            HasOpenSettings = true;
        }
        DataContext = this;
    }

    private static System.Windows.Media.Brush FindBrush(string key) =>
        Application.Current.TryFindResource(key) as System.Windows.Media.Brush
            ?? System.Windows.Media.Brushes.Gray;

    private void Start_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsRequested = true;
        Close();
    }
}
