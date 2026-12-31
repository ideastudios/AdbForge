using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AdbToolkit.Resources;

namespace AdbToolkit.Services;

public class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool HasNewVersion { get; init; }
    public string Message { get; init; } = "";
    public string? DownloadUrl { get; init; }

    // ---------- GitHub Releases 专用 ----------
    /// <summary>Release 页面地址（无安装包或下载失败时引导用户打开）。</summary>
    public string? PageUrl { get; init; }
    /// <summary>安装包文件名（如 AdbForge-0.3.1-portable.zip）。</summary>
    public string? AssetName { get; init; }
    /// <summary>安装包字节数。</summary>
    public long AssetSize { get; init; }
    /// <summary>安装包下载地址。</summary>
    public string? AssetUrl { get; init; }
    /// <summary>可选 SHA256SUMS 资产地址（若 Release 提供，将在下载后自动校验）。</summary>
    public string? ChecksumUrl { get; init; }
    /// <summary>Release 说明（已截断）。</summary>
    public string? Notes { get; init; }
}

/// <summary>更新描述文件格式（托管在任意 HTTPS 服务器上的 JSON）。</summary>
public class UpdateFeed
{
    public string Version { get; set; } = "";
    public string? Url { get; set; }
    public string? Notes { get; set; }
    public string? Sha256 { get; set; }
}

/// <summary>GitHub Releases API 返回结构（只取用到的字段）。</summary>
internal class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }

    [JsonPropertyName("assets")]
    public GitHubAsset[]? Assets { get; set; }
}

internal class GitHubAsset
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
}

/// <summary>
/// 更新检查客户端，两种来源：
/// 1. GitHub Releases（默认）：api.github.com/repos/{repo}/releases/latest，无需维护描述文件；
/// 2. 自定义 JSON 描述：{"version":"1.0.0","url":"...","notes":"..."}（设置页填写 URL 时启用）。
/// 与当前程序集版本比较，支持直接下载 Release 安装包。
/// </summary>
public static class UpdateService
{
    private const string GitHubRepo = "ideastudios/AdbForge";

