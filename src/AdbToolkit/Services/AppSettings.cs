using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AdbToolkit.Services;

/// <summary>应用设置，持久化到 %APPDATA%\AdbToolkit\settings.json（原子写入）。</summary>
public class AppSettings
{
    private static readonly object SaveLock = new();

    /// <summary>adb.exe 完整路径；为空表示自动探测。</summary>
    public string AdbPath { get; set; } = "";

    /// <summary>设备列表轮询间隔（毫秒）。</summary>
    public int DevicePollMs { get; set; } = 2000;

    /// <summary>Logcat 内存中保留的最大行数。</summary>
    public int LogcatBufferLines { get; set; } = 5000;

    /// <summary>截图 / 录屏保存目录（屏幕与输入页记住位置）。</summary>
    public string ScreenShotDir { get; set; } = "";

    /// <summary>上次 APK 提取目录（提取对话框记住位置）。</summary>
    public string LastExtractDir { get; set; } = "";

    /// <summary>主题："light" / "dark"。</summary>
    public string Theme { get; set; } = ThemeManager.Light;

    /// <summary>界面语言："zh" / "en"（启动时应用，修改后需重启）。</summary>
    public string Language { get; set; } = "zh";

    /// <summary>关闭主窗口时是否隐藏到系统托盘（关闭 = 直接退出）。</summary>
    public bool HideToTrayOnClose { get; set; }

    /// <summary>更新服务器地址（托管版本描述 JSON）；为空表示使用 GitHub Releases。</summary>
    public string UpdateUrl { get; set; } = "";

    /// <summary>文件页上次的根路径与本机保存目录（重启后恢复）。</summary>
    public string FilesRootPath { get; set; } = "";

    public string FilesLocalDir { get; set; } = "";

    /// <summary>主窗口位置与大小（正常退出时记录，下次启动恢复）。</summary>
    public double WindowLeft { get; set; } = double.NaN;

    public double WindowTop { get; set; } = double.NaN;

    public double WindowWidth { get; set; } = double.NaN;

    public double WindowHeight { get; set; } = double.NaN;

    public bool WindowMaximized { get; set; }

    /// <summary>是否已完成首次运行引导。</summary>
    public bool FirstRunDone { get; set; }

    /// <summary>已弹过"隐藏到托盘"气泡提示的应用版本；同版本只提示一次，升级后重提一次。</summary>
    public string TrayTipShownVersion { get; set; } = "";

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AdbToolkit");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    /// <summary>
    /// 序列化选项。窗口位置字段未记录时是 double.NaN，而 NaN / Infinity 不是合法 JSON，
    /// 默认序列化会抛异常——用转换器把它们写成 null，读取时还原为 NaN。
    /// </summary>
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new NaNDoubleConverter() },
    };

    private sealed class NaNDoubleConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Number ? reader.GetDouble() : double.NaN;

        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
        {
            if (double.IsFinite(value)) writer.WriteNumberValue(value);
            else writer.WriteNullValue();
        }
    }

    public static AppSettings Load() => LoadFromPath(FilePath);

    internal static AppSettings LoadFromPath(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                var json = File.ReadAllText(filePath);
                // 兼容 PowerShell Set-Content -Encoding UTF8 写入的 BOM
                if (json.Length > 0 && json[0] == '\uFEFF') json = json[1..];
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (settings != null) return settings;
            }
        }
        catch (Exception ex)
        {
            LogService.Error($"配置文件损坏，已回退默认设置: {filePath}", ex);
            try
            {
                if (File.Exists(filePath))
                    File.Copy(filePath, filePath + ".corrupt", overwrite: true);
            }
            catch { /* 备份失败忽略 */ }
        }
        return new AppSettings();
    }

    public void Save() => SaveToPath(FilePath);

    internal void SaveToPath(string filePath)
    {
        try
        {
            lock (SaveLock)
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = filePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
                File.Move(tmp, filePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            // 保存失败记录日志，不向上抛出以免阻塞窗口关闭
            LogService.Error($"保存配置文件失败: {filePath}", ex);
        }
    }
}
