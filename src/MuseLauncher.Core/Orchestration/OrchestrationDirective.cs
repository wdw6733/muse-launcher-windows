using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core.Orchestration;

public enum DirectiveOutcome
{
    None = 0,
    Result = 1,
    Blocked = 2,
}

public sealed record DirectiveParseResult(DirectiveOutcome Outcome, string Body, string Summary, bool Ok);

/// <summary>
/// 任务文本装配与结果解析：
/// - Compose：把信封渲染成 Muse 聊天框能直接吃下的指令（含委托协议与结构化结果要求）
/// - Parse：从助手回复里抽出 [PMO-RESULT] / [PMO-BLOCKED] 段
/// 这层决定「工人会不会把它当成自己的任务」：协议写进正文，不依赖任何跨会话权限。
/// </summary>
public static class OrchestrationDirective
{
    public const string ResultOpen = "[PMO-RESULT]";
    public const string ResultClose = "[/PMO-RESULT]";
    public const string BlockedOpen = "[PMO-BLOCKED]";
    public const string BlockedClose = "[/PMO-BLOCKED]";
    public const int MaxRenderedChars = 24000;

    public static string Compose(TaskEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var sb = new StringBuilder(1024);
        sb.Append("[PMO-TASK ").Append(envelope.TaskId).Append("]\n");
        sb.Append("from: ").Append(envelope.From);
        if (!string.IsNullOrEmpty(envelope.Parent)) sb.Append(" | parent: ").Append(envelope.Parent);
        sb.Append('\n');
        if (envelope.Capability.Count > 0)
            sb.Append("capability: ").Append(string.Join(", ", envelope.Capability)).Append('\n');
        sb.Append("budget: ").Append(envelope.Budget.MaxSeconds).Append("s / ")
            .Append(envelope.Budget.MaxTokens).Append(" tokens / ")
            .Append(envelope.Budget.MaxCalls).Append(" calls\n");
        if (envelope.DeadlineUnixMs > 0)
        {
            sb.Append("deadline: ")
                .Append(DateTimeOffset.FromUnixTimeMilliseconds(envelope.DeadlineUnixMs)
                    .ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))
                .Append('\n');
        }
        sb.Append("---\n");
        sb.Append(envelope.Intent.Trim()).Append('\n');
        if (envelope.Inputs.Count > 0)
        {
            sb.Append("--- inputs ---\n");
            foreach (var pair in envelope.Inputs.OrderBy(p => p.Key, StringComparer.Ordinal))
                sb.Append("- ").Append(pair.Key).Append(": ").Append(pair.Value).Append('\n');
        }
        sb.Append("---\n");
        sb.Append("执行约定：\n");
        sb.Append("1. 只处理上面这一个任务，不要追问“你想让我做什么”，直接开始。\n");
        sb.Append("2. 需要外部信息时用你已有的能力取，取不到就在结果里写明缺什么，不要编造。\n");
        sb.Append("3. 不要弹选项卡、不要反问确认：日常选择按上面任务意图直接选最符合的一项执行，"
            + "并在结果里说明选了什么；只有删数据、付款、对外发布、明文密码这类红线才停下来受阻。\n");
        sb.Append("4. 完成或需要人工介入时，用下面两种块之一整段输出，块内只放 JSON，不要加代码围栏：\n");
        sb.Append("   成功：").Append(ResultOpen)
            .Append("{\"ok\":true,\"summary\":\"一句话结论\",\"artifacts\":[\"产出物或落地位置\"],\"notes\":\"可选\"}")
            .Append(ResultClose).Append('\n');
        sb.Append("   受阻：").Append(BlockedOpen)
            .Append("{\"reason\":\"卡在哪\",\"need\":\"需要人或授权确认什么\"}")
            .Append(BlockedClose).Append('\n');
        var rendered = sb.ToString();
        return rendered.Length <= MaxRenderedChars ? rendered : rendered[..MaxRenderedChars];
    }

    /// <summary>从助手文本里解析结果块；同一段里出现多次时以最后一次为准。</summary>
    public static DirectiveParseResult Parse(string? assistantText)
    {
        if (string.IsNullOrWhiteSpace(assistantText)) return new DirectiveParseResult(DirectiveOutcome.None, "", "", false);
        var text = assistantText.Replace("\r\n", "\n");

        var blocked = LastBlock(text, BlockedOpen, BlockedClose);
        var result = LastBlock(text, ResultOpen, ResultClose);
        if (blocked.Index >= result.Index && blocked.Index >= 0)
            return new DirectiveParseResult(DirectiveOutcome.Blocked, blocked.Body, Summarize(blocked.Body, "reason"), true);
        if (result.Index >= 0)
            return new DirectiveParseResult(DirectiveOutcome.Result, result.Body, Summarize(result.Body, "summary"),
                ReadOk(result.Body));
        return new DirectiveParseResult(DirectiveOutcome.None, text.Trim(), "", false);
    }

    /// <summary>宽松解析：结果块允许被写成 "[/PMO-RESULT]" 或缺失闭合标记（取到文本末尾）。
    /// 跳过指令正文里的示例块（占位 summary），否则从页面尾部文本回收时会把示例误判成真结果。</summary>
    private static (int Index, string Body) LastBlock(string text, string open, string close)
    {
        var searchFrom = text.Length;
        while (searchFrom > 0)
        {
            var openIndex = text.LastIndexOf(open, searchFrom - 1, StringComparison.Ordinal);
            if (openIndex < 0) return (-1, "");
            var bodyStart = openIndex + open.Length;
            var closeIndex = text.IndexOf(close, bodyStart, StringComparison.Ordinal);
            var body = (closeIndex < 0 ? text[bodyStart..] : text[bodyStart..closeIndex]).Trim();
            if (!IsExampleBody(body)) return (openIndex, body);
            searchFrom = openIndex;
        }
        return (-1, "");
    }

    private static bool IsExampleBody(string body)
        => body.Contains("一句话结论", StringComparison.Ordinal)
           || body.Contains("产出物或落地位置", StringComparison.Ordinal)
           || body.Contains("卡在哪", StringComparison.Ordinal)
           || body.Contains("需要人或授权确认什么", StringComparison.Ordinal);

    private static bool ReadOk(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("ok", out var ok)) return true;
            return ok.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => bool.TryParse(ok.GetString(), out var parsed) && parsed,
                _ => true,
            };
        }
        catch (JsonException) { return false; }
    }

    private static string Summarize(string body, string preferredField)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty(preferredField, out var field)
                    && field.ValueKind == JsonValueKind.String)
                    return Clip(field.GetString() ?? "", 240);
                foreach (var name in new[] { "summary", "reason", "need", "notes" })
                {
                    if (doc.RootElement.TryGetProperty(name, out var fallback)
                        && fallback.ValueKind == JsonValueKind.String)
                        return Clip(fallback.GetString() ?? "", 240);
                }
            }
        }
        catch (JsonException) { }
        return Clip(body.Replace('\n', ' ').Trim(), 240);
    }

    private static string Clip(string raw, int max) => raw.Length <= max ? raw : raw[..max];
}