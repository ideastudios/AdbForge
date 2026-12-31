using System.IO;
using AdbToolkit.Models;
using AdbToolkit.Services;
using Xunit;

namespace AdbToolkit.Tests;

/// <summary>
/// 真机端到端集成测试：仅在本地存在在线 adb 设备时执行验证；CI 无设备环境下自动安全跳过。
/// </summary>
public class DeviceIntegrationTests
{
    private static async Task<string?> TryGetOnlineSerialAsync()
    {
        var adbPath = AdbService.DetectAdbPath();
        AppSession.Adb.AdbPath = adbPath;
        try
        {
            var devices = await AppSession.Adb.ListDevicesAsync();
            return devices.FirstOrDefault(d => d.State == AdbDeviceState.Device)?.Serial;
        }
        catch
        {
            return null;
        }
    }

    [Fact]
    public async Task RealDevice_EndToEnd_CoreServices()
    {
        var serial = await TryGetOnlineSerialAsync();
        if (serial is null) return; // 无真机环境（如 CI）自动跳过

        // 1. 前台应用 & 可见窗口
        var fg = await AppSession.Adb.GetForegroundAsync(serial);
        Assert.NotNull(fg);
        var windows = await AppSession.Adb.GetVisibleWindowsAsync(serial);
        Assert.NotEmpty(windows);

        // 2. 截图（exec-out 并发读取 stderr，验证 PNG 魔数）
        var png = await AppSession.Adb.CaptureScreenAsync(serial);
        Assert.True(png.Length > 1024);
        Assert.Equal(0x89, png[0]);
        Assert.Equal((byte)'P', png[1]);
        Assert.Equal((byte)'N', png[2]);
        Assert.Equal((byte)'G', png[3]);

        // 3. 目录列举
        var sdcard = await AppSession.Adb.ListDirectoryAsync(serial, "/sdcard");
        Assert.NotNull(sdcard);

        // 4. 属性与 Settings 读取
        var props = await AppSession.Adb.ListPropsAsync(serial);
        Assert.NotEmpty(props);
        var settings = await AppSession.Adb.ListSettingsAsync(serial, "global");
        Assert.NotEmpty(settings);

        // 5. 新版设备端 Helper (v2)：列表 + 详情
        var apps = await DeviceAppHelper.ListAppsAsync(serial, includeSystem: true);
        Assert.NotNull(apps);
        Assert.NotEmpty(apps!);

        var detail = await DeviceAppHelper.DetailAsync(serial, "com.android.settings");
        Assert.NotNull(detail);
        Assert.Equal("com.android.settings", detail!.Package);
        Assert.True(detail.ApkSize > 0);
        Assert.NotEmpty(detail.Activities);

        // 6. 中文 Windows 本地路径推拉往返测试（验证 8.3 短路径 / ASCII 中转修复）
        var cnDir = Path.Combine(Path.GetTempPath(), "AdbForge_中文测试_" + Guid.NewGuid().ToString("N")[..6]);
        var remoteFile = "/data/local/tmp/adbforge_roundtrip_test.txt";
        try
        {
            Directory.CreateDirectory(cnDir);
            var localSrc = Path.Combine(cnDir, "adbforge_roundtrip_test.txt");
            var localDst = Path.Combine(cnDir, "pulled_back.txt");
            var payload = "AdbForge real-device verification " + DateTime.UtcNow.ToString("O");
            await File.WriteAllTextAsync(localSrc, payload);

            var push = await AppSession.Adb.PushFileToDirAsync(serial, localSrc, "/data/local/tmp");
            Assert.True(push.Success, push.Combined);

            var pull = await AppSession.Adb.PullFileToAsync(serial, remoteFile, localDst);
            Assert.True(pull.Success, pull.Combined);
            Assert.Equal(payload, await File.ReadAllTextAsync(localDst));
        }
        finally
        {
            await AppSession.Adb.RunShellAsync($"rm -f {AdbService.ShellArg(remoteFile)}", serial);
            try { if (Directory.Exists(cnDir)) Directory.Delete(cnDir, true); } catch { }
        }
    }
}
