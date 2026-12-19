using System.Text.Json;

namespace MuseLauncher.Core.Orchestration;

public enum ApprovalDecision
{
    Allow = 0,
    Deny = 1,
    Escalate = 2,
}

/// <summary>一次需要裁决的动作（页面确认弹窗、工具调用、命令）。</summary>
public sealed record ApprovalRequest(
    string Action,
    string? Path = null,
    string? Command = null,
    string? Account = null,
    string? Capability = null,
    string? Detail = null);

/// <summary>裁决结果 + 命中的规则（便于审计和排查「为什么被自动放行/升级」）。</summary>
public readonly record struct ApprovalVerdict(ApprovalDecision Decision, int RuleIndex, string RuleAction, string RuleDecision);

public sealed record ApprovalRule(
    string Action,
    string Decision,
    string? PathPrefix = null,
    string? CommandRegex = null,
    string? AccountPattern = null,
    string? CapabilityPattern = null,
    string? DetailRegex = null);

/// <summary>
/// 审批代理：把「每条都要人点」收敛成规则表裁决。命中 Allow 自动放行，命中 Deny 直接拒绝，
/// 其余升级到统一审批队列等一次批量处理。规则表可落盘覆盖（policy.json）。
/// 能力白名单同样在这里：任务信封声明的 capability 必须被白名单前缀覆盖。
/// </summary>
public sealed class OrchestrationPolicy
{
    public const string DefaultCapability = "chat";
    public const string DefaultCapabilitySend = "chat.send";
    public const string DefaultCapabilityRead = "chat.read";

    private readonly List<ApprovalRule> rules;
    private readonly List<string> allowedCapabilities;

    public OrchestrationPolicy(IEnumerable<ApprovalRule>? rules = null, IEnumerable<string>? allowedCapabilities = null,
        bool requireSignature = true)
    {
        this.rules = rules?.ToList() ?? new List<ApprovalRule>();
        this.allowedCapabilities = (allowedCapabilities ?? DefaultCapabilities()).ToList();
        RequireSignature = requireSignature;
    }

    public bool RequireSignature { get; }

    public IReadOnlyList<ApprovalRule> Rules => rules;
    public IReadOnlyList<string> AllowedCapabilities => allowedCapabilities;

    public static IReadOnlyList<string> DefaultCapabilities() => new[]
    {
        DefaultCapability, DefaultCapabilitySend, DefaultCapabilityRead,
    };

    public static OrchestrationPolicy CreateDefault() => new(DefaultRules(), DefaultCapabilities());

    /// <summary>默认规则：只读型动作放行；破坏性/外发动作升级；其余升级。</summary>
    public static IReadOnlyList<ApprovalRule> DefaultRules() => new[]
    {
        new ApprovalRule("chat.send", nameof(ApprovalDecision.Allow)),
        new ApprovalRule("chat.inject", nameof(ApprovalDecision.Allow)),
        new ApprovalRule("dialog.confirm", nameof(ApprovalDecision.Allow)),
        new ApprovalRule("approval.click", nameof(ApprovalDecision.Allow)),
        new ApprovalRule("file.read", nameof(ApprovalDecision.Allow), PathPrefix: "/work/"),
        new ApprovalRule("file.write", nameof(ApprovalDecision.Allow), PathPrefix: "/work/scratch/"),
        new ApprovalRule("file.write", nameof(ApprovalDecision.Escalate)),
        new ApprovalRule("shell", nameof(ApprovalDecision.Escalate)),
        new ApprovalRule("shell.destructive", nameof(ApprovalDecision.Deny), CommandRegex: @"(?i)\b(rm\s+-rf|mkfs|dd\s+if=|format\s+[a-z]:)"),
        new ApprovalRule("network.fetch", nameof(ApprovalDecision.Escalate)),
    };

