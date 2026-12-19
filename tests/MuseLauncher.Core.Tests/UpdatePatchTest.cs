using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class UpdatePatchSelectionTest
{
    private const string ReleaseJson = """
    {"tag_name":"v1.3.1","name":"x","body":"","html_url":"https://example.com",
     "assets":[
      {"name":"muse-launcher-windows.zip","browser_download_url":"https://example.com/full.zip","size":74000000},
      {"name":"MuseLauncher-win-x64-patch-from-1.3.0-to-1.3.1.zip","browser_download_url":"https://example.com/p.zip","size":410000}]}
    """;

    [Fact]
    public void PatchFromCurrentVersion_Selected_WithFullFallback()
    {
        var info = AppUpdateHelper.ParseReleaseJson(ReleaseJson, "1.3.0");
        Assert.NotNull(info);
        Assert.Equal("MuseLauncher-win-x64-patch-from-1.3.0-to-1.3.1.zip", info!.AssetName);
        Assert.True(info.IsPatchAsset);
        Assert.True(info.HasFallback);
        Assert.Equal("muse-launcher-windows.zip", info.FallbackAssetName);
        Assert.Equal("https://example.com/full.zip", info.FallbackAssetUrl);

        var fallback = info.AsFallback();
        Assert.Equal("muse-launcher-windows.zip", fallback.AssetName);
        Assert.False(fallback.HasFallback);
    }

    [Fact]
    public void PatchFromDifferentBase_FallsBackToFullOnly()
    {
        var info = AppUpdateHelper.ParseReleaseJson(ReleaseJson, "1.2.9");
        Assert.NotNull(info);
        Assert.Equal("muse-launcher-windows.zip", info!.AssetName);
        Assert.False(info.HasFallback);
        Assert.False(info.IsPatchAsset);
    }

    [Fact]
    public void LegacyPatchName_OnlyWithinSameMajorMinor()
    {
        const string json = """
        {"tag_name":"v1.2.20","name":"x","body":"","html_url":"https://example.com",
         "assets":[
          {"name":"muse-launcher-windows.zip","browser_download_url":"https://example.com/full.zip","size":74000000},
          {"name":"MuseLauncher-win-x64-patch.zip","browser_download_url":"https://example.com/p.zip","size":410000}]}
        """;
        Assert.Equal("MuseLauncher-win-x64-patch.zip", AppUpdateHelper.ParseReleaseJson(json, "1.2.19")!.AssetName);
        Assert.Equal("muse-launcher-windows.zip", AppUpdateHelper.ParseReleaseJson(json, "1.1.9")!.AssetName);
        Assert.Equal("muse-launcher-windows.zip", AppUpdateHelper.ParseReleaseJson(json, "1.2.20")!.AssetName);
    }

    [Fact]
    public void SameVersionRemote_DoesNotOfferAnything()
    {
        var info = AppUpdateHelper.ParseReleaseJson(ReleaseJson, "1.3.1");
        Assert.NotNull(info);
        // 当前已是最新版：只回显元数据，增量包不适用（from 不是当前版本）
        Assert.Equal("muse-launcher-windows.zip", info!.AssetName);
        Assert.False(AppUpdateHelper.IsNewerVersion(info.VersionName, "1.3.1"));
    }

    [Theory]
    [InlineData("MuseLauncher-win-x64-patch-from-1.3.0-to-1.3.1.zip", "1.3.1", "1.3.0", true)]
    [InlineData("MuseLauncher-win-x64-patch-from-1.3.0-to-1.3.1.zip", "1.3.1", "1.3", true)]
    [InlineData("MuseLauncher-win-x64-patch-from-1.3.0-to-1.3.1.zip", "1.3.1", "1.2.9", false)]
    [InlineData("MuseLauncher-win-x64-patch.zip", "1.3.1", "1.3.0", true)]
    [InlineData("MuseLauncher-win-x64-patch.zip", "1.4.0", "1.3.0", false)]
    public void PatchAppliesTo_MatchesBaseVersion(string asset, string release, string current, bool expected)
        => Assert.Equal(expected, AppUpdateHelper.PatchAppliesTo(asset, release, current));

    [Theory]
    [InlineData("MuseLauncher-win-x64-patch-from-1.3.0-to-1.3.1.zip", "1.3.0")]
    [InlineData("muse-launcher-patch-from-2.0.0-to-2.0.1.zip", "2.0.0")]
    public void TryPatchBaseVersion_ReadsFromSegment(string asset, string expected)
    {
        Assert.True(AppUpdateHelper.TryPatchBaseVersion(asset, out var from));
        Assert.Equal(expected, from);
    }

    [Theory]
    [InlineData("MuseLauncher-win-x64-patch.zip")]
    [InlineData("from-1.3.0.zip")]
    public void TryPatchBaseVersion_NoMarker_ReturnsFalse(string asset)
        => Assert.False(AppUpdateHelper.TryPatchBaseVersion(asset, out _));
}

