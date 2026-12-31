using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using AdbToolkit.Models;
using AdbToolkit.Resources;
using AdbToolkit.Services;
using AdbToolkit.Views;

namespace AdbToolkit.ViewModels;

/// <summary>
/// Logcat 查看器：抓取、着色、过滤、保存。
/// 抓取进程由页面持有，但不再随页面切走而停止（页面缓存复用，进程一直活着）；
/// 换设备 / 应用退出时由 DeviceStore 事件与静态 ShutdownAll 收尾。
/// </summary>
public class LogcatViewModel : BusyViewModel
{
    /// <summary>每个刷新周期最多上屏的行数（高频日志时保护 UI 线程）。</summary>
    private const int MaxFlushPerTick = 300;

    /// <summary>单个刷新周期最多从队列搬走的行数（其余留到下个周期，防止单次卡顿）。</summary>
    private const int MaxDrainPerTick = 3000;

    /// <summary>屏显最大行数，超过后移除最老的。</summary>
    private const int MaxDisplayEntries = 5000;

    /// <summary>待处理队列硬上限：防止切走页面（停止定时器）后高流量日志导致内存无限增长 OOM。</summary>
    private const int MaxPendingEntries = 20000;

    /// <summary>异常退出时随状态展示的 stderr 末尾行数。</summary>
    private const int ErrorTailLines = 3;

    /// <summary>所有存活页面的抓取进程，应用退出时统一结束（LogcatViewModel 与页面同生命周期）。</summary>
    private static readonly List<LogcatViewModel> Alive = new();

    private readonly List<LogEntry> _all = new();
    private readonly Queue<LogEntry> _pending = new();
    private readonly object _sync = new();
    private readonly DispatcherTimer _flushTimer;

    private Process? _process;

    /// <summary>抓取绑定设备。换设备时据此判断是否需要停止。</summary>
    private string? _captureSerial;

    /// <summary>用户主动停止时不走"进程已退出"的报错分支。</summary>
    private bool _userStop;

    /// <summary>最近的 stderr 行（logcat 起不来时的真实原因）。</summary>
    private readonly Queue<string> _stderrTail = new();

    /// <summary>暂停显示：进程与内存缓冲照常，只是不再往列表里加行；取消暂停后从缓冲回填。</summary>
    private bool _paused;

    public bool IsPaused
    {
        get => _paused;
        set
        {
            if (!SetProperty(ref _paused, value)) return;
            // 兑现提示文案：取消暂停时把暂停期间落在缓冲里的行回填到列表
            if (!value && IsCapturing) BackfillFromBuffer();
        }
    }

    /// <summary>用内存缓冲的最新一批行重建屏显列表（保留筛选）。</summary>
    private void BackfillFromBuffer()
    {
        LogEntry[] snapshot;
        lock (_sync) snapshot = _all.ToArray();
        var tail = snapshot.Length > MaxDisplayEntries ? snapshot[^MaxDisplayEntries..] : snapshot;

        Entries.Clear();
        foreach (var e in tail) Entries.Add(e);
        FilteredView.Refresh();
    }

    /// <summary>保存时只写当前筛选结果，而不是完整缓冲。</summary>
    private bool _saveFilteredOnly;
    public bool SaveFilteredOnly
    {
        get => _saveFilteredOnly;
        set => SetProperty(ref _saveFilteredOnly, value);
    }

    public LogcatViewModel()
    {
        FilteredView = CollectionViewSource.GetDefaultView(Entries);
        FilteredView.Filter = FilterEntry;

        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _flushTimer.Tick += (_, _) => FlushPending();

        Buffers = new List<string> { "all", "main", "system", "crash", "events", "kernel", "radio" };
        Levels = new List<string> { "V", "D", "I", "W", "E" };
        Status = Strings.Logcat_NotStarted;

        StartCommand = new RelayCommand(StartCapture, () => !IsCapturing);
        StopCommand = new RelayCommand(StopCapture, () => IsCapturing);
        ClearCommand = new RelayCommand(ClearScreen);
        ClearDeviceCommand = new RelayCommand(async () => await ClearDeviceBufferAsync());
        SaveCommand = new RelayCommand(SaveToFile, () => _all.Count > 0);

        lock (Alive) Alive.Add(this);

        // 换设备时抓取必须停：继续抓旧设备会误导排查；恢复抓取交给用户（参数可能也要换）
        DeviceStore.SelectionChanged += (oldSerial, newSerial) =>
        {
            if (oldSerial == newSerial || _captureSerial == null) return;
            if (_captureSerial == newSerial) return;
            if (IsCapturing) StopCaptureCore(userStop: true);
            Status = Strings.Logcat_DeviceSwitched;
        };
    }

    /// <summary>应用退出时结束所有抓取进程，避免残留 adb logcat 客户端。</summary>
    public static void ShutdownAll()
    {
        lock (Alive)
        {
            foreach (var vm in Alive) vm.StopCaptureCore(userStop: true);
            Alive.Clear();
        }
    }

    /// <summary>切回页面时恢复自动滚动定时器（Unloaded 时停掉了）。</summary>
    public void ResumeDisplay() => _flushTimer.Start();

    public void SuspendDisplay() => _flushTimer.Stop();

    public ObservableCollection<LogEntry> Entries { get; } = new();

    public ICollectionView FilteredView { get; }

    public List<string> Buffers { get; }

    public List<string> Levels { get; }

    private string _selectedBuffer = "main";
    public string SelectedBuffer
    {
        get => _selectedBuffer;
        set
        {
            if (SetProperty(ref _selectedBuffer, value) && IsCapturing)
                Status = Strings.Logcat_ParamChangedHint;
        }
    }

    private string _selectedLevel = "V";
    public string SelectedLevel
    {
        get => _selectedLevel;
        set
        {
            if (SetProperty(ref _selectedLevel, value) && IsCapturing)
                Status = Strings.Logcat_ParamChangedHint;
        }
    }

    private string _tagFilter = "";
    public string TagFilter
    {
        get => _tagFilter;
        set
        {
            if (SetProperty(ref _tagFilter, value)) FilteredView.Refresh();
        }
    }

    private string _keyword = "";
    public string Keyword
    {
        get => _keyword;
        set
        {
            if (SetProperty(ref _keyword, value)) FilteredView.Refresh();
        }
    }

    private bool _autoScroll = true;
    public bool AutoScroll
    {
        get => _autoScroll;
        set => SetProperty(ref _autoScroll, value);
    }

    private bool _isCapturing;
    public bool IsCapturing
    {
        get => _isCapturing;
        private set => SetProperty(ref _isCapturing, value);
    }

    public RelayCommand StartCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand ClearDeviceCommand { get; }
    public RelayCommand SaveCommand { get; }

    // ---------- 抓取 ----------

