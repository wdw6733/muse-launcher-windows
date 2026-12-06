using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// 全局代理检测探针的纯逻辑测试：trace 解析、未配置/无效地址短路、生效来源推导。
/// 真实网络路径（桥接 + trace/generate_204）在沙箱里跑不了，只测不依赖网络的部分。
/// </summary>
public class ProxyHealthProbeTest
{
    [Fact]
    public void ParseTrace_FullBody()
    {
        var body = "fl=123\nh=www.cloudflare.com\nip=203.0.113.7\nts=1700000000.0\nvisit_scheme=https\nloc=US\ntls=TLSv1.3\n";
        var (ip, location) = ProxyHealthProbe.ParseTrace(body);
        Assert.Equal("203.0.113.7", ip);
        Assert.Equal("US", location);
    }

    [Fact]
    public void ParseTrace_MissingFieldsAndGarbage()
    {
        var (ip, location) = ProxyHealthProbe.ParseTrace("fl=1\nloc=JP\n");
        Assert.Equal("", ip);
        Assert.Equal("JP", location);
        Assert.Equal(("", ""), ProxyHealthProbe.ParseTrace(""));
        Assert.Equal(("", ""), ProxyHealthProbe.ParseTrace(null));
        Assert.Equal(("", ""), ProxyHealthProbe.ParseTrace("no separators here"));
    }

    [Fact]
    public async Task Probe_EmptyAddress_NotConfigured()
    {
        Assert.Equal(ProxyHealthStatus.NotConfigured, (await ProxyHealthProbe.ProbeAsync("")).Status);
        Assert.Equal(ProxyHealthStatus.NotConfigured, (await ProxyHealthProbe.ProbeAsync("   ")).Status);
        Assert.Equal(ProxyHealthStatus.NotConfigured, (await ProxyHealthProbe.ProbeAsync(null)).Status);
    }

    [Fact]
    public async Task Probe_InvalidAddress_FailsAsInvalid()
    {
        var result = await ProxyHealthProbe.ProbeAsync("http://bad address with spaces:1");
        Assert.Equal(ProxyHealthStatus.Failed, result.Status);
        Assert.Equal(ProxyHealthFailure.InvalidAddress, result.Failure);
    }

    private static ProxyHealthResult Ok() => new(ProxyHealthStatus.Ok, 10, "", "", ProxyHealthFailure.None, 200);
    private static ProxyHealthResult Failed() => new(ProxyHealthStatus.Failed, 10, "", "", ProxyHealthFailure.Unreachable, 0);
    private static ProxyHealthResult None() => ProxyHealthResult.NotConfigured;

    [Theory]
    // 固定模式：按槽位选，槽位为空落到另一槽（与 ResolveStatic 一致，不看探测成败）。
    [InlineData(ProxyMode.Home, "ok", "ok", ProxySource.Home)]
    [InlineData(ProxyMode.Home, "failed", "ok", ProxySource.Home)]
    [InlineData(ProxyMode.Home, "none", "ok", ProxySource.Outside)]
    [InlineData(ProxyMode.Home, "none", "none", ProxySource.None)]
    [InlineData(ProxyMode.Outside, "ok", "ok", ProxySource.Outside)]
    [InlineData(ProxyMode.Outside, "ok", "failed", ProxySource.Outside)]
    [InlineData(ProxyMode.Outside, "ok", "none", ProxySource.Home)]
    // Auto：家里探通优先；家里不通/未配时外面已配置就用外面；都没有则直连。
    [InlineData(ProxyMode.Auto, "ok", "ok", ProxySource.Home)]
    [InlineData(ProxyMode.Auto, "ok", "none", ProxySource.Home)]
    [InlineData(ProxyMode.Auto, "failed", "ok", ProxySource.Outside)]
    [InlineData(ProxyMode.Auto, "failed", "failed", ProxySource.Outside)]
    [InlineData(ProxyMode.Auto, "failed", "none", ProxySource.None)]
    [InlineData(ProxyMode.Auto, "none", "ok", ProxySource.Outside)]
    [InlineData(ProxyMode.Auto, "none", "none", ProxySource.None)]
    public void EffectiveSource_Matrix(ProxyMode mode, string home, string outside, ProxySource expected)
    {
        ProxyHealthResult Pick(string state) => state switch
        {
            "ok" => Ok(),
            "failed" => Failed(),
            _ => None(),
        };
        Assert.Equal(expected, ProxyHealthProbe.EffectiveSource(mode, Pick(home), Pick(outside)));
    }
}