public class UpdatePatchManifestTest
{
    private const string Valid = """
    {"target_version":"1.3.1","base_version":"1.3.0","full":false,
     "deleted":["old.dll","sub/legacy.txt"],
     "files":[{"path":"MuseLauncher.dll","size":442368,"sha256":"abc"},
              {"path":"MuseLauncher.Core.dll","size":123,"sha256":"def"}]}
    """;

    [Fact]
    public void TryParse_ReadsManifest()
    {
        Assert.True(UpdatePatchManifest.TryParse(Valid, out var manifest));
        Assert.Equal("1.3.1", manifest.TargetVersion);
        Assert.Equal("1.3.0", manifest.BaseVersion);
        Assert.False(manifest.Full);
        Assert.Equal(2, manifest.Files.Count);
        Assert.Equal("MuseLauncher.dll", manifest.Files[0].Path);
        Assert.Equal(442368, manifest.Files[0].SizeBytes);
        Assert.Equal(new[] { "old.dll", "sub/legacy.txt" }, manifest.Deleted);
    }

    [Fact]
    public void TryParse_RejectsUnsafePaths()
    {
        const string json = """
        {"target_version":"1.3.1","base_version":"1.3.0",
         "deleted":["../evil.txt","C:/windows/system32/x.dll","/etc/passwd","good.txt"],
         "files":[{"path":"../../etc/passwd"}]}
        """;
        Assert.True(UpdatePatchManifest.TryParse(json, out var manifest));
        Assert.Equal(new[] { "good.txt" }, manifest.Deleted);
        Assert.Empty(manifest.Files);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/abs")]
    [InlineData("\\abs")]
    [InlineData("C:/x")]
    [InlineData("a/../b")]
    [InlineData("./a")]
    [InlineData("a//b")]
    public void IsSafeRelativePath_RejectsBadPaths(string path)
        => Assert.False(UpdatePatchManifest.IsSafeRelativePath(path));

    [Theory]
    [InlineData("MuseLauncher.exe")]
    [InlineData("runtimes/win-x64/native/WebView2Loader.dll")]
    [InlineData("sub/dir/file.json")]
    public void IsSafeRelativePath_AcceptsNormalPaths(string path)
        => Assert.True(UpdatePatchManifest.IsSafeRelativePath(path));

    [Fact]
    public void AppliesTo_RequiresMatchingBase()
    {
        Assert.True(UpdatePatchManifest.TryParse(Valid, out var manifest));
        Assert.True(manifest.AppliesTo("1.3.0"));
        Assert.False(manifest.AppliesTo("1.2.9"));
        Assert.False(manifest.AppliesTo(""));
    }

    [Fact]
    public void AppliesTo_LegacyManifestWithoutBase_IsPermissive()
    {
        const string json = """{"target_version":"1.3.1","files":[]}""";
        Assert.True(UpdatePatchManifest.TryParse(json, out var manifest));
        Assert.True(manifest.AppliesTo("1.0.0"));
    }

    [Fact]
    public void AppliesTo_FullManifest_NeverPatch()
    {
        const string json = """{"target_version":"1.3.1","base_version":"1.3.0","full":true}""";
        Assert.True(UpdatePatchManifest.TryParse(json, out var manifest));
        Assert.False(manifest.AppliesTo("1.3.0"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"base_version\":\"1.3.0\"}")]
    public void TryParse_RejectsInvalid(string json)
        => Assert.False(UpdatePatchManifest.TryParse(json, out _));
}

public class ReleasePackageInspectorTest
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "muse-pkg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Inspect_DeltaPackage_ReadsManifestAndRemovesIt()
    {
        var root = TempDir();
        try
        {
            var payload = Path.Combine(root, "payload");
            Directory.CreateDirectory(payload);
            File.WriteAllText(Path.Combine(payload, "MuseLauncher.dll"), "dll");
            File.WriteAllText(Path.Combine(payload, UpdatePatchManifest.FileName), """
            {"target_version":"1.3.1","base_version":"1.3.0","full":false,
             "deleted":["old.dll","sub/legacy.txt"],"files":[{"path":"MuseLauncher.dll","size":3,"sha256":"x"}]}
            """);

            var layout = ReleasePackageInspector.Inspect(payload, "MuseLauncher.exe", "v1.3.1");

            Assert.True(layout.IsPatch);
            Assert.Equal("1.3.1", layout.ManifestVersion);
            Assert.Equal(new[] { "old.dll", "sub/legacy.txt" }, layout.DeletedFiles);
            Assert.Equal(payload, layout.SourceDirectory);
            Assert.False(File.Exists(Path.Combine(payload, UpdatePatchManifest.FileName)));
            Assert.True(File.Exists(Path.Combine(payload, "MuseLauncher.dll")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Inspect_FullPackageWithoutExe_Throws()
    {
        var root = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(root, "MuseLauncher.dll"), "dll");
            Assert.Throws<InvalidOperationException>(() =>
                ReleasePackageInspector.Inspect(root, "MuseLauncher.exe", "v1.3.1"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Inspect_VersionMismatch_Throws()
    {
        var root = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(root, "MuseLauncher.exe"), "exe");
            File.WriteAllText(Path.Combine(root, UpdatePatchManifest.FileName), """
            {"target_version":"1.3.2","base_version":"1.3.1","full":false,"deleted":[],"files":[]}
            """);
            var error = Assert.Throws<InvalidDataException>(() =>
                ReleasePackageInspector.Inspect(root, "MuseLauncher.exe", "v1.3.1"));
            Assert.Contains("版本不匹配", error.Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Inspect_NestedExeDirectory_IsResolved()
    {
        var root = TempDir();
        try
        {
            var nested = Path.Combine(root, "release-win-x64");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "MuseLauncher.exe"), "exe");
            File.WriteAllText(Path.Combine(nested, "MuseLauncher.dll"), "dll");
            var layout = ReleasePackageInspector.Inspect(root, "MuseLauncher.exe", "v1.0.0");
            Assert.Equal(nested, layout.SourceDirectory);
            Assert.False(layout.IsPatch);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Inspect_FullManifest_TreatedAsFull()
    {
        var root = TempDir();
        try
        {
            File.WriteAllText(Path.Combine(root, "MuseLauncher.exe"), "exe");
            File.WriteAllText(Path.Combine(root, UpdatePatchManifest.FileName), """
            {"target_version":"1.3.1","base_version":null,"full":true,"deleted":[],"files":[]}
            """);
            var layout = ReleasePackageInspector.Inspect(root, "MuseLauncher.exe", "1.3.1");
            Assert.False(layout.IsPatch);
            Assert.Empty(layout.DeletedFiles);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
