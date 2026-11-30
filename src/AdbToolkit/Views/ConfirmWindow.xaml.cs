using System.Windows;
using AdbToolkit.Resources;

namespace AdbToolkit.Views;

/// <summary>应用内确认框的结果：是否确认，以及勾选项是否勾选。</summary>
public sealed record ConfirmResult(bool Ok, bool Checked);

/// <summary>
/// 应用内确认框（跟随主题与语言）。可选一个勾选项，用于把"保留数据""自动授权"这类
/// 只对单次操作有意义的选项放进操作本身，而不是常驻工具栏。
/// </summary>
public partial class ConfirmWindow : Window
{
    public string TitleText { get; }
    public string Message { get; }
    public string OkText { get; }
    public string? CheckText { get; }
    public bool HasCheck => CheckText != null;

    private ConfirmWindow(string title, string message, string okText, bool danger, string? checkText, bool checkDefault)
    {
        TitleText = title;
        Message = message;
        OkText = okText;
        CheckText = checkText;
        InitializeComponent();
        DataContext = this;
        if (danger) OkButton.Style = (Style)FindResource("BtnDanger");
        OptionCheck.IsChecked = checkDefault;
        Loaded += (_, _) => OkButton.Focus();
    }

    /// <summary>
    /// 显示确认框。返回 null 表示用户直接关闭了窗口（按取消处理）。
    /// danger=true 时确认按钮显示为危险样式。
    /// </summary>
    public static ConfirmResult? Show(string title, string message, string? okText = null,
        bool danger = false, string? checkText = null, bool checkDefault = false)
    {
        var window = new ConfirmWindow(title, message, okText ?? Strings.Common_Ok, danger, checkText, checkDefault)
        {
            Owner = Application.Current.MainWindow,
        };
        var ok = window.ShowDialog() == true;
        return new ConfirmResult(ok, window.OptionCheck.IsChecked == true);
    }
}
