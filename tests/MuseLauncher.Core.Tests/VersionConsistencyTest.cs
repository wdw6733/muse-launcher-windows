using System.Text.RegularExpressions;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// 版本字段一致性护栏：v1.2.29 那次事故就是 &lt;Version&gt; 改了、
/// &lt;InformationalVersion&gt; 没改，客户端一直自报 1.2.28，于是永远提示「发现新版本 1.2.29」，
/// 点了更新装完还是 1.2.28 —— 表现为「检测不到更新 / 更新无效」。
/// 这里把四个字段锁在一起，手滑改漏一个就直接挂测试。
/// </summary>
public class VersionConsistencyTest
{
    private static readonly string[] Fields =
    {
        "Version", "AssemblyVersion", "FileVersion", "InformationalVersion",
    };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 10 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MuseLauncher.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录（MuseLauncher.sln）");
    }

    private static string ReadField(string csproj, string field)
    {
        var match = Regex.Match(csproj, "<" + field + @">([^<]+)</" + field + ">");
        Assert.True(match.Success, csproj + " 缺少 <" + field + ">");
        return match.Groups[1].Value.Trim();
    }

    private static int[] NumericPrefix(string version, int count = 3)
    {
        var cleaned = version.Split('+')[0].Split('-')[0];
        var parts = cleaned.Split('.');
        var result = new int[count];
        for (var i = 0; i < count; i++)
            result[i] = i < parts.Length && int.TryParse(parts[i], out var value) ? value : 0;
        return result;
    }

    [Fact]
    public void LauncherVersionFields_AreSynchronized()
    {
        var csprojPath = Path.Combine(FindRepoRoot(), "src", "MuseLauncher", "MuseLauncher.csproj");
        var csproj = File.ReadAllText(csprojPath);

        var version = ReadField(csproj, "Version");
        var info = AppUpdateHelper.NormalizeVersion(ReadField(csproj, "InformationalVersion"));
        var assembly = ReadField(csproj, "AssemblyVersion");
        var file = ReadField(csproj, "FileVersion");

        // 1) 客户端自报版本（InformationalVersion）必须等于发布版本（Version），否则更新会死循环。
        Assert.Equal(AppUpdateHelper.NormalizeVersion(version), info);

        // 2) 程序集/文件版本的前三段必须与发布版本一致（最后一段允许归零）。
        Assert.Equal(NumericPrefix(version), NumericPrefix(assembly));
        Assert.Equal(NumericPrefix(version), NumericPrefix(file));
    }

    [Fact]
    public void CoreVersionFields_AreSynchronized()
    {
        var csprojPath = Path.Combine(FindRepoRoot(), "src", "MuseLauncher.Core", "MuseLauncher.Core.csproj");
        var csproj = File.ReadAllText(csprojPath);
        var launcherCsproj = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "MuseLauncher", "MuseLauncher.csproj"));

        var version = ReadField(csproj, "Version");
        var info = AppUpdateHelper.NormalizeVersion(ReadField(csproj, "InformationalVersion"));
        Assert.Equal(AppUpdateHelper.NormalizeVersion(version), info);

        // 两个工程的发布版本也应同步，避免 Core 单独漂移。
        Assert.Equal(AppUpdateHelper.NormalizeVersion(ReadField(launcherCsproj, "Version")),
            AppUpdateHelper.NormalizeVersion(version));
    }

    [Fact]
    public void AllVersionFields_AreParsable()
    {
        var csproj = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "MuseLauncher", "MuseLauncher.csproj"));
        foreach (var field in Fields)
        {
            var value = ReadField(csproj, field);
            Assert.Matches(@"^\d+(\.\d+){1,3}(-[0-9A-Za-z.\-]+)?$", value);
        }
    }
}