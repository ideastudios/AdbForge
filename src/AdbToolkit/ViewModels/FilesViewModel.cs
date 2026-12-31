using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using AdbToolkit.Models;
using AdbToolkit.Resources;
using AdbToolkit.Services;
using AdbToolkit.Views;

namespace AdbToolkit.ViewModels;

/// <summary>
/// 文件传输页：树形目录浏览（参考 Android Studio Device Explorer）。
/// 根路径默认 /，顶层直接铺开全部目录（含系统分区）；软链可展开；目录懒加载。
/// </summary>
public class FilesViewModel : BusyViewModel
{
    /// <summary>树顶层节点（即当前根路径下的直接子项）。</summary>
    public ObservableCollection<FileTreeNode> RootNodes { get; } = new();

    /// <summary>地址栏里的根路径（可编辑，点"设为根"后才生效）。</summary>
    private string _rootPath;
    public string RootPath
    {
        get => _rootPath;
        set => SetProperty(ref _rootPath, value);
    }

    /// <summary>当前这棵树实际使用的根路径。地址栏改动未点"设为根"时，推送 / 拉取 / 新建的目标仍以它为准。</summary>
    private string _appliedRoot;

    /// <summary>是否成功加载过（之后切换设备会自动重载）。</summary>
    private bool _loaded;

