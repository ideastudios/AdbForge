namespace AdbToolkit.Models;

/// <summary>
/// 应用详情窗口的展示数据。设备端 helper 与回退的 dumpsys / APK 本地解析两条路径都归一到它，
/// 取不到的字段统一为 "—"。
/// </summary>
public record AppDetailData
{
    public string? Label { get; init; }

    public string ApkPath { get; init; } = "";

    public string VersionName { get; init; } = "—";

    public string VersionCode { get; init; } = "—";

    public string MinSdk { get; init; } = "—";

    public string TargetSdk { get; init; } = "—";

    public string ApkSizeText { get; init; } = "—";

    public string FirstInstall { get; init; } = "—";

    public string LastUpdate { get; init; } = "—";

    public string Installer { get; init; } = "—";

    public string FlagsText { get; init; } = "—";

    public List<string> Permissions { get; init; } = new();

    /// <summary>组件名带 " [exported]" 后缀表示对外暴露。</summary>
    public List<string> Activities { get; init; } = new();

    public List<string> Services { get; init; } = new();

    public List<string> Receivers { get; init; } = new();

    public List<string> Providers { get; init; } = new();
}
