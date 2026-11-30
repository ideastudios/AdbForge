using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using AdbToolkit.Models;
using AdbToolkit.Resources;
using AdbToolkit.ViewModels;

namespace AdbToolkit.Views;

public partial class AppsView : UserControl
{
    /// <summary>可排序列的列头文案（列的 Tag 即 AppInfo 的属性名）。</summary>
    private static readonly Dictionary<string, string> SortableHeaders = new()
    {
        [nameof(AppInfo.Label)] = Strings.Apps_ColAppName,
        [nameof(AppInfo.Package)] = Strings.DevMgr_Package,
        [nameof(AppInfo.ApkPath)] = Strings.Apps_ColApkPath,
    };

    public AppsView()
    {
        InitializeComponent();
        // 首次进入自动加载一次；设备切换后的重载由 ViewModel 自己处理
        Loaded += async (_, _) =>
        {
            if (Vm != null) await Vm.LoadOnNavigateAsync();
        };
    }

    private AppsViewModel? Vm => DataContext as AppsViewModel;

    /// <summary>点击列头排序：首次升序，再点切换升 / 降序。</summary>
    private void GridViewColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.Source is not GridViewColumnHeader { Column: { } column } || Vm == null) return;

        // GridViewColumn 没有 Tag，按列头文案（去掉排序箭头）反查属性名
        var headerText = (column.Header as string)?.TrimEnd('▲', '▼', ' ') ?? "";
        var property = SortableHeaders.FirstOrDefault(kv => kv.Value == headerText).Key;
        if (property is null) return;

        var view = Vm.AppsView;
        var ascending = view.SortDescriptions.FirstOrDefault(d => d.PropertyName == property).Direction
                        != ListSortDirection.Ascending;
        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(property,
            ascending ? ListSortDirection.Ascending : ListSortDirection.Descending));

        foreach (var c in ((GridView)AppsList.View).Columns)
        {
            var text = (c.Header as string)?.TrimEnd('▲', '▼', ' ') ?? "";
            if (!SortableHeaders.ContainsValue(text)) continue;
            c.Header = ReferenceEquals(c, column) ? text + (ascending ? " ▲" : " ▼") : text;
        }
    }

    private static ListViewItem? FindListViewItem(DependencyObject? source)
    {
        while (source != null && source is not ListViewItem)
            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        return source as ListViewItem;
    }

    /// <summary>右键时先选中光标下的行，菜单操作即作用于该应用。</summary>
    private void AppsList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindListViewItem(e.OriginalSource as DependencyObject) is ListViewItem item)
            item.IsSelected = true;
    }

    /// <summary>没选中任何应用时不弹右键菜单。</summary>
    private void AppsList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (AppsList.SelectedItem == null) e.Handled = true;
    }

    private async void ShowDetail_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null) await Vm.ShowAppDetailAsync();
    }

    private async void GetLabel_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null) await Vm.GetLabelForSelectedAsync();
    }

    private async void ExtractApk_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null) await Vm.ExtractApkAsync();
    }

    private void CopyLabel_Click(object sender, RoutedEventArgs e)
        => Vm?.CopyAppInfo(copyPath: false, copyLabel: true);

    private void CopyPkg_Click(object sender, RoutedEventArgs e)
        => Vm?.CopyAppInfo(copyPath: false);

    private void CopyPath_Click(object sender, RoutedEventArgs e)
        => Vm?.CopyAppInfo(copyPath: true);

    private async void OpenSystemDetail_Click(object sender, RoutedEventArgs e)
    {
        if (Vm != null) await Vm.OpenSystemDetailAsync();
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (Vm?.SelectedApp != null)
            await Vm.UninstallCommand.ExecuteAsync(Vm.SelectedApp);
    }

    // ---------- 拖拽批量安装 ----------

    private static List<string> CollectApks(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return new List<string>();
        var drops = (string[])e.Data.GetData(DataFormats.FileDrop);
        return drops
            .SelectMany(f => Directory.Exists(f)
                ? Directory.GetFiles(f, "*.apk", SearchOption.TopDirectoryOnly)
                : new[] { f })
            .Where(f => f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        var hasApk = CollectApks(e).Count > 0;
        e.Effects = hasApk ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Page_Drop(object sender, DragEventArgs e)
    {
        var apks = CollectApks(e);
        if (apks.Count > 0 && Vm != null)
            _ = Vm.InstallFilesFromDropAsync(apks);
    }
}
