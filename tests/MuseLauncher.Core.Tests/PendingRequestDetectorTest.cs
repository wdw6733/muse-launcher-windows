using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

/// <summary>
/// 待确认请求检测器：结果解析（WebView2 字符串剥壳、去重、截断）、稳定键比对、
/// 点击脚本生成与 JS 字符串转义。DOM 检测脚本本身只能在实机页面验证，这里只测可分离逻辑。
/// </summary>
public class PendingRequestDetectorTest
{
    private const string PayloadJson =
        "{\"v\":1,\"requests\":[" +
        "{\"id\":\"q0\",\"question\":\"要把这条回复发给 ww 吗？\",\"options\":[" +
        "{\"id\":\"q0o0\",\"text\":\"发送\"},{\"id\":\"q0o1\",\"text\":\"不发送\"}]}," +
        "{\"id\":\"q1\",\"question\":\"需要你确认\",\"options\":[{\"id\":\"q1o0\",\"text\":\"允许\"},{\"id\":\"q1o1\",\"text\":\"拒绝\"}]}" +
        "]}";

    /// <summary>模拟 WebView2 ExecuteScriptAsync 对字符串结果的 JSON 包装。</summary>
    private static string WrapAsScriptResult(string json)
        => System.Text.Json.JsonSerializer.Serialize(json);

    [Fact]
    public void Parse_WrappedJsonString_ReturnsRequests()
    {
        Assert.True(PendingRequestDetector.TryParseDetectResult(WrapAsScriptResult(PayloadJson), out var requests));
        Assert.Equal(2, requests.Count);
        Assert.Equal("要把这条回复发给 ww 吗？", requests[0].Question);
        Assert.Equal(2, requests[0].Options.Count);
        Assert.Equal("发送", requests[0].Options[0].Text);
        Assert.Equal("q0o1", requests[0].Options[1].Id);
    }

    [Fact]
    public void Parse_RawJsonObject_ReturnsRequests()
    {
        Assert.True(PendingRequestDetector.TryParseDetectResult(PayloadJson, out var requests));
        Assert.Single(requests.Where(r => r.Question == "需要你确认"));
    }

    [Fact]
    public void Parse_EmptyRequests_ReturnsTrueWithEmptyList()
    {
        Assert.True(PendingRequestDetector.TryParseDetectResult(
            WrapAsScriptResult("{\"v\":1,\"requests\":[]}"), out var requests));
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("not json at all")]
    [InlineData("{\"v\":1}")]
    [InlineData("[1,2,3]")]
    public void Parse_Unusable_ReturnsFalse(string? raw)
    {
        Assert.False(PendingRequestDetector.TryParseDetectResult(raw, out var requests));
        Assert.Empty(requests);
    }

    [Fact]
    public void Parse_SkipsRequestsWithoutOptions_AndDedupesIdentical()
    {
        const string json = "{\"v\":1,\"requests\":[" +
            "{\"id\":\"q0\",\"question\":\"无选项\",\"options\":[]}," +
            "{\"id\":\"q1\",\"question\":\"同一个问题\",\"options\":[{\"id\":\"a\",\"text\":\"好\"}]}," +
            "{\"id\":\"q2\",\"question\":\"同一个问题\",\"options\":[{\"id\":\"b\",\"text\":\"好\"}]}" +
            "]}";
        Assert.True(PendingRequestDetector.TryParseDetectResult(json, out var requests));
        Assert.Single(requests);
        Assert.Equal("同一个问题", requests[0].Question);
    }

    [Fact]
    public void Parse_DedupesOptionTexts_AndNormalizesWhitespace()
    {
        const string json = "{\"v\":1,\"requests\":[{\"id\":\"q0\",\"question\":\"  问题\\n  文本 \"," +
            "\"options\":[{\"id\":\"a\",\"text\":\" 允  许 \"},{\"id\":\"b\",\"text\":\"允  许\"}]}]}";
        Assert.True(PendingRequestDetector.TryParseDetectResult(json, out var requests));
        var request = Assert.Single(requests);
        Assert.Equal("问题 文本", request.Question);
        Assert.Single(request.Options);
        Assert.Equal("允 许", request.Options[0].Text);
    }

