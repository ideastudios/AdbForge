using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Windows;
using AdbToolkit.Resources;
using AdbToolkit.Services;
using AdbToolkit.ViewModels;

namespace AdbToolkit;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\AdbForge_SingleInstance_Mutex";
    private const string SingleInstancePipeName = "AdbForge_SingleInstance_Pipe";

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _pipeCts;
    private bool _handlingUiException;
    private int _recentUiErrorCount;
    private DateTime _uiErrorWindowStart = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 最早注册全局异常钩子，覆盖启动期异常
        RegisterGlobalExceptionHandlers();

        // 单实例保护：已存在实例时唤醒原窗口并退出
        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            NotifyExistingInstance();
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown(0);
            return;
        }

        StartSingleInstanceListener();

        // 语言与主题必须在任何界面渲染前应用
        ApplyLanguageFromSettings();
        ThemeManager.ApplyFromSettings();
        base.OnStartup(e);

        LogService.Info($"Application started v{UpdateService.CurrentVersion}");

        // 每个窗口加载时按当前主题设置深色/浅色标题栏
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) => ThemeManager.ApplyWindowTheme(s as Window)));
    }

    private void RegisterGlobalExceptionHandlers()
    {
        // UI 线程未处理异常：记录日志 + 友好提示，加防重入与熔断避免无限弹窗
        DispatcherUnhandledException += (_, args) =>
        {
            LogService.Error("Unhandled UI thread exception", args.Exception);

            if (_handlingUiException || args.Exception is OutOfMemoryException)
                return;

            var now = DateTime.UtcNow;
            if ((now - _uiErrorWindowStart).TotalSeconds > 10)
            {
                _uiErrorWindowStart = now;
                _recentUiErrorCount = 0;
            }
            _recentUiErrorCount++;
            if (_recentUiErrorCount > 3)
            {
                LogService.Error("Too many consecutive UI exceptions; allowing crash to prevent dialog loop.");
                return;
            }

            _handlingUiException = true;
            try
            {
                MessageBox.Show(
                    string.Format(Strings.App_UnhandledErrorFormat, args.Exception.Message, LogService.LogDir),
                    Strings.Common_Error, MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
            }
            finally
            {
                _handlingUiException = false;
            }
        };

        // 后台任务未观察异常：记录并标记已处理
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogService.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        // 致命异常（非 UI 线程）：只能记录，进程即将退出
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogService.Error("Fatal unhandled exception (process terminating)", args.ExceptionObject as Exception);
        };
    }

    private void StartSingleInstanceListener()
    {
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        SingleInstancePipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server);
                    var msg = await reader.ReadLineAsync(ct);
                    if (string.Equals(msg, "SHOW", StringComparison.OrdinalIgnoreCase))
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (MainWindow != null)
                                TrayService.ShowMainWindow(MainWindow);
                        });
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    LogService.Warn($"Single-instance pipe listener error: {ex.Message}");
                    try { await Task.Delay(500, ct); } catch { break; }
                }
            }
        }, ct);
    }

    private static void NotifyExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", SingleInstancePipeName, PipeDirection.Out);
            client.Connect(1000);
            using var writer = new StreamWriter(client) { AutoFlush = true };
            writer.WriteLine("SHOW");
        }
        catch { /* 唤醒失败忽略 */ }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        CleanupAllResources();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupAllResources();
        LogService.Info($"Application exited (code {e.ApplicationExitCode})");
        base.OnExit(e);
    }

    private void CleanupAllResources()
    {
        try { _pipeCts?.Cancel(); } catch { }
        _pipeCts?.Dispose();
        _pipeCts = null;

        LogcatViewModel.ShutdownAll();
        ScreenInputViewModel.ShutdownAll();
        AppSession.Adb.KillAllActiveProcesses();
        TrayService.Dispose();

        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
    }

    /// <summary>按设置语言切换资源查找文化（仅影响 UI 语言；数字/日期仍跟随系统）。</summary>
    private static void ApplyLanguageFromSettings()
    {
        var lang = AppSession.Settings.Language;
        CultureInfo.CurrentUICulture = lang.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? new CultureInfo("en-US")
            : new CultureInfo("zh-CN");
    }
}
