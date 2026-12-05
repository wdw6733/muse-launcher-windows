using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>双地址代理：旧单代理迁移归类、模式选择、Auto 探测回落、JSON 往返。</summary>
public class ProxyDualAddressTest
{
    [Theory]
    [InlineData("http://192.168.124.250:57881", true)]
    [InlineData("http://10.0.0.8:8080", true)]
    [InlineData("http://172.16.0.9:8080", true)]
    [InlineData("http://172.31.255.1:8080", true)]
    [InlineData("127.0.0.1:7897", true)]
    [InlineData("http://172.32.0.1:8080", false)]
    [InlineData("http://129.146.44.145:57881", false)]
    [InlineData("socks5://proxy.example.com:1080", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsHomeAddress_ClassifiesByHost(string? address, bool expected)
        => Assert.Equal(expected, ProxyResolver.IsHomeAddress(address));

    [Fact]
    public void ClassifyLegacy_PrivateGoesHome_PublicGoesOutside()
    {
        Assert.Equal(("http://192.168.1.2:8080", ""), ProxyResolver.ClassifyLegacy("http://192.168.1.2:8080"));
        Assert.Equal(("", "http://8.8.8.8:8080"), ProxyResolver.ClassifyLegacy("http://8.8.8.8:8080"));
        Assert.Equal(("", ""), ProxyResolver.ClassifyLegacy(""));
        Assert.Equal(("", ""), ProxyResolver.ClassifyLegacy(null));
    }

    [Fact]
    public void Codec_LegacySingleProxy_MigratesByHost()
    {
        var home = AccountJsonCodec.FromJsonOrNull(
            "[{\"id\":1,\"name\":\"a\",\"proxy\":\"http://192.168.124.250:57881\"}]")![0];
        Assert.Equal("http://192.168.124.250:57881", home.ProxyHome);
        Assert.Equal("", home.ProxyOutside);
        Assert.Equal(ProxyMode.Auto, home.ProxyMode);
        // 旧字段镜像仍可读，旧版本/归档不丢代理。
        Assert.Equal("http://192.168.124.250:57881", home.Proxy);

        var outside = AccountJsonCodec.FromJsonOrNull(
            "[{\"id\":1,\"name\":\"a\",\"proxy\":\"http://user:pass@129.146.44.145:57881\"}]")![0];
        Assert.Equal("", outside.ProxyHome);
        Assert.Equal("http://user:pass@129.146.44.145:57881", outside.ProxyOutside);
    }

    [Fact]
    public void Codec_DualAddress_RoundTrips()
    {
        var account = new Account(3, "dual")
        {
            ProxyHome = "http://192.168.124.250:57881",
            ProxyOutside = "socks5://user:pass@proxy.example.com:1080",
            ProxyMode = ProxyMode.Outside,
            Proxy = "http://192.168.124.250:57881",
        };
        var back = AccountJsonCodec.FromJsonOrNull(AccountJsonCodec.ToJson(new[] { account }))![0];
        Assert.Equal(account.ProxyHome, back.ProxyHome);
        Assert.Equal(account.ProxyOutside, back.ProxyOutside);
        Assert.Equal(ProxyMode.Outside, back.ProxyMode);
        Assert.Equal(account.ProxyHome, back.Proxy); // 镜像 = 家里优先
    }

    [Fact]
    public void Codec_NewFormatEmptySlots_DoNotRemigrate()
    {
        // 新格式显式保存了空槽位（用户清空双地址）时，不能被旧 proxy 镜像复活。
        var json = "[{\"id\":1,\"name\":\"a\",\"proxy\":\"http://192.168.1.2:8080\","
            + "\"proxyHome\":\"\",\"proxyOutside\":\"\",\"proxyMode\":\"auto\"}]";
        var account = AccountJsonCodec.FromJsonOrNull(json)![0];
        Assert.Equal("", account.ProxyHome);
        Assert.Equal("", account.ProxyOutside);
    }

    private static Account Dual(ProxyMode mode, string home = "http://192.168.1.2:8080",
        string outside = "http://8.8.8.8:8080")
        => new(1, "a") { ProxyHome = home, ProxyOutside = outside, ProxyMode = mode };

    [Fact]
    public void ResolveStatic_HonorsModeAndFallbacks()
    {
        Assert.Equal(new ResolvedProxy("http://192.168.1.2:8080", ProxySource.Home),
            ProxyResolver.ResolveStatic(Dual(ProxyMode.Home)));
        Assert.Equal(new ResolvedProxy("http://8.8.8.8:8080", ProxySource.Outside),
            ProxyResolver.ResolveStatic(Dual(ProxyMode.Outside)));
        // 选定槽位为空时回落到另一个槽位，而不是直连。
        Assert.Equal(new ResolvedProxy("http://8.8.8.8:8080", ProxySource.Outside),
            ProxyResolver.ResolveStatic(Dual(ProxyMode.Home, home: "")));
        Assert.Equal(new ResolvedProxy("", ProxySource.None),
            ProxyResolver.ResolveStatic(new Account(1, "a")));
    }

    [Fact]
    public void ResolveStatic_LegacyOnlyAccount_Classifies()
    {
        var legacy = new Account(1, "a") { Proxy = "http://192.168.1.2:8080" };
        Assert.Equal(new ResolvedProxy("http://192.168.1.2:8080", ProxySource.Home),
            ProxyResolver.ResolveStatic(legacy));
    }

    [Fact]
    public async Task ResolveAsync_Auto_UsesHomeWhenProbePasses()
    {
        var resolved = await ProxyResolver.ResolveAsync(Dual(ProxyMode.Auto),
            default, (_, _) => Task.FromResult(true));
        Assert.Equal(new ResolvedProxy("http://192.168.1.2:8080", ProxySource.Home), resolved);
    }

    [Fact]
    public async Task ResolveAsync_Auto_FallsBackToOutsideWhenProbeFails()
    {
        var resolved = await ProxyResolver.ResolveAsync(Dual(ProxyMode.Auto),
            default, (_, _) => Task.FromResult(false));
        Assert.Equal(new ResolvedProxy("http://8.8.8.8:8080", ProxySource.Outside), resolved);
    }

    [Fact]
    public async Task ResolveAsync_Auto_ProbeExceptionFallsBack()
    {
        var resolved = await ProxyResolver.ResolveAsync(Dual(ProxyMode.Auto),
            default, (_, _) => throw new IOException("down"));
        Assert.Equal(ProxySource.Outside, resolved.Source);
    }

    [Fact]
    public async Task ResolveAsync_Auto_NoHomeConfigured_SkipsProbe()
    {
        var probed = false;
        var resolved = await ProxyResolver.ResolveAsync(Dual(ProxyMode.Auto, home: ""),
            default, (_, _) => { probed = true; return Task.FromResult(true); });
        Assert.False(probed);
        Assert.Equal(new ResolvedProxy("http://8.8.8.8:8080", ProxySource.Outside), resolved);
    }

    [Fact]
    public async Task ResolveAsync_NonAutoMode_NeverProbes()
    {
        var resolved = await ProxyResolver.ResolveAsync(Dual(ProxyMode.Outside),
            default, (_, _) => throw new InvalidOperationException("must not probe"));
        Assert.Equal(ProxySource.Outside, resolved.Source);
    }

    [Fact]
    public void Store_DualAddress_PersistsAcrossReload()
    {
        var path = Path.Combine(Path.GetTempPath(), "muse-dual-" + Guid.NewGuid().ToString("N"), "accounts.json");
        try
        {
            var store = new AccountsStore(new FileKeyValueStore(path));
            var account = store.AddDefault();
            var draft = account.Clone();
            draft.ProxyHome = "http://192.168.124.250:57881";
            draft.ProxyOutside = "http://129.146.44.145:57881";
            draft.ProxyMode = ProxyMode.Auto;
            draft.Proxy = draft.ProxyHome;
            store.Update(draft);

            var reloaded = new AccountsStore(new FileKeyValueStore(path)).FindById(account.Id)!;
            Assert.Equal(draft.ProxyHome, reloaded.ProxyHome);
            Assert.Equal(draft.ProxyOutside, reloaded.ProxyOutside);
            Assert.Equal(ProxyMode.Auto, reloaded.ProxyMode);

            // 新账号继承完整双地址配置。
            var inherited = new AccountsStore(new FileKeyValueStore(path)).AddInheriting(reloaded);
            Assert.Equal(draft.ProxyHome, inherited.ProxyHome);
            Assert.Equal(draft.ProxyOutside, inherited.ProxyOutside);
            Assert.Equal(draft.ProxyMode, inherited.ProxyMode);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { }
        }
    }
}
