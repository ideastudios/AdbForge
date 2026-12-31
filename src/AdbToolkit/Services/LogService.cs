using System.IO;

namespace AdbToolkit.Services;

/// <summary>
/// 本地文件日志：%APPDATA%\AdbToolkit\logs\app_YYYYMMDD.log。
/// 支持单文件大小轮转（20MB）与过期清理（保留 14 天）；任何写入失败均静默忽略，永不影响主功能。
/// </summary>
public static class LogService
{
    private const int RetentionDays = 14;
    private const long MaxFileBytes = 20 * 1024 * 1024;
    private static readonly object Sync = new();
    private static DateTime _lastCleanupDate = DateTime.MinValue;

    public static string LogDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AdbToolkit", "logs");

    public static void Info(string msg) => Write("INFO", msg, null);

    public static void Warn(string msg) => Write("WARN", msg, null);

    public static void Error(string msg, Exception? ex = null) => Write("ERROR", msg, ex);

    private static void Write(string level, string msg, Exception? ex)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDir);
                var now = DateTime.Now;
                if (now.Date != _lastCleanupDate)
                {
                    _lastCleanupDate = now.Date;
                    CleanupOldLogsLocked(now);
                }

                var file = Path.Combine(LogDir, $"app_{now:yyyyMMdd}.log");
                if (File.Exists(file) && new FileInfo(file).Length >= MaxFileBytes)
                {
                    var rotated = Path.Combine(LogDir, $"app_{now:yyyyMMdd_HHmmss}.log");
                    try { File.Move(file, rotated, overwrite: true); } catch { }
                }

                File.AppendAllText(file,
                    $"{now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}" +
                    (ex == null ? "" : $"\n{ex}") + Environment.NewLine);
            }
        }
        catch { /* 日志写入失败不影响功能 */ }
    }

    private static void CleanupOldLogsLocked(DateTime now)
    {
        try
        {
            var cutoff = now.AddDays(-RetentionDays);
            foreach (var f in Directory.EnumerateFiles(LogDir, "app_*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(f) < cutoff)
                        File.Delete(f);
                }
                catch { /* 跳过被占用的日志文件 */ }
            }
        }
        catch { }
    }
}
