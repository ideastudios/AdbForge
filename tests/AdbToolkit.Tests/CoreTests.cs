using System.IO;
using AdbToolkit.Services;
using AdbToolkit.Views;
using Xunit;

namespace AdbToolkit.Tests;

public class UpdateServiceTests
{
    [Theory]
    [InlineData("https://github.com/ideastudios/AdbForge/releases", false, true)]
    [InlineData("http://127.0.0.1:8080/latest.json", false, true)]
    [InlineData("http://localhost/feed.json", false, true)]
    [InlineData("http://example.com/latest.json", false, false)]
    [InlineData("http://example.com/latest.json", true, true)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", true, false)]
    [InlineData(@"\\attacker\share\evil.exe", true, false)]
    [InlineData("javascript:alert(1)", true, false)]
    [InlineData("", true, false)]
    public void IsSafeWebUrl_ValidatesSchemeAndHost(string url, bool allowHttp, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsSafeWebUrl(url, allowHttp: allowHttp));
    }

    [Theory]
    [InlineData("0.5.3", "0.5.3")]
    [InlineData("v0.6.0", "0.6.0")]
    [InlineData("v1.2.3-beta.1", "1.2.3")]
    [InlineData("2.0.0+build.42", "2.0.0")]
    public void TryParseVersion_SupportsSemVer(string raw, string expected)
    {
        Assert.True(UpdateService.TryParseVersion(raw, out var version));
        Assert.Equal(Version.Parse(expected), version);
    }

    [Fact]
    public void BuildSafeDestinationPath_BlocksPathTraversal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AdbForgeTestDir");
        var safe = UpdateService.BuildSafeDestinationPath(dir, @"..\..\evil.zip");
        Assert.Equal(Path.Combine(Path.GetFullPath(dir), "evil.zip"), safe);

        Assert.Throws<ArgumentException>(() => UpdateService.BuildSafeDestinationPath(dir, ".."));
        Assert.Throws<ArgumentException>(() => UpdateService.BuildSafeDestinationPath(dir, ""));
    }
}

public class AdbServiceTests
{
    [Fact]
    public void ShellArg_EscapesSingleQuotesAndMetacharacters()
    {
        Assert.Equal("'hello; rm -rf /'", AdbService.ShellArg("hello; rm -rf /"));
        Assert.Equal("'it'\\''s ok'", AdbService.ShellArg("it's ok"));
    }

    [Fact]
    public void QuoteLocal_EscapesSpacesAndQuotes()
    {
        Assert.Equal("C:/temp/test.apk", AdbService.QuoteLocal(@"C:\temp\test.apk"));
        Assert.Equal("\"C:/my folder/app.apk\"", AdbService.QuoteLocal(@"C:\my folder\app.apk"));
    }

    [Fact]
    public void ParseLsOutput_HandlesSpacesAndSameSizeAsYear()
    {
        // 文件大小恰好等于时间/年份 token（如 2024），不应误截断文件名
        var ls = """
            total 16
            drwxr-xr-x 2 root root 4096 2024-01-15 12:34 my folder
            -rw-r--r-- 1 root root 2024 2024-01-15 2024 report final.txt
            lrwxrwxrwx 1 root root   11 2024-01-15 08:00 sdcard -> /storage/self/primary
            """;
        var items = AdbService.ParseLsOutput(ls);
        Assert.Equal(3, items.Count);
        Assert.Contains(items, f => f.IsDir && f.Name == "my folder");
        Assert.Contains(items, f => f.IsSymlink && f.Name == "sdcard");
        Assert.Contains(items, f => !f.IsDir && f.Size == 2024 && f.Name == "report final.txt");
    }

    [Fact]
    public void ExtractForeground_IgnoresNoiseAndExtractsComponent()
    {
        var raw = "  mResumedActivity: ActivityRecord{abc u0 com.android.settings/.Settings t12}";
        var fg = AdbService.ExtractForeground(raw, "Activity");
        Assert.NotNull(fg);
        Assert.Equal("com.android.settings", fg!.Package);
        Assert.Equal("com.android.settings/.Settings", fg.Component);
    }