    private static readonly Lazy<string> CachedVersion = new(() =>
    {
        try
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrEmpty(path))
                path = Assembly.GetExecutingAssembly().Location;
            if (!string.IsNullOrEmpty(path))
            {
                var v = FileVersionInfo.GetVersionInfo(path).FileVersion;
                if (!string.IsNullOrEmpty(v)) return v;
            }
        }
        catch { /* 回退默认 */ }
        return "0.0.0";
    });

    /// <summary>当前版本（读取 exe 的文件版本并缓存；单文件发布下 Assembly.Location 为空，需走 ProcessPath）。</summary>
    public static string CurrentVersion => CachedVersion.Value;

    private static readonly HttpClient Http = CreateClient(TimeSpan.FromSeconds(10));
    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(5));

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", $"AdbForge/{CurrentVersion}");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept", "application/vnd.github+json");
        return client;
    }

    /// <summary>
    /// 校验是否为安全的 HTTP(S) URL。
    /// 默认仅允许 https；当 allowLocalHttp=true 时允许 http://localhost / 127.0.0.1 以便本地调试。
    /// </summary>
    public static bool IsSafeWebUrl(string? url, bool allowHttp = false, bool allowLocalHttp = true)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            if (allowHttp) return true;
            if (allowLocalHttp && uri.IsLoopback) return true;
        }
        return false;
    }

    /// <summary>
    /// 解析版本号，兼容可选 'v' 前缀及 SemVer 预发布/构建元数据后缀（如 v0.6.0-beta.1+sha）。
    /// </summary>
    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0) s = s[..cut];
        return Version.TryParse(s, out version!);
    }

    /// <summary>解析版本描述 JSON（自定义 URL 来源）。</summary>
    public static async Task<UpdateCheckResult> CheckAsync(string feedUrl, CancellationToken ct = default)
    {
        if (!IsSafeWebUrl(feedUrl))
            return new UpdateCheckResult { Success = false, Message = Strings.Update_BadFormat };

        try
        {
            var json = await Http.GetStringAsync(feedUrl, ct);
            var feed = JsonSerializer.Deserialize<UpdateFeed>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (feed == null || string.IsNullOrWhiteSpace(feed.Version))
                return new UpdateCheckResult { Success = false, Message = Strings.Update_BadFormat };

            if (!TryParseVersion(feed.Version, out var latest))
                return new UpdateCheckResult { Success = false, Message = string.Format(Strings.Update_InvalidVersion, feed.Version) };

            TryParseVersion(CurrentVersion, out var current);
            if (latest <= current)
                return new UpdateCheckResult { Success = true, Message = string.Format(Strings.Update_UpToDate, CurrentVersion) };

            var safeUrl = IsSafeWebUrl(feed.Url) ? feed.Url : null;
            return new UpdateCheckResult
            {
                Success = true,
                HasNewVersion = true,
                DownloadUrl = safeUrl,
                Message = string.Format(Strings.Update_NewVersionFormat, feed.Version, CurrentVersion) +
                          (string.IsNullOrEmpty(feed.Notes) ? "" : "\n" + string.Format(Strings.Update_NotesPrefix, feed.Notes)) +
                          (string.IsNullOrEmpty(safeUrl) ? "" : "\n" + string.Format(Strings.Update_UrlPrefix, safeUrl)),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Error("更新检查失败", ex);
            return new UpdateCheckResult { Success = false, Message = string.Format(Strings.Update_CannotConnect, ex.Message) };
        }
    }

    /// <summary>检查 GitHub Releases 最新版本（UpdateUrl 留空时的默认来源）。</summary>
    public static async Task<UpdateCheckResult> CheckGitHubAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, $"https://api.github.com/repos/{GitHubRepo}/releases/latest");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return new UpdateCheckResult { Success = false, Message = Strings.Update_GitHubNoRelease };
                return new UpdateCheckResult
                {
                    Success = false,
                    Message = string.Format(Strings.Update_GitHubHttpErrorFormat, (int)resp.StatusCode),
                };
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            var release = JsonSerializer.Deserialize<GitHubRelease>(json);
            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
                return new UpdateCheckResult { Success = false, Message = Strings.Update_GitHubBadFormat };

            if (!TryParseVersion(release.TagName, out var latest))
                return new UpdateCheckResult { Success = false, Message = string.Format(Strings.Update_InvalidVersion, release.TagName) };

            TryParseVersion(CurrentVersion, out var current);
            if (latest <= current)
                return new UpdateCheckResult { Success = true, Message = string.Format(Strings.Update_UpToDate, CurrentVersion) };

            // 安装包：优先 AdbForge*.zip，否则任一 zip
            var asset = release.Assets
                ?.FirstOrDefault(a => a.Name != null
                    && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    && a.Name.StartsWith("AdbForge", StringComparison.OrdinalIgnoreCase))
                ?? release.Assets?.FirstOrDefault(a => a.Name != null
                    && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

            var checksumAsset = release.Assets?.FirstOrDefault(a => a.Name != null
                && (a.Name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase)
                    || a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)
                    || (asset?.Name != null && a.Name.Equals(asset.Name + ".sha256", StringComparison.OrdinalIgnoreCase))));

            var notes = Truncate(release.Body);
            var msg = string.Format(Strings.Update_NewVersionFormat, release.TagName, CurrentVersion) +
                      (string.IsNullOrEmpty(notes) ? "" : "\n" + string.Format(Strings.Update_NotesPrefix, notes)) +
                      (asset != null
                          ? "\n" + string.Format(Strings.Update_AssetFormat, asset.Name, asset.Size / 1024.0 / 1024.0)
                          : "");

            return new UpdateCheckResult
            {
                Success = true,
                HasNewVersion = true,
                PageUrl = IsSafeWebUrl(release.HtmlUrl) ? release.HtmlUrl : null,
                AssetName = asset?.Name,
                AssetSize = asset?.Size ?? 0,
                AssetUrl = IsSafeWebUrl(asset?.BrowserDownloadUrl) ? asset!.BrowserDownloadUrl : null,
                ChecksumUrl = IsSafeWebUrl(checksumAsset?.BrowserDownloadUrl) ? checksumAsset!.BrowserDownloadUrl : null,
                Notes = notes,
                Message = msg,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Error("GitHub 更新检查失败", ex);
            return new UpdateCheckResult { Success = false, Message = string.Format(Strings.Update_CannotConnect, ex.Message) };
        }
    }

    /// <summary>清洗文件名并校验目标路径位于指定目录内，防止路径遍历。</summary>
    public static string BuildSafeDestinationPath(string directory, string fileName)
    {
        var safeName = Path.GetFileName(fileName ?? "").Trim();
        if (string.IsNullOrEmpty(safeName) || safeName is "." or ".."
            || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Invalid download file name.", nameof(fileName));

        var fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                      + Path.DirectorySeparatorChar;
        var fullDest = Path.GetFullPath(Path.Combine(directory, safeName));
        if (!fullDest.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Download destination escapes target directory.");

        return fullDest;
    }

    /// <summary>
    /// 下载 Release 安装包到 Downloads\AdbForge，先写入 .part 临时文件再原子重命名。
    /// 若提供 checksumUrl，则自动验证 SHA-256 完整性。任何异常/取消都会清理半截 .part 文件。
    /// </summary>
    public static async Task<string> DownloadReleaseAsync(
        string url, string fileName, Action<long, long>? progress,
        CancellationToken ct = default, string? checksumUrl = null)
    {
        if (!IsSafeWebUrl(url))
            throw new InvalidOperationException("Unsafe download URL.");

        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "AdbForge");
        Directory.CreateDirectory(dir);
        var dest = BuildSafeDestinationPath(dir, fileName);
        var part = dest + ".part";

        try
        {
            using var resp = await DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? -1;

            string actualSha256;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                    sha.AppendData(buffer, 0, n);
                    read += n;
                    progress?.Invoke(read, total);
                }
                actualSha256 = Convert.ToHexString(sha.GetHashAndReset());
            }

            if (!string.IsNullOrEmpty(checksumUrl) && IsSafeWebUrl(checksumUrl))
            {
                var expected = await FetchExpectedSha256Async(checksumUrl, Path.GetFileName(dest), ct);
                if (!string.IsNullOrEmpty(expected) &&
                    !string.Equals(actualSha256, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"SHA-256 mismatch: expected {expected}, got {actualSha256}");
                }
            }

            File.Move(part, dest, overwrite: true);
            return dest;
        }
        catch
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { /* 清理失败不影响原异常 */ }
            throw;
        }
    }

    private static async Task<string?> FetchExpectedSha256Async(
        string checksumUrl, string targetFileName, CancellationToken ct)
    {
        try
        {
            var text = await Http.GetStringAsync(checksumUrl, ct);
            foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length < 64) continue;
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 1 && parts[0].Length == 64)
                    return parts[0];
                if (parts.Length >= 2)
                {
                    var name = parts[^1].TrimStart('*');
                    if (string.Equals(Path.GetFileName(name), targetFileName, StringComparison.OrdinalIgnoreCase)
                        && parts[0].Length == 64)
                        return parts[0];
                }
            }
        }
        catch (Exception ex)
        {
            LogService.Error("获取 SHA256SUMS 失败", ex);
        }
        return null;
    }

    private static string? Truncate(string? text, int max = 400)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>用系统默认浏览器打开下载地址 / Release 页面（严格校验协议为 http/https）。</summary>
    public static void OpenDownloadUrl(string url)
    {
        if (!IsSafeWebUrl(url, allowHttp: true))
        {
            LogService.Error($"拒绝打开非 HTTP(S) 地址: {url}");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Error("打开下载地址失败", ex);
        }
    }
}