    [Fact]
    public void Parse_CapsLongTexts()
    {
        var longQuestion = new string('问', PendingRequestDetector.MaxQuestionLength + 50);
        var longOption = new string('选', PendingRequestDetector.MaxOptionLength + 50);
        var json = "{\"v\":1,\"requests\":[{\"id\":\"q0\",\"question\":\"" + longQuestion +
            "\",\"options\":[{\"id\":\"a\",\"text\":\"" + longOption + "\"}]}]}";
        Assert.True(PendingRequestDetector.TryParseDetectResult(json, out var requests));
        var request = Assert.Single(requests);
        Assert.Equal(PendingRequestDetector.MaxQuestionLength, request.Question.Length);
        Assert.Equal(PendingRequestDetector.MaxOptionLength, request.Options[0].Text.Length);
    }

    [Fact]
    public void StableKey_SameContentSameKey_OptionChangeDiffers()
    {
        var a = new PendingRequest("q0", "发吗？", new[] { new PendingRequestOption("x", "发送"), new PendingRequestOption("y", "不发送") });
        var b = new PendingRequest("q9", "发吗？", new[] { new PendingRequestOption("m", "发送"), new PendingRequestOption("n", "不发送") });
        var c = new PendingRequest("q0", "发吗？", new[] { new PendingRequestOption("x", "发送") });
        // DOM 标记 Id 不同不影响稳定键；选项集合变化必须变键。
        Assert.Equal(a.StableKey, b.StableKey);
        Assert.NotEqual(a.StableKey, c.StableKey);
    }

    [Fact]
    public void SetsEqual_IgnoresDomIds_ButNotContent()
    {
        var left = new[] { new PendingRequest("q0", "问题", new[] { new PendingRequestOption("q0o0", "好") }) };
        var same = new[] { new PendingRequest("q3", "问题", new[] { new PendingRequestOption("zz", "好") }) };
        var different = new[] { new PendingRequest("q0", "问题", new[] { new PendingRequestOption("q0o0", "不好") }) };
        Assert.True(PendingRequestDetector.SetsEqual(left, same));
        Assert.False(PendingRequestDetector.SetsEqual(left, different));
        Assert.True(PendingRequestDetector.SetsEqual(null, Array.Empty<PendingRequest>()));
        Assert.False(PendingRequestDetector.SetsEqual(left, null));
    }

    [Fact]
    public void ClickScript_TargetsMarkedElement_AndEmbedsExpectedText()
    {
        var script = PendingRequestDetector.BuildClickScript("q1", "q1o0", "允许");
        Assert.Contains("[data-muse-pending-opt=\"q1o0\"]", script);
        Assert.Contains("'q1'", script);
        Assert.Contains("允许", script);
        Assert.Contains("el.click()", script);
        Assert.Contains("'clicked'", script);
        Assert.Contains("'stale'", script);
    }

    [Theory]
    [InlineData("clicked", true)]
    [InlineData("stale", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void ParseClickResult_OnlyClickedIsTrue(string? marker, bool expected)
    {
        var raw = marker == null ? null : WrapAsScriptResult(marker);
        Assert.Equal(expected, PendingRequestDetector.ParseClickResult(raw));
    }

    [Fact]
    public void EscapeJsStringLiteral_EscapesQuotesBackslashAndNewlines()
    {
        Assert.Equal("a\\'b", PendingRequestDetector.EscapeJsStringLiteral("a'b"));
        Assert.Equal("a\\\\b", PendingRequestDetector.EscapeJsStringLiteral("a\\b"));
        Assert.Equal("a\\nb", PendingRequestDetector.EscapeJsStringLiteral("a\nb"));
        Assert.Equal("", PendingRequestDetector.EscapeJsStringLiteral(null));
    }

    [Fact]
    public void ClickScript_EscapesHostileOptionText()
    {
        var script = PendingRequestDetector.BuildClickScript("q0", "q0o0", "it's \\ tricky");
        Assert.Contains("it\\'s \\\\ tricky", script);
    }

    [Fact]
    public void DetectScript_EmbedsConfiguredSelectors()
    {
        var script = PendingRequestDetector.BuildDetectScript();
        // A 档审批卡选择器与 TaskProbeHelper 在用的依据保持同一组 aria-label 关键词。
        Assert.Contains("批准请求", script);
        Assert.Contains("审批请求", script);
        Assert.Contains("approval request", script);
        Assert.Contains("需要审核", script);
        Assert.Contains("data-muse-pending-req", script);
        Assert.Contains("data-muse-pending-opt", script);
    }

    [Fact]
    public void NormalizeText_CollapsesAllWhitespace()
    {
        Assert.Equal("a b c", PendingRequestDetector.NormalizeText("  a \t b\n\nc  "));
        Assert.Equal("", PendingRequestDetector.NormalizeText(null));
        Assert.Equal("", PendingRequestDetector.NormalizeText("   "));
    }
}
