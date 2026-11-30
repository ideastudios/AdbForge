using System.Windows.Input;
using AdbToolkit.Resources;

namespace AdbToolkit.ViewModels;

/// <summary>状态提示的级别，决定状态栏文字颜色。</summary>
public enum StatusKind
{
    Info,
    Success,
    Error,
}

/// <summary>
/// 带统一忙碌态与状态提示的页面 ViewModel 基类。
/// 同一时间只跑一个操作：忙碌期间页面按钮统一置灰并显示进度条；声明可取消的操作会显示"取消"。
/// </summary>
public abstract class BusyViewModel : ObservableObject
{
    private CancellationTokenSource? _cts;
    private bool _keepKind;

    private bool _busy;

    /// <summary>
    /// 有操作正在进行。页面上的按钮据此置灰（见 Controls.xaml 的 Button 样式）；
    /// 忙碌期间仍需可用的按钮（停止 / 取消）在 XAML 里用本地 IsEnabled="True" 豁免。
    /// </summary>
    public bool IsBusy { get => _busy; private set => SetProperty(ref _busy, value); }

    private bool _canCancel;

    /// <summary>当前操作可取消（显示"取消"按钮）。</summary>
    public bool CanCancel { get => _canCancel; private set => SetProperty(ref _canCancel, value); }

    private string _status = "";

    /// <summary>状态提示文字。直接赋值视为普通提示；失败信息请用 SetStatus(text, StatusKind.Error) 标红。</summary>
    public string Status
    {
        get => _status;
        protected set
        {
            if (SetProperty(ref _status, value) && !_keepKind) StatusKind = StatusKind.Info;
        }
    }

    private StatusKind _statusKind = StatusKind.Info;
    public StatusKind StatusKind { get => _statusKind; private set => SetProperty(ref _statusKind, value); }

    /// <summary>取消当前操作（仅对声明了 cancellable 的操作有效）。</summary>
    public RelayCommand CancelCommand { get; }

    protected BusyViewModel() => CancelCommand = new RelayCommand(() => _cts?.Cancel());

    protected void SetStatus(string text, StatusKind kind = StatusKind.Info)
    {
        _keepKind = true;
        try
        {
            StatusKind = kind;
            Status = text;
        }
        finally
        {
            _keepKind = false;
        }
    }

    /// <summary>失败提示：以错误级别显示。</summary>
    protected void SetError(string text) => SetStatus(text, StatusKind.Error);

    /// <summary>失败提示：格式化后以错误级别显示。</summary>
    protected void SetErrorFormat(string format, params object[] args) =>
        SetStatus(string.Format(format, args), StatusKind.Error);

    /// <summary>失败提示：统一为"失败：{0}"并标红。</summary>
    protected void SetFailed(string detail) => SetErrorFormat(Strings.Common_FailedFormat, detail);

    /// <summary>
    /// 执行一个操作。work 拿到取消令牌，长操作应一路传给 adb 调用（AdbService 已支持，取消时会结束 adb 进程）；
    /// cancellable=true 时显示"取消"按钮。操作被用户取消时提示"已取消"，不算错误。
    /// </summary>
    protected async Task RunBusyAsync(Func<CancellationToken, Task> work, bool cancellable = false)
    {
        if (IsBusy) return;
        IsBusy = true;
        CanCancel = cancellable;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            await work(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(Strings.Common_Cancelled);
        }
        catch (Exception ex)
        {
            SetStatus(string.Format(Strings.Common_ErrorFormat, ex.Message), StatusKind.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            CanCancel = false;
            IsBusy = false;
        }
    }

    /// <summary>不接收取消令牌的操作。</summary>
    protected Task RunBusyAsync(Func<Task> work, bool cancellable = false) =>
        RunBusyAsync(_ => work(), cancellable);
}