    private FileTreeNode? _selectedNode;
    public FileTreeNode? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (SetProperty(ref _selectedNode, value) && value is { IsPlaceholder: false })
                Status = string.Format(Strings.Files_SelectedFormat, value.FullPath);
        }
    }

    private string _newDirName = "";
    public string NewDirName
    {
        get => _newDirName;
        set => SetProperty(ref _newDirName, value);
    }

    private string _localPath = "";
    public string LocalPath
    {
        get => _localPath;
        set => SetProperty(ref _localPath, value);
    }

    private string _localDir;
    public string LocalDir
    {
        get => _localDir;
        set => SetProperty(ref _localDir, value);
    }

    /// <summary>树为空时的居中提示（未选设备 / 目录为空或不可读）；有内容时为空串。</summary>
    public string TreeEmptyHint => RootNodes.Count > 0 ? ""
        : DeviceStore.SelectedSerial is null ? Strings.Common_SelectDeviceFirst
        : Strings.Files_TreeEmpty;

    public RelayCommand SetRootCommand { get; }
    public RelayCommand RefreshNodeCommand { get; }
    public RelayCommand CreateDirCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand PushCommand { get; }
    public RelayCommand BrowseLocalCommand { get; }
    public RelayCommand PullCommand { get; }
    public RelayCommand BrowseLocalDirCommand { get; }
    public RelayCommand OpenFolderCommand { get; }

    public FilesViewModel()
    {
        // 根路径与本机保存目录记住上次的选择
        var settings = AppSession.Settings;
        _rootPath = string.IsNullOrWhiteSpace(settings.FilesRootPath) ? "/" : settings.FilesRootPath;
        _appliedRoot = _rootPath;
        _localDir = string.IsNullOrWhiteSpace(settings.FilesLocalDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "AdbToolkit")
            : settings.FilesLocalDir;
        Status = Strings.Files_AutoLoadHint;

        SetRootCommand = new RelayCommand(async () =>
            await RunBusyAsync(ct => LoadRootAsync(RootPath.Trim(), ct), cancellable: true));
        RefreshNodeCommand = new RelayCommand(async () => await RunBusyAsync(RefreshSelectedAsync));
        CreateDirCommand = new RelayCommand(async () =>
            await RunBusyAsync(ct => CreateDirAsync(NewDirName.Trim(), ct)));
        DeleteCommand = new RelayCommand(async () => await RunBusyAsync(DeleteSelectedAsync));
        PushCommand = new RelayCommand(async () => await RunBusyAsync(PushFromTextBoxAsync, cancellable: true));
        BrowseLocalCommand = new RelayCommand(BrowseLocal);
        PullCommand = new RelayCommand(async () => await RunBusyAsync(PullSelectedAsync, cancellable: true));
        BrowseLocalDirCommand = new RelayCommand(BrowseLocalDir);
        OpenFolderCommand = new RelayCommand(OpenLocalFolder);

        // 换了一台设备：旧目录树不能留（删除 / 推送会打到新设备上），清掉并重新加载
        DeviceStore.SelectionChanged += (oldSerial, newSerial) =>
        {
            if (oldSerial == newSerial) return;
            RootNodes.Clear();
            SelectedNode = null;
            OnPropertyChanged(nameof(TreeEmptyHint));
            if (!_loaded) return;
            if (newSerial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
            if (IsBusy) { Status = Strings.Common_DeviceChanged; return; }
            _ = RunBusyAsync(ct => LoadRootAsync(_appliedRoot, ct));
        };
    }

    /// <summary>首次进入页面时列出根目录的子项（不自动展开）。</summary>
    public Task LoadOnNavigateAsync() =>
        _loaded || RootNodes.Count > 0 ? Task.CompletedTask : RunBusyAsync(ct => LoadRootAsync(_appliedRoot, ct));

    // ---------- 树构建 ----------

    /// <summary>ls 时给路径补尾斜杠：目录/软链正常列内容，软链指向文件时报错→该节点变叶子。</summary>
    private static string LsPath(string path) => path.EndsWith('/') ? path : path + "/";

    private FileTreeNode CreateNode(FileTreeNode? parent, DeviceFile f, string? parentPathOverride = null)
    {
        var parentPath = parent?.FullPath ?? parentPathOverride ?? _appliedRoot;
        var node = new FileTreeNode
        {
            Name = f.Name,
            FullPath = JoinPath(parentPath, f.Name),
            IsDir = f.IsDir,
            IsSymlink = f.IsSymlink,
            Size = f.Size,
            Date = f.Date,
            Perms = f.Perms,
            Parent = parent,
        };
        node.ExpandRequested += OnExpandRequested;
        if (node.IsExpandable) node.Children.Add(FileTreeNode.Placeholder());
        return node;
    }

    private static string JoinPath(string parent, string name) =>
        parent.EndsWith('/') ? parent + name : parent + "/" + name;

    private static FileTreeNode? FindNode(IEnumerable<FileTreeNode> nodes, string fullPath)
    {
        foreach (var n in nodes)
        {
            if (n.FullPath == fullPath) return n;
            var found = FindNode(n.Children, fullPath);
            if (found != null) return found;
        }
        return null;
    }

    private static IEnumerable<FileTreeNode> Descendants(IEnumerable<FileTreeNode> nodes)
    {
        foreach (var n in nodes)
        {
            yield return n;
            foreach (var c in Descendants(n.Children)) yield return c;
        }
    }

    /// <summary>读取根目录并替换顶层节点。读取失败会抛异常，此时现有的树保持不动。</summary>
    private async Task LoadRootListAsync(string root, CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial
                     ?? throw new InvalidOperationException(Strings.Common_SelectDeviceFirst);
        var files = await AppSession.Adb.ListDirectoryAsync(serial, LsPath(root), ct);

        RootNodes.Clear();
        foreach (var f in files) RootNodes.Add(CreateNode(null, f, root));
        OnPropertyChanged(nameof(TreeEmptyHint));
    }

    /// <summary>用户切换根目录：读取成功后才替换现有的树并重置选中。</summary>
    private async Task LoadRootAsync(string root, CancellationToken ct)
    {
        if (DeviceStore.SelectedSerial is null)
        {
            Status = Strings.Common_SelectDeviceFirst;
            OnPropertyChanged(nameof(TreeEmptyHint));
            return;
        }
        if (root.Length == 0 || !root.StartsWith('/'))
        {
            SetError(Strings.Files_PathMustStartSlash);
            return;
        }

        Status = string.Format(Strings.Files_LoadingFormat, root);
        try
        {
            await LoadRootListAsync(root, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            SetStatus(string.Format(Strings.Files_ReadFailedFormat, root, ex.Message), StatusKind.Error);
            return;
        }

        _appliedRoot = root;
        RootPath = root;
        _loaded = true;
        SelectedNode = null;
        AppSession.Settings.FilesRootPath = root;
        AppSession.Settings.Save();
        Status = string.Format(Strings.Files_LoadedCountFormat, root, RootNodes.Count);
    }

    /// <summary>重新加载根目录，并尽量恢复之前的展开与选中状态（推送 / 删除后刷新用）。</summary>
    private async Task ReloadRootKeepingStateAsync(CancellationToken ct)
    {
        var expanded = Descendants(RootNodes).Where(n => n.IsExpanded).Select(n => n.FullPath).ToHashSet();
        var selectedPath = SelectedNode?.FullPath;

        await LoadRootListAsync(_appliedRoot, ct);
        await RestoreExpandedAsync(RootNodes, expanded, ct);

        if (selectedPath != null) SelectedNode = FindNode(RootNodes, selectedPath);
        Status = string.Format(Strings.Files_RefreshedFormat, _appliedRoot, RootNodes.Count);
    }

    /// <summary>
    /// 按给定的路径集合逐层重新展开目录。展开事件被 IsLoading 挡住，这里自己递归加载。
    /// </summary>
    private async Task RestoreExpandedAsync(IEnumerable<FileTreeNode> nodes, ISet<string> expanded, CancellationToken ct)
    {
        foreach (var node in nodes.ToList())
        {
            if (!node.IsExpandable || !expanded.Contains(node.FullPath)) continue;

            node.IsLoading = true;
            node.IsExpanded = true;
            node.IsLoading = false;
            try
            {
                await LoadChildrenAsync(node, ct, quiet: true);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // 单个子目录读不了不影响其它目录的恢复
                node.Children.Clear();
                node.ChildrenLoaded = true;
                node.LoadFailed = true;
                continue;
            }
            await RestoreExpandedAsync(node.Children, expanded, ct);
        }
    }

    /// <summary>节点被展开时加载子项。每个节点有自己的加载状态，互不阻塞。</summary>
    private async void OnExpandRequested(FileTreeNode node)
    {
        if (node.ChildrenLoaded || node.IsLoading) return;
        node.IsLoading = true;
        try
        {
            await LoadChildrenAsync(node, CancellationToken.None, quiet: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            // 软链指向文件、无权限等：节点变成带锁的叶子，并把真实原因告诉用户
            node.Children.Clear();
            node.ChildrenLoaded = true;
            node.LoadFailed = true;
            SetStatus(string.Format(Strings.Files_ReadFailedFormat, node.FullPath, ex.Message), StatusKind.Error);
        }
        finally
        {
            node.IsLoading = false;
        }
    }

    private async Task LoadChildrenAsync(FileTreeNode node, CancellationToken ct, bool quiet)
    {
        var serial = DeviceStore.SelectedSerial
                     ?? throw new InvalidOperationException(Strings.Common_SelectDeviceFirst);
        if (!quiet) Status = string.Format(Strings.Files_ReadingFormat, node.FullPath);
        var files = await AppSession.Adb.ListDirectoryAsync(serial, LsPath(node.FullPath), ct);
        node.Children.Clear();
        foreach (var f in files) node.Children.Add(CreateNode(node, f));
        node.ChildrenLoaded = true;
        node.LoadFailed = false;
        if (!quiet) Status = string.Format(Strings.Files_LoadedCountFormat, node.FullPath, node.Children.Count);
    }

    /// <summary>原地重新加载一个目录节点的内容（保持它自己的展开状态）；null 表示重载根。</summary>
    private async Task ReloadDirAsync(FileTreeNode? node, CancellationToken ct)
    {
        if (node is null)
        {
            await ReloadRootKeepingStateAsync(ct);
            return;
        }
        if (!node.IsExpandable) return;

        var expanded = Descendants(node.Children).Where(n => n.IsExpanded).Select(n => n.FullPath).ToHashSet();
        await LoadChildrenAsync(node, ct, quiet: true);
        await RestoreExpandedAsync(node.Children, expanded, ct);
    }

    /// <summary>
    /// 刷新：选中的是目录就刷新它自己，是文件就刷新它所在的目录，都没选中才重载整棵树。
    /// </summary>
    private async Task RefreshSelectedAsync(CancellationToken ct)
    {
        if (DeviceStore.SelectedSerial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        var node = SelectedNode is { IsPlaceholder: false } s ? s : null;
        var target = node is null ? null : node.IsExpandable ? node : node.Parent;

        try
        {
            await ReloadDirAsync(target, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var path = target?.FullPath ?? _appliedRoot;
            SetStatus(string.Format(Strings.Files_ReadFailedFormat, path, ex.Message), StatusKind.Error);
        }
    }

    // ---------- 目录操作 ----------

    /// <summary>新建目录的父节点：选中的目录/软链，或选中文件的父目录，或 null（表示根）。</summary>
    private FileTreeNode? ParentNodeForCreate()
    {
        if (SelectedNode is not { IsPlaceholder: false } s) return null;
        return s.IsExpandable ? s : s.Parent;
    }

    private async Task CreateDirAsync(string name, CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (name.Length == 0) { Status = Strings.Files_EnterDirName; return; }
        if (name.Contains('/') || name.Contains('\\') || name is "." or "..")
        {
            SetErrorFormat(Strings.Files_CreateFailedFormat, name);
            return;
        }

        var parent = ParentNodeForCreate();
        var target = JoinPath(parent?.FullPath ?? _appliedRoot, name);
        var r = await AppSession.Adb.RunShellAsync($"mkdir {AdbService.ShellArg(target)}", serial, ct);
        if (AdbService.ShellFailed(r))
        {
            SetErrorFormat(Strings.Files_CreateFailedFormat, r.Combined.Trim());
            return;
        }

        SetStatus(string.Format(Strings.Files_CreatedFormat, target), StatusKind.Success);
        NewDirName = "";
        await SafeReloadAsync(parent, ct);
    }

    /// <summary>右键「新建文件夹...」：输入名称后在选中目录下创建（与工具栏走同一条路径，受忙碌保护）。</summary>
    public Task CreateDirViaDialogAsync() => RunBusyAsync(async ct =>
    {
        if (DeviceStore.SelectedSerial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        var parent = ParentNodeForCreate();
        var parentPath = parent?.FullPath ?? _appliedRoot;
        var name = InputDialogWindow.Show(Strings.Files_NewDirCaption,
            string.Format(Strings.Files_NewDirPromptFormat, parentPath), Strings.Files_NewDirDefaultName);
        if (string.IsNullOrWhiteSpace(name)) return;

        await CreateDirAsync(name.Trim(), ct);
    });

    private async Task DeleteSelectedAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        var node = SelectedNode;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (node is null || node.IsPlaceholder) { Status = Strings.Files_SelectDeleteTarget; return; }

        // 确认框里带上设备，避免多台设备时删错对象
        var kind = node.IsExpandable ? Strings.Files_NodeKindDir : Strings.Files_NodeKindFile;
        var confirm = ConfirmWindow.Show(Strings.Files_DeleteConfirmCaption,
            string.Format(Strings.Files_DeleteConfirmDeviceFormat, kind, node.FullPath, serial),
            Strings.Common_Delete, danger: true);
        if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }

        var r = await AppSession.Adb.RunShellAsync($"rm -r {AdbService.ShellArg(node.FullPath)}", serial, ct);
        if (AdbService.ShellFailed(r)) { SetErrorFormat(Strings.Files_DeleteFailedFormat, r.Combined.Trim()); return; }

        SetStatus(string.Format(Strings.Files_DeletedFormat, node.FullPath), StatusKind.Success);
        SelectedNode = null;
        await SafeReloadAsync(node.Parent, ct);
    }

    /// <summary>操作成功后刷新相关目录；刷新本身失败不影响操作结果，只提示。</summary>
    private async Task SafeReloadAsync(FileTreeNode? node, CancellationToken ct)
    {
        try
        {
            await ReloadDirAsync(node, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            SetStatus(string.Format(Strings.Files_ReadFailedFormat, node?.FullPath ?? _appliedRoot, ex.Message), StatusKind.Error);
        }
    }

    // ---------- 传输 ----------

    /// <summary>推送目标目录：选中的目录/软链 > 选中文件的父目录 > 当前根。以实际生效的根为准，不看地址栏里改了没点"设为根"的文字。</summary>
    private string TargetDirForPush() =>
        SelectedNode is { IsPlaceholder: false } s
            ? (s.IsExpandable ? s.FullPath : s.Parent?.FullPath ?? _appliedRoot)
            : _appliedRoot;

    private async Task PushFromTextBoxAsync(CancellationToken ct)
    {
        var local = LocalPath.Trim().Trim('"');
        if (local.Length == 0 || (!File.Exists(local) && !Directory.Exists(local)))
        {
            Status = Strings.Files_EnterValidLocalPath;
            return;
        }
        await PushCoreAsync(local, ct);
    }

    /// <summary>右键「推送...」：选文件/文件夹后推送到目标目录（受忙碌保护，可取消）。</summary>
    public Task PushViaDialogAsync(bool isFolder) => RunBusyAsync(async ct =>
    {
        if (DeviceStore.SelectedSerial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        string? local;
        if (isFolder)
        {
            local = Dialogs.PickFolder(Strings.Files_PickPushFolder);
            if (local is null) { Status = Strings.Common_Cancelled; return; }
        }
        else
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = Strings.Files_PickPushFileTitle };
            if (dlg.ShowDialog() != true) { Status = Strings.Common_Cancelled; return; }
            local = dlg.FileName;
        }
        LocalPath = local;
        await PushCoreAsync(local, ct);
    }, cancellable: true);

    private async Task PushCoreAsync(string local, CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }

        var target = TargetDirForPush();
        var isFolder = Directory.Exists(local);
        var name = Path.GetFileName(local.TrimEnd('\\', '/'));
        Status = string.Format(Strings.Files_PushingFormat, name, target);
        var r = isFolder
            ? await AppSession.Adb.PushFolderToDirAsync(serial, local, target, ct)
            : await AppSession.Adb.PushFileToDirAsync(serial, local, target, ct);
        if (!r.Success) { SetErrorFormat(Strings.Files_PushFailedFormat, r.Combined.Trim()); return; }

        SetStatus(string.Format(Strings.Files_PushDoneFormat, target), StatusKind.Success);
        await SafeReloadAsync(FindNode(RootNodes, target), ct);
    }

    /// <summary>本机保存目录：地址栏里的文字 > 设置里记住的 > 桌面\AdbToolkit。</summary>
    private string? ResolveLocalDir()
    {
        var dir = LocalDir.Trim().Trim('"');
        if (dir.Length == 0) dir = _localDir;
        if (File.Exists(dir))
        {
            SetError(Strings.Files_InvalidLocalDir);
            return null;
        }
        LocalDir = dir;
        AppSession.Settings.FilesLocalDir = dir;
        AppSession.Settings.Save();
        return dir;
    }

    /// <summary>右栏「拉取」：拉取树中选中的项到本机保存目录。未选中时不做任何事（以前会拉整个根路径）。</summary>
    private async Task PullSelectedAsync(CancellationToken ct)
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (SelectedNode is not { IsPlaceholder: false } node) { SetError(Strings.Files_SelectPullTarget); return; }

        var localDir = ResolveLocalDir();
        if (localDir is null) return;

        // 整个目录可能很大，先确认
        if (node.IsExpandable)
        {
            var confirm = ConfirmWindow.Show(Strings.Files_PullTitle,
                string.Format(Strings.Files_PullDirConfirmFormat, node.FullPath, localDir));
            if (confirm is not { Ok: true }) { Status = Strings.Common_Cancelled; return; }
        }
        await PullCoreAsync(serial, node.FullPath, Path.Combine(localDir, node.Name),
            isDirectory: node.IsExpandable, ct);
    }

    /// <summary>右键「拉取到本机...」：文件 → 另存为对话框；目录 → 选择保存位置。</summary>
    public Task PullViaDialogAsync() => RunBusyAsync(async ct =>
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        if (SelectedNode is not { IsPlaceholder: false } node) { SetError(Strings.Files_SelectPullTarget); return; }

        string local;
        if (node.IsExpandable)
        {
            var folder = Dialogs.PickFolder(Strings.Files_PickSaveFolder);
            if (folder is null) { Status = Strings.Common_Cancelled; return; }
            local = Path.Combine(folder, node.Name);
        }
        else
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Title = Strings.Files_SaveAsTitle, FileName = node.Name };
            if (dlg.ShowDialog() != true) { Status = Strings.Common_Cancelled; return; }
            local = dlg.FileName;
        }
        await PullCoreAsync(serial, node.FullPath, local, isDirectory: node.IsExpandable, ct);
    }, cancellable: true);

    /// <summary>local 是最终本地目标路径：目录路径（不存在则创建，已存在则合并）或文件的完整路径。</summary>
    private async Task PullCoreAsync(string serial, string devicePath, string local, bool isDirectory, CancellationToken ct)
    {
        Status = string.Format(Strings.Files_PullingFormat, devicePath);
        var r = isDirectory
            ? await AppSession.Adb.PullDirectoryToAsync(serial, devicePath, local, ct)
            : await AppSession.Adb.PullFileToAsync(serial, devicePath, local, ct);
        if (r.Success) SetStatus(string.Format(Strings.Files_PulledToFormat, local), StatusKind.Success);
        else SetErrorFormat(Strings.Files_PullFailedFormat, r.Combined.Trim());
    }

    private void BrowseLocal()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = Strings.Files_PickPushFileTitle };
        if (dialog.ShowDialog() == true) LocalPath = dialog.FileName;
    }

    private void BrowseLocalDir()
    {
        var folder = Dialogs.PickFolder(Strings.Files_PickLocalDir, LocalDir);
        if (folder != null) LocalDir = folder;
    }

    private void OpenLocalFolder()
    {
        try
        {
            var dir = LocalDir.Trim();
            if (dir.Length == 0 || File.Exists(dir)) dir = _localDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_OpenFailedFormat, ex.Message);
        }
    }

    /// <summary>复制选中节点的完整设备路径（右键菜单）。</summary>
    public void CopySelectedPath()
    {
        if (SelectedNode is not { IsPlaceholder: false } s)
        {
            Status = Strings.Files_SelectNodeFirst;
            return;
        }
        try
        {
            Clipboard.SetText(s.FullPath);
            SetStatus(string.Format(Strings.Common_CopiedFormat, s.FullPath), StatusKind.Success);
        }
        catch { /* 剪贴板被占用等极端情况 */ }
    }
}