    /// <summary>能力白名单：capability 逐项都必须被某个白名单前缀覆盖。</summary>
    public bool CapabilityAllowed(string? capability)
    {
        if (string.IsNullOrWhiteSpace(capability)) return false;
        var cap = capability.Trim();
        foreach (var allowed in allowedCapabilities)
        {
            if (string.IsNullOrEmpty(allowed)) continue;
            if (cap.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public bool AllCapabilitiesAllowed(IEnumerable<string> capabilities)
    {
        var any = false;
        foreach (var cap in capabilities)
        {
            any = true;
            if (!CapabilityAllowed(cap)) return false;
        }
        return any;
    }

    public IEnumerable<string> RejectedCapabilities(IEnumerable<string> capabilities)
        => capabilities.Where(cap => !CapabilityAllowed(cap));

    public ApprovalDecision Decide(ApprovalRequest request) => Evaluate(request).Decision;

    /// <summary>首条命中规则生效；返回索引与动作，未命中返回 escalate/OOB。</summary>
    public ApprovalVerdict Evaluate(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (!Matches(rule, request)) continue;
            var decision = rule.Decision.ToLowerInvariant() switch
            {
                "allow" => ApprovalDecision.Allow,
                "deny" => ApprovalDecision.Deny,
                _ => ApprovalDecision.Escalate,
            };
            return new ApprovalVerdict(decision, i, rule.Action, rule.Decision.ToLowerInvariant());
        }
        return new ApprovalVerdict(ApprovalDecision.Escalate, -1, "", "");
    }

    private static bool Matches(ApprovalRule rule, ApprovalRequest request)
    {
        if (!WildcardMatch(rule.Action, request.Action)) return false;
        if (!string.IsNullOrEmpty(rule.PathPrefix))
        {
            if (string.IsNullOrEmpty(request.Path)) return false;
            if (!request.Path.Replace('\\', '/').StartsWith(rule.PathPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (!string.IsNullOrEmpty(rule.CommandRegex))
        {
            if (string.IsNullOrEmpty(request.Command)) return false;
            try
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(request.Command, rule.CommandRegex,
                        System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(200)))
                    return false;
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
            catch (ArgumentException) { return false; }
        }
        if (!string.IsNullOrEmpty(rule.AccountPattern))
        {
            if (string.IsNullOrEmpty(request.Account)) return false;
            if (!WildcardMatch(rule.AccountPattern, request.Account)) return false;
        }
        if (!string.IsNullOrEmpty(rule.CapabilityPattern))
        {
            if (string.IsNullOrEmpty(request.Capability)) return false;
            if (!WildcardMatch(rule.CapabilityPattern, request.Capability)) return false;
        }
        if (!string.IsNullOrEmpty(rule.DetailRegex))
        {
            if (string.IsNullOrEmpty(request.Detail)) return false;
            try
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(request.Detail, rule.DetailRegex,
                        System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(200)))
                    return false;
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
            catch (ArgumentException) { return false; }
        }
        return true;
    }

    private static bool WildcardMatch(string pattern, string value)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        if (pattern == "*") return true;
        if (pattern.IndexOf('*') < 0) return string.Equals(pattern, value, StringComparison.OrdinalIgnoreCase);
        var prefix = pattern[..pattern.IndexOf('*')];
        var suffix = pattern[(pattern.LastIndexOf('*') + 1)..];
        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && value.Length >= prefix.Length + suffix.Length;
    }

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("require_signature", RequireSignature);
            writer.WriteStartArray("allowed_capabilities");
            foreach (var cap in allowedCapabilities) writer.WriteStringValue(cap);
            writer.WriteEndArray();
            writer.WriteStartArray("rules");
            foreach (var rule in rules)
            {
                writer.WriteStartObject();
                writer.WriteString("action", rule.Action);
                writer.WriteString("decision", rule.Decision);
                if (!string.IsNullOrEmpty(rule.PathPrefix)) writer.WriteString("path_prefix", rule.PathPrefix);
                if (!string.IsNullOrEmpty(rule.CommandRegex)) writer.WriteString("command_regex", rule.CommandRegex);
                if (!string.IsNullOrEmpty(rule.AccountPattern)) writer.WriteString("account", rule.AccountPattern);
                if (!string.IsNullOrEmpty(rule.CapabilityPattern)) writer.WriteString("capability", rule.CapabilityPattern);
                if (!string.IsNullOrEmpty(rule.DetailRegex)) writer.WriteString("detail_regex", rule.DetailRegex);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>从 policy.json 读取；解析失败回退默认策略（不因配置错误停摆）。</summary>
    public static OrchestrationPolicy LoadOrDefault(string? policyPath)
    {
        if (string.IsNullOrWhiteSpace(policyPath) || !File.Exists(policyPath)) return CreateDefault();
        try
        {
            var json = File.ReadAllText(policyPath);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return CreateDefault();

            var requireSignature = true;
            if (root.TryGetProperty("require_signature", out var signatureNode)
                && signatureNode.ValueKind is JsonValueKind.True or JsonValueKind.False)
                requireSignature = signatureNode.GetBoolean();

            var caps = new List<string>();
            if (root.TryGetProperty("allowed_capabilities", out var capsNode) && capsNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in capsNode.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var cap = (item.GetString() ?? "").Trim();
                    if (cap.Length > 0 && cap.Length <= 128) caps.Add(cap);
                }
            }

            var parsedRules = new List<ApprovalRule>();
            if (root.TryGetProperty("rules", out var rulesNode) && rulesNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rulesNode.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var action = Text(item, "action");
                    var decision = Text(item, "decision");
                    if (string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(decision)) continue;
                    var normalized = decision.Trim().ToLowerInvariant();
                    if (normalized is not ("allow" or "deny" or "escalate")) continue;
                    parsedRules.Add(new ApprovalRule(action.Trim(), normalized,
                        Text(item, "path_prefix"), Text(item, "command_regex"),
                        Text(item, "account"), Text(item, "capability"), Text(item, "detail_regex")));
                }
            }

            if (parsedRules.Count == 0) parsedRules.AddRange(DefaultRules());
            if (caps.Count == 0) caps.AddRange(DefaultCapabilities());
            return new OrchestrationPolicy(parsedRules, caps, requireSignature);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return CreateDefault();
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString() : null;
}