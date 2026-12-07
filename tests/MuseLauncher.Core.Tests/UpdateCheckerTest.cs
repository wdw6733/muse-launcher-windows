using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// 应用内检查更新（GitHub Releases，wdw6733/muse-launcher-windows）：
/// 仓库指向、版本比较、Release JSON 解析与资产选择。
/// </summary>
public class UpdateCheckerTest
{
    [Fact]
    public void ReleaseEndpoints_PointAtForkRepo()
    {
        Assert.Equal(
            "https://api.github.com/repos/wdw6733/muse-launcher-windows/releases/latest",
            AppUpdateHelper.ReleasesApiUrl);
        Assert.Equal(
            "https://github.com/wdw6733/muse-launcher-windows/releases/latest",
            AppUpdateHelper.ReleasesWebUrl);
    }

    [Fact]
    public void IsNewerVersion_NumericSegments()
    {
        Assert.True(AppUpdateHelper.IsNewerVersion("v1.2.6", "1.2.5"));
        Assert.True(AppUpdateHelper.IsNewerVersion("1.2.6", "1.2.5"));
        Assert.True(AppUpdateHelper.IsNewerVersion("v1.3.0", "1.2.6"));
        Assert.True(AppUpdateHelper.IsNewerVersion("2.0.0", "1.9.9"));
        Assert.False(AppUpdateHelper.IsNewerVersion("v1.2.6", "1.2.6"));
        Assert.False(AppUpdateHelper.IsNewerVersion("v1.2.5", "1.2.6"));
        Assert.False(AppUpdateHelper.IsNewerVersion("", "1.2.6"));
        Assert.False(AppUpdateHelper.IsNewerVersion("v1.2.6", ""));
    }

    [Fact]
    public void ParseReleaseJson_PicksLauncherZipAsset()
    {
        const string json = """
        {
          "tag_name": "v1.2.6",
          "name": "Muse Launcher Windows v1.2.6",
          "body": "## 更新内容\n- 账号拖动排序同步\n- 应用内一键更新",
          "html_url": "https://github.com/wdw6733/muse-launcher-windows/releases/tag/v1.2.6",
          "assets": [
            {
              "name": "muse-launcher-windows.zip",
              "browser_download_url": "https://github.com/wdw6733/muse-launcher-windows/releases/download/v1.2.6/muse-launcher-windows.zip",
              "size": 73400320
            }
          ]
        }
        """;

        var info = AppUpdateHelper.ParseReleaseJson(json);
        Assert.NotNull(info);
        Assert.Equal("v1.2.6", info!.TagName);
        Assert.Equal("1.2.6", info.VersionName);
        Assert.Equal("muse-launcher-windows.zip", info.AssetName);
        Assert.Equal(
            "https://github.com/wdw6733/muse-launcher-windows/releases/download/v1.2.6/muse-launcher-windows.zip",
            info.AssetUrl);
        Assert.Equal(73400320, info.AssetSizeBytes);
        Assert.Contains("账号拖动排序同步", info.Notes);
        Assert.True(AppUpdateHelper.IsNewerVersion(info.VersionName, "1.2.5"));
        Assert.False(AppUpdateHelper.IsNewerVersion(info.VersionName, "1.2.6"));
    }

    [Fact]
    public void ParseReleaseJson_NoZipAsset_KeepsEmptyAssetUrl()
    {
        const string json = """
        {
          "tag_name": "v9.9.9",
          "name": "notes only",
          "body": "",
          "html_url": "https://github.com/wdw6733/muse-launcher-windows/releases/tag/v9.9.9",
          "assets": []
        }
        """;

        var info = AppUpdateHelper.ParseReleaseJson(json);
        Assert.NotNull(info);
        Assert.Equal("", info!.AssetUrl);
        Assert.Equal("", info.AssetName);
    }

    [Fact]
    public void ParseReleaseJson_InvalidInput_ReturnsNull()
    {
        Assert.Null(AppUpdateHelper.ParseReleaseJson(null));
        Assert.Null(AppUpdateHelper.ParseReleaseJson(""));
        Assert.Null(AppUpdateHelper.ParseReleaseJson("not json"));
        Assert.Null(AppUpdateHelper.ParseReleaseJson("{\"name\":\"no tag\"}"));
    }

    [Fact]
    public void ParseReleaseJson_PrefersPatchWithinSameMajorMinor()
    {
        const string json = """
        {"tag_name":"v1.2.20","name":"x","body":"","html_url":"https://example.com",
         "assets":[
          {"name":"muse-launcher-windows.zip","browser_download_url":"https://example.com/full.zip","size":74000000},
          {"name":"MuseLauncher-win-x64-patch.zip","browser_download_url":"https://example.com/MuseLauncher-win-x64-patch.zip","size":410000}]}
        """;
        Assert.Equal("MuseLauncher-win-x64-patch.zip", AppUpdateHelper.ParseReleaseJson(json, "1.2.19")!.AssetName);
        Assert.Equal("muse-launcher-windows.zip", AppUpdateHelper.ParseReleaseJson(json, "1.1.9")!.AssetName);
    }
}
