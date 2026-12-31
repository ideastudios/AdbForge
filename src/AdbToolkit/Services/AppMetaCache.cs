using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;

namespace AdbToolkit.Services;

/// <summary>单个应用的 manifest 解析结果缓存。</summary>
public class CachedAppMeta
{
    public string? Label { get; set; }
    public List<string> Activities { get; set; } = new();
    public List<string> Services { get; set; } = new();
    public List<string> Receivers { get; set; } = new();
    public List<string> Providers { get; set; } = new();
    public List<string> ManifestPermissions { get; set; } = new();
}

/// <summary>应用名与组件列表的磁盘缓存（%APPDATA%\AdbToolkit\appmeta.json，线程安全 + 原子写入）。</summary>
public static class AppMetaCache
{
    private static readonly object SaveLock = new();

    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AdbToolkit");

    private static string FilePath => Path.Combine(Dir, "appmeta.json");

    /// <summary>缓存文件路径（设置页统计显示用）。</summary>
    public static string CacheFilePath => FilePath;

    /// <summary>临时 APK 存放目录（解析应用名时暂存）。</summary>
    public static string TempApkDir => Path.Combine(Path.GetTempPath(), "AdbToolkit");

    public static ConcurrentDictionary<string, CachedAppMeta> Map { get; } = Load();

    private static ConcurrentDictionary<string, CachedAppMeta> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var map = JsonSerializer.Deserialize<Dictionary<string, CachedAppMeta>>(
                    File.ReadAllText(FilePath));
                if (map != null) return new ConcurrentDictionary<string, CachedAppMeta>(map);
            }
        }
        catch (Exception ex)
        {
            LogService.Error("读取应用元数据缓存失败，将重建缓存", ex);
        }
        return new ConcurrentDictionary<string, CachedAppMeta>();
    }

    public static CachedAppMeta? Get(string package) =>
        Map.TryGetValue(package, out var m) ? m : null;

    public static void Put(string package, CachedAppMeta meta) => Map[package] = meta;

    /// <summary>清空全部缓存并删除缓存文件（设置页"清除 PC 缓存"用）。</summary>
    public static void ClearAndReset()
    {
        Map.Clear();
        try
        {
            lock (SaveLock)
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
        }
        catch { /* 删除失败下次覆盖 */ }
    }

    public static void Save()
    {
        try
        {
            lock (SaveLock)
            {
                Directory.CreateDirectory(Dir);
                var snapshot = new Dictionary<string, CachedAppMeta>(Map);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot,
                    new JsonSerializerOptions { WriteIndented = false }));
                File.Move(tmp, FilePath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            LogService.Error("保存应用元数据缓存失败", ex);
        }
    }
}