    [Fact]
    public void ExtractDumpsysPermissions_StopsAtIndentChange()
    {
        var raw = """
                requested permissions:
                  android.permission.INTERNET
                  android.permission.CAMERA
                install permissions:
                  android.permission.ACCESS_NETWORK_STATE: granted=true
            """;
        var perms = AdbService.ExtractDumpsysPermissions(raw);
        Assert.Equal(["android.permission.INTERNET", "android.permission.CAMERA"], perms);
    }
}

public class DeviceAppHelperTests
{
    [Fact]
    public void ExtractJson_SkipsNoisyPrefixAndReadsSentinelLine()
    {
        var stdout = "WARNING: hidden api access\n#ADBForge-AppInfo/1\r\n{\"sdk\":32,\"apps\":[]}\r\n";
        var json = DeviceAppHelper.ExtractJson(stdout);
        Assert.Equal("{\"sdk\":32,\"apps\":[]}", json);
    }

    [Fact]
    public void ParseDetail_ReadsComponentsAndSizes()
    {
        var json = """
            {
              "sdk": 32,
              "app": {
                "package": "com.example.demo",
                "label": "Demo App",
                "sourceDir": "/data/app/base.apk",
                "system": false,
                "versionName": "1.0.0",
                "versionCode": 10,
                "minSdk": 24,
                "targetSdk": 34,
                "apkSize": 123456,
                "firstInstallTime": 1700000000000,
                "lastUpdateTime": 1700000001000,
                "installer": "com.android.vending",
                "flags": 0,
                "permissions": ["android.permission.INTERNET"],
                "activities": [{"name": "com.example.demo.MainActivity", "exported": true}],
                "services": [],
                "receivers": [],
                "providers": []
              }
            }
            """;
        var d = DeviceAppHelper.ParseDetail(json);
        Assert.Equal("com.example.demo", d.Package);
        Assert.Equal("Demo App", d.Label);
        Assert.Equal(123456, d.ApkSize);
        Assert.Single(d.Activities);
        Assert.True(d.Activities[0].Value);
    }

    [Theory]
    [InlineData("com.android.settings", true)]
    [InlineData("android", true)]
    [InlineData("com.example;rm -rf /", false)]
    [InlineData("", false)]
    public void IsPackageName_ValidatesStrictly(string pkg, bool expected)
    {
        Assert.Equal(expected, DeviceAppHelper.IsPackageName(pkg));
    }
}

public class AppSettingsAndMiscTests
{
    [Fact]
    public void AppSettings_RoundTripAndCorruptBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AdbForge_Test_" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        try
        {
            var s = new AppSettings { Theme = "dark", WindowLeft = double.NaN, WindowWidth = 1280 };
            s.SaveToPath(path);

            var loaded = AppSettings.LoadFromPath(path);
            Assert.Equal("dark", loaded.Theme);
            Assert.True(double.IsNaN(loaded.WindowLeft));
            Assert.Equal(1280, loaded.WindowWidth);

            // 写入损坏 JSON：应自动回退默认值并备份 .corrupt
            File.WriteAllText(path, "{ broken json");
            var fallback = AppSettings.LoadFromPath(path);
            Assert.Equal("light", fallback.Theme);
            Assert.True(File.Exists(path + ".corrupt"));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ApkParser_InvalidArscReturnsNullSafely()
    {
        Assert.Null(ApkParser.GetStringFromArsc([], 0x7f010000));
        Assert.Null(ApkParser.GetStringFromArsc([0x02, 0x00, 0x0c, 0x00], 0x7f010000));
    }

    [Fact]
    public void KeyboardForward_FormatsSpacesAndShellMetachars()
    {
        Assert.Equal("'hello%sworld$1'", KeyboardForwardWindow.FormatInputTextArg("hello world$1"));
    }
}
