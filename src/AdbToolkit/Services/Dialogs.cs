using System.IO;

namespace AdbToolkit.Services;

/// <summary>通用对话框辅助。</summary>
public static class Dialogs
{
    /// <summary>
    /// 选择文件夹（.NET 8 自带的 OpenFolderDialog，所见即所选）。取消返回 null。
    /// </summary>
    public static string? PickFolder(string title, string? initialDir = null)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            Multiselect = false,
        };
        if (!string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir))
            dlg.InitialDirectory = initialDir;

        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }
}