    private void StartCapture()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null)
        {
            Status = Strings.Common_SelectDeviceFirst;
            return;
        }

        // 重新开始会清空当前日志，先确认
        if (_all.Count > 0)
        {
            var confirm = ConfirmWindow.Show(Strings.Logcat_StartCapture,
                string.Format(Strings.Logcat_RestartConfirmFormat, _all.Count),
                Strings.Logcat_StartCapture);
            if (confirm is not { Ok: true }) return;
        }

        StopCaptureCore(userStop: true);
        ClearScreenBuffers();
        _stderrTail.Clear();

        var buffers = SelectedBuffer == "all"
            ? new[] { "all" }
            : new[] { SelectedBuffer };

        try
        {
            // 退出回调必须比对进程引用：重启抓取后旧进程的回调直接丢弃，
            // 否则 Kill 旧进程的退出事件会在新抓取启动后送达，误把新抓取当成"进程退出"
            Process? proc = null;
            proc = AppSession.Adb.StartLogcat(
                serial, buffers, SelectedLevel[0],
                OnLineReceived,
                code => Application.Current.Dispatcher.BeginInvoke(() =>
                {
                    if (proc is null || !ReferenceEquals(_process, proc)) return;
                    OnProcessExited();
                }),
                onErrorLine: line =>
                {
                    // 同理：旧进程晚到的 stderr 不写进新一轮的记录
                    if (proc is null || !ReferenceEquals(_process, proc)) return;
                    lock (_sync)
                    {
                        _stderrTail.Enqueue(line);
                        while (_stderrTail.Count > ErrorTailLines) _stderrTail.Dequeue();
                    }
                });
            _process = proc;
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, StatusKind.Error);
            return;
        }

        _captureSerial = serial;
        _userStop = false;
        IsCapturing = true;
        _flushTimer.Start();
        Status = string.Format(Strings.Logcat_CapturingFormat, serial, SelectedBuffer, SelectedLevel);
    }

    private void StopCapture()
    {
        StopCaptureCore(userStop: true);
        FlushPending(); // 把停止前最后一批行落进列表与保存缓冲
        SetStatus(string.Format(Strings.Logcat_StoppedFormat, _all.Count), StatusKind.Success);
    }

    /// <summary>停止抓取进程。userStop=false 时（进程自己退出）保留 stderr 供展示。</summary>
    private void StopCaptureCore(bool userStop)
    {
        _userStop = userStop;
        _captureSerial = null;
        var p = _process;
        _process = null;
        IsCapturing = false;
        _flushTimer.Stop();
        if (p is null) return;

        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch { /* 可能已退出 */ }
        finally
        {
            p.Dispose();
        }
    }

    /// <summary>进程退出回调：主动停止不打扰；异常退出带出退出码与 stderr 末尾。</summary>
    private void OnProcessExited()
    {
        if (!IsCapturing) return;
        IsCapturing = false;
        _captureSerial = null;
        _flushTimer.Stop();
        FlushPending();

        if (_userStop) return;

        string[] tail;
        lock (_sync) tail = _stderrTail.ToArray();
        var detail = tail.Length > 0 ? string.Join(" / ", tail) : "";
        if (detail.Length > 0)
            SetStatus(string.Format(Strings.Logcat_ExitWithReasonFormat, detail), StatusKind.Error);
        else
            SetError(Strings.Logcat_ProcessExitedNoReason);
    }

    private void OnLineReceived(string line)
    {
        var entry = ParseLine(line);
        lock (_sync)
        {
            while (_pending.Count >= MaxPendingEntries)
                _pending.Dequeue();
            _pending.Enqueue(entry);
        }
    }

    internal static LogEntry ParseLine(string line)
    {
        var m = AdbService.LogcatLineRegex().Match(line);
        if (!m.Success)
        {
            return new LogEntry { Raw = line, Message = line, Level = 'I' };
        }
        return new LogEntry
        {
            Time = m.Groups[1].Value,
            Pid = int.TryParse(m.Groups[2].Value, out var pid) ? pid : 0,
            Tid = int.TryParse(m.Groups[3].Value, out var tid) ? tid : 0,
            Level = m.Groups[4].Value[0],
            Tag = m.Groups[5].Value.Trim(),
            Message = m.Groups[6].Value,
        };
    }

    /// <summary>
    /// 把队列里的行批量搬进内存缓冲与屏显列表。
    /// 内存缓冲每周期多搬一些；屏显每周期最多 MaxFlushPerTick 行（高频时丢的只是显示，不丢保存内容）。
    /// 暂停显示时只更新内存缓冲，不动列表。
    /// </summary>
    private void FlushPending()
    {
        LogEntry[] batch;
        lock (_sync)
        {
            if (_pending.Count == 0) return;
            var n = Math.Min(_pending.Count, MaxDrainPerTick);
            batch = new LogEntry[n];
            for (var i = 0; i < n; i++) batch[i] = _pending.Dequeue();
        }

        lock (_sync)
        {
            _all.AddRange(batch);
            // 限制内存占用（环形缓冲）
            var overflow = _all.Count - AppSession.Settings.LogcatBufferLines;
            if (overflow > 0) _all.RemoveRange(0, overflow);
        }

        if (IsPaused)
        {
            Status = string.Format(Strings.Logcat_PausedFormat, _all.Count);
            return;
        }

        // 屏显只取最新的 MaxFlushPerTick 行，其余等待下个周期（不再丢保存内容）
        var display = batch.Length > MaxFlushPerTick
            ? batch[^MaxFlushPerTick..]
            : batch;

        foreach (var e in display) Entries.Add(e);

        // 屏显裁剪
        var displayOverflow = Entries.Count - MaxDisplayEntries;
        if (displayOverflow > 0)
        {
            for (var i = 0; i < displayOverflow; i++) Entries.RemoveAt(0);
        }

        Status = string.Format(Strings.Logcat_CapturingBufferFormat, _captureSerial, _all.Count);
    }

    /// <summary>仅清空屏显与保存缓冲，不碰设备。</summary>
    private void ClearScreen()
    {
        ClearScreenBuffers();
        Status = Strings.Logcat_ScreenCleared;
    }

    private void ClearScreenBuffers()
    {
        lock (_sync)
        {
            _all.Clear();
            _pending.Clear();
        }
        Entries.Clear();
        FilteredView.Refresh();
    }

    /// <summary>清除设备端的 logcat 缓冲区（logcat -b all -c）。</summary>
    private async Task ClearDeviceBufferAsync()
    {
        var serial = DeviceStore.SelectedSerial;
        if (serial is null) { Status = Strings.Common_SelectDeviceFirst; return; }
        try
        {
            await AppSession.Adb.ClearLogcatAsync(serial);
            SetStatus(Strings.Logcat_DeviceBufferCleared, StatusKind.Success);
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_FailedFormat, ex.Message);
        }
    }

    // ---------- 过滤 ----------

    private bool FilterEntry(object obj)
    {
        if (obj is not LogEntry e) return false;

        if (TagFilter.Length > 0 &&
            e.Tag.IndexOf(TagFilter, StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        if (Keyword.Length > 0 &&
            e.Message.IndexOf(Keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
            e.Tag.IndexOf(Keyword, StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        return true;
    }

    // ---------- 保存 ----------

    private void SaveToFile()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"logcat_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            Filter = Strings.Logcat_SaveFilter,
        };
        if (dialog.ShowDialog() != true) return;

        LogEntry[] snapshot;
        if (SaveFilteredOnly)
        {
            // 筛选视图的当前内容（与屏显一致）
            snapshot = FilteredView.OfType<LogEntry>().ToArray();
        }
        else
        {
            lock (_sync) snapshot = _all.ToArray();
        }

        var sb = new StringBuilder();
        foreach (var e in snapshot)
        {
            sb.AppendLine(e.Raw.Length > 0
                ? e.Raw
                : $"{e.Time} {e.Pid,5} {e.Tid,5} {e.Level} {e.Tag}: {e.Message}");
        }
        try
        {
            File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
            SetStatus(string.Format(Strings.Logcat_SavedFormat, snapshot.Length, dialog.FileName), StatusKind.Success);
        }
        catch (Exception ex)
        {
            SetErrorFormat(Strings.Common_FailedFormat, ex.Message);
        }
    }
}
