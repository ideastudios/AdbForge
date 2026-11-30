using System.Windows.Controls;

namespace AdbToolkit.Views;

/// <summary>页面忙碌指示条（进度条 + 取消）。DataContext 沿用页面 ViewModel，须为 BusyViewModel。</summary>
public partial class BusyBar : UserControl
{
    public BusyBar()
    {
        InitializeComponent();
    }
}
