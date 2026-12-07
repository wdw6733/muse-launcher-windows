using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// 额度解析/分档/缓存节流：夹具按 muse.ai 用量页的已证实文案格式建模
/// （英文 "0% used (1B tokens left)" 为 useapi.net 文档记录的原文；中文按同版式推演，
/// 解析器对语序与简繁都宽容）。DOM 读取脚本本身只能在实机登录页验证，这里只测可分离逻辑。
/// </summary>
public class UsageQuotaTest
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.FromHours(8));

    private const string EnPage = """
        Settings
        Usage
        Current plan
        Power
        Weekly allowance
        37% used
        Resets on Dec 13, 2026
        Additional tokens
        0% used (1B tokens left)
        """;

    private const string ZhPage = """
        设置
        用量
        当前套餐
        Power
        每周额度
        已用 37%
        将于 2026年12月13日 重置
        额外令牌
        已用 12%（剩余 30B tokens）
        """;

    [Fact]
    public void Parse_EnglishPage_ReturnsWeeklyTopupLeftAndPlan()
    {
        Assert.True(UsageQuota.TryParsePageText(EnPage, Now, out var snap));
        Assert.Equal(37, snap.WeeklyUsedPct);
        Assert.Equal(0, snap.TopupUsedPct);
        Assert.Equal("1B tokens left", snap.TopupLeftLabel);
        Assert.Equal("Power", snap.Plan);
        Assert.Equal(Now, snap.FetchedAt);
    }

    [Fact]
    public void Parse_ChinesePage_ReturnsWeeklyTopupLeftAndPlan()
    {
        Assert.True(UsageQuota.TryParsePageText(ZhPage, Now, out var snap));
        Assert.Equal(37, snap.WeeklyUsedPct);
        Assert.Equal(12, snap.TopupUsedPct);
        Assert.Equal("剩余 30B tokens", snap.TopupLeftLabel);
        Assert.Equal("Power", snap.Plan);
    }

    [Fact]
    public void Parse_PercentBeforeWordOrder_IsAccepted()
    {
        var text = "Weekly allowance\n37% 已用\nAdditional tokens\n5% used";
        Assert.True(UsageQuota.TryParsePageText(text, Now, out var snap));
        Assert.Equal(37, snap.WeeklyUsedPct);
        Assert.Equal(5, snap.TopupUsedPct);
    }

    [Fact]
    public void Parse_SameLineLabelAndPercent_IsAccepted()
    {
        var text = "每周额度：已用 64%\n额外额度：已用 3%（剩余 1B tokens）";
        Assert.True(UsageQuota.TryParsePageText(text, Now, out var snap));
        Assert.Equal(64, snap.WeeklyUsedPct);
        Assert.Equal(3, snap.TopupUsedPct);
        Assert.Equal("剩余 1B tokens", snap.TopupLeftLabel);
    }

    [Fact]
    public void Parse_UsageAndLimitsRemainingWording_ConvertsToUsedPercent()
    {
        var text = "Settings\nUsage & limits\nCurrent plan: Maximum\nWeekly limit\n63% remaining\nExtra tokens\n88% remaining (2B tokens remaining)";
        Assert.True(UsageQuota.TryParsePageText(text, Now, out var snap));
        Assert.Equal(37, snap.WeeklyUsedPct);
        Assert.Equal(12, snap.TopupUsedPct);
        Assert.Equal("2B tokens remaining", snap.TopupLeftLabel);
        Assert.Equal("Maximum", snap.Plan);
    }

    [Fact]
    public void Parse_ChineseQuotaAndPermanentWording_IsAccepted()
    {
        var text = "设置\n额度\n当前套餐：Power\n每周限额\n剩余 75%\n永久额度\n剩余 90%（还剩 5B tokens）";
        Assert.True(UsageQuota.TryParsePageText(text, Now, out var snap));
        Assert.Equal(25, snap.WeeklyUsedPct);
        Assert.Equal(10, snap.TopupUsedPct);
        Assert.Equal("还剩 5B tokens", snap.TopupLeftLabel);
        Assert.Equal("Power", snap.Plan);
    }

    [Fact]
    public void Parse_WeeklyOnlyPage_ReturnsTrueWithTopupMissing()
    {
        var text = "Usage\nWeekly allowance\n8% used\nResets soon";
        Assert.True(UsageQuota.TryParsePageText(text, Now, out var snap));
        Assert.Equal(8, snap.WeeklyUsedPct);
        Assert.Null(snap.TopupUsedPct);
        Assert.Null(snap.TopupLeftLabel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n  \n")]
    [InlineData("Hello world, 50% off today")]
    [InlineData("Settings\nGeneral\nLanguage\nTheme")]
    public void Parse_UnusableText_ReturnsFalse(string? text)
    {
        Assert.False(UsageQuota.TryParsePageText(text, Now, out var snap));
        Assert.Null(snap.WeeklyUsedPct);
        Assert.Null(snap.TopupUsedPct);
    }

    [Fact]
    public void Parse_PercentAbove100_IsClamped()
    {
        var text = "Weekly allowance\n137% used";
        Assert.True(UsageQuota.TryParsePageText(text, Now, out var snap));
        Assert.Equal(100, snap.WeeklyUsedPct);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(55.5, 55.5)]
    [InlineData(100, 100)]
    [InlineData(250, 100)]
    public void ClampPercent_BoundsValues(double input, double expected)
        => Assert.Equal(expected, UsageQuota.ClampPercent(input));

    [Fact]
    public void ClampPercent_NaNAndInfinity_BecomeZero()
    {
        Assert.Equal(0, UsageQuota.ClampPercent(double.NaN));
        Assert.Equal(0, UsageQuota.ClampPercent(double.PositiveInfinity));
    }

    [Theory]
    [InlineData(null, UsageBand.Unknown)]
    [InlineData(0d, UsageBand.Normal)]
    [InlineData(79.9, UsageBand.Normal)]
    [InlineData(80d, UsageBand.Warn)]
    [InlineData(94.9, UsageBand.Warn)]
    [InlineData(95d, UsageBand.Danger)]
    [InlineData(100d, UsageBand.Danger)]
    public void BandOf_FollowsThresholds(double? pct, UsageBand expected)
        => Assert.Equal(expected, UsageQuota.BandOf(pct));

    [Fact]
    public void Cache_NeverAttempted_ShouldRefresh()
    {
        var cache = new UsageQuotaCache();
        Assert.True(cache.ShouldRefresh(1, Now));
        Assert.Null(cache.Get(1));
    }

    [Fact]
    public void Cache_Success_ThrottlesForThirtyMinutes_ThenStale()
    {
        var cache = new UsageQuotaCache();
        var snap = new UsageQuotaSnapshot(10, 20, null, "Power", Now);
        cache.RecordSuccess(7, snap);
        Assert.Equal(snap, cache.Get(7));
        Assert.False(cache.ShouldRefresh(7, Now.AddMinutes(29)));
        Assert.True(cache.ShouldRefresh(7, Now.AddMinutes(30)));
        Assert.True(cache.ShouldRefresh(7, Now.AddHours(3)));
    }

    [Fact]
    public void Cache_Failure_KeepsOldSnapshot_AndThrottles()
    {
        var cache = new UsageQuotaCache();
        var snap = new UsageQuotaSnapshot(10, null, null, null, Now);
        cache.RecordSuccess(3, snap);
        cache.RecordFailure(3, Now.AddMinutes(40));
        Assert.Equal(snap, cache.Get(3));
        Assert.False(cache.ShouldRefresh(3, Now.AddMinutes(42)));
        Assert.True(cache.ShouldRefresh(3, Now.AddMinutes(43)));
    }

    [Fact]
    public void Cache_FailureWithoutSnapshot_StaysEmptyButThrottled()
    {
        var cache = new UsageQuotaCache();
        cache.RecordFailure(9, Now);
        Assert.Null(cache.Get(9));
        Assert.False(cache.ShouldRefresh(9, Now.AddMinutes(2)));
        Assert.True(cache.ShouldRefresh(9, Now.AddMinutes(3)));
    }

    [Fact]
    public void Cache_Remove_ClearsEntry()
    {
        var cache = new UsageQuotaCache();
        cache.RecordSuccess(5, new UsageQuotaSnapshot(1, 2, null, null, Now));
        cache.Remove(5);
        Assert.Null(cache.Get(5));
        Assert.True(cache.ShouldRefresh(5, Now));
    }

    private static string WrapAsScriptResult(string json)
        => System.Text.Json.JsonSerializer.Serialize(json);

    [Fact]
    public void ProbeStep_Ready_ReturnsText()
    {
        var raw = WrapAsScriptResult("{\"v\":1,\"state\":\"ready\",\"text\":\"Weekly allowance\\n37% used\"}");
        Assert.True(UsageQuotaProbe.TryParseStepResult(raw, out var step));
        Assert.Equal(UsageProbeState.Ready, step.State);
        Assert.Equal("Weekly allowance\n37% used", step.Text);
    }

    [Theory]
    [InlineData("{\"v\":1,\"state\":\"clicked-settings\"}", UsageProbeState.ClickedSettings)]
    [InlineData("{\"v\":1,\"state\":\"clicked-usage\"}", UsageProbeState.ClickedUsage)]
    [InlineData("{\"v\":1,\"state\":\"waiting\"}", UsageProbeState.Waiting)]
    public void ProbeStep_KnownStates_Parse(string json, UsageProbeState expected)
    {
        Assert.True(UsageQuotaProbe.TryParseStepResult(WrapAsScriptResult(json), out var step));
        Assert.Equal(expected, step.State);
        Assert.Null(step.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("{\"v\":1}")]
    [InlineData("{\"v\":1,\"state\":\"bogus\"}")]
    [InlineData("{\"v\":1,\"state\":\"ready\"}")]
    [InlineData("{\"v\":1,\"state\":\"ready\",\"text\":\"  \"}")]
    public void ProbeStep_Unusable_ReturnsFalse(string? raw)
    {
        Assert.False(UsageQuotaProbe.TryParseStepResult(raw, out var step));
        Assert.Equal(UsageProbeState.Unknown, step.State);
    }

    [Fact]
    public void ProbeScript_ContainsKeyHooks()
    {
        var script = UsageQuotaProbe.BuildStepScript();
        Assert.Contains("role=\"dialog\"", script);
        Assert.Contains("clicked-usage", script);
        Assert.Contains("clicked-settings", script);
        Assert.Contains("JSON.stringify", script);
        Assert.Contains("usage & limits", script);
        Assert.Contains("usage and limits", script);
        Assert.Contains("额度", script);
        Assert.Contains("account settings", script);
        Assert.Contains("RE_DANGER", script);
        Assert.Contains("dialog-no-usage-entry", script);
        Assert.Contains("no-settings-entry", script);
    }

    [Fact]
    public void ProbeStep_WaitingDetail_IsPreservedForDiagnostics()
    {
        var raw = WrapAsScriptResult("{\"v\":1,\"state\":\"waiting\",\"detail\":\"no-settings-entry\"}");
        Assert.True(UsageQuotaProbe.TryParseStepResult(raw, out var step));
        Assert.Equal(UsageProbeState.Waiting, step.State);
        Assert.Equal("no-settings-entry", step.Detail);
    }
}
