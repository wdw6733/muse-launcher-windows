using System.Globalization;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// 一个账号的额度快照（来自 muse.ai 设置 → 用量页的可见文案解析）：
/// WeeklyUsedPct = 周额度已用百分比；TopupUsedPct = 永久额度（附加 tokens，不过期）已用百分比；
/// TopupLeftLabel = 页面原文的剩余额度文案（如 "1B tokens left" / "剩余 30B tokens"），仅供悬停提示展示；
/// Plan = 页面套餐名（如 Free / 免费）。任一字段拿不到即为 null，界面显示占位，绝不臆测数字。
/// </summary>
public sealed record UsageQuotaSnapshot(
    double? WeeklyUsedPct,
    double? TopupUsedPct,
    string? TopupLeftLabel,
    string? Plan,
    DateTimeOffset FetchedAt);

/// <summary>进度条颜色分档：正常（蓝）/ ≥80% 警告（橙）/ ≥95% 危险（红）/ 无数据。</summary>
public enum UsageBand { Unknown, Normal, Warn, Danger }

/// <summary>
/// 额度数据来源调查结论（2026-12-06）：
/// - muse.ai 没有公开的用量 JSON 接口；现有的两个第三方实现（muse2api 浏览器驱动、useapi.net）
///   都是在真实浏览器会话里打开「设置 → 用量」页读渲染后的文案，字段即 plan / weekly_used_pct /
///   weekly_reset / extra_used_pct / extra_left，30 分钟缓存。本类与之对齐：解析用量页 innerText。
/// - 周额度按周重置；附加 tokens（Topup）永不过期，即用户口径的「永久额度」，页面文案形如
///   "0% used (1B tokens left)"（useapi.net 文档记录的 muse.ai 原文格式）。
/// - 解析优先按实测区块：Usage/用量/使用量 起、Language/语言/語言 止；
///   Additional tokens/额外令牌 之前第一个 used/已使用百分比为周额度，其后第一个为永久额度。
///   无区块时才退回标签就近解析。找不到就返回 false，保留旧值/占位。
/// </summary>
public static class UsageQuota
{
    /// <summary>成功刷新间隔：与 muse2api 的 quota 缓存一致，30 分钟内不重复读取。</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);

    /// <summary>失败重试间隔：页面/网络短暂异常不应把额度锁死半小时，3 分钟后即可补读。</summary>
    public static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(3);

    public const double WarnThreshold = 80;
    public const double DangerThreshold = 95;

    private static readonly string[] WeeklyKeywords =
    {
        "weekly usage allowance", "weekly limit", "weekly usage", "weekly allowance",
        "weekly quota", "weekly",
        "每周额度", "每周用量", "每周限额", "每週額度", "每週用量", "每週限額",
        "周额度", "周用量", "周限额", "每周上限", "每週上限", "周上限", "本周额度", "本周用量", "本週額度", "本週用量",
        "本周", "本週", "每周", "每週",
    };

    // 通用 allowance 只能作兜底：additional/extra allowance 是永久额度，不能抢先当周额度。
    private static readonly string[] GenericAllowanceKeywords =
        { "usage allowance", "allowance", "使用额度", "使用額度" };

    private static readonly string[] ResetKeywords =
        { "resets", "reset", "重置", "重設" };

    private static readonly string[] TopupKeywords =
    {
        "additional tokens", "extra tokens", "bonus tokens", "additional allowance",
        "extra allowance", "bonus allowance", "additional quota", "extra quota",
        "additional credits", "extra credits", "bonus credits", "remaining credits",
        "credit balance", "credits balance", "token balance", "tokens balance",
        "top-up", "topup", "top up",
        "额外额度", "额外令牌", "額外額度", "額外令牌", "附加额度", "附加令牌",
        "加购额度", "加購額度", "永久额度", "永久額度", "永久 tokens",
        "额外 tokens", "額外 tokens", "附加 tokens", "额外", "附加", "加购",
    };

    // credits / 剩余 tokens 只在行首作标签时兜底，避免把周额度行括号里的
    // "(1B tokens left)" 误认成永久额度标签并抢走周百分比。
    private static readonly Regex TopupFallbackLabel = new(
        @"^\s*(?:credits?|剩余\s*tokens?|剩餘\s*tokens?|还剩\s*tokens?|還剩\s*tokens?)(?:\s|:|：|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] PlanLabelKeywords =
    {
        "current plan", "your plan", "subscription plan", "当前套餐", "目前套餐",
        "当前计划", "目前計劃", "订阅套餐", "訂閱套餐", "套餐", "plan",
    };

    private static readonly string[] KnownPlans = { "Free", "Power", "Maximum" };

    // 「已用 37%」/「37% used」两种语序都认；最后才退到裸百分比。
    private static readonly Regex PercentAfterWord = new(
        @"(?:used|usage|已用|使用率|使用)\s*[:：]?\s*(\d{1,3}(?:\.\d+)?)\s*%",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PercentBeforeWord = new(
        @"(\d{1,3}(?:\.\d+)?)\s*%\s*(?:used|usage|已用|使用率|使用)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RemainingPercentAfterWord = new(
        @"(?:remaining|left|剩余|剩餘|还剩|還剩)\s*[:：]?\s*(\d{1,3}(?:\.\d+)?)\s*%",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RemainingPercentBeforeWord = new(
        @"(\d{1,3}(?:\.\d+)?)\s*%\s*(?:remaining|left|剩余|剩餘|还剩|還剩)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BarePercent = new(
        @"(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled);
    private static readonly Regex TopupLeftParen = new(
        @"[\(（]\s*([^()（）]{0,60}?(?:(?:tokens?|credits?)\s*(?:left|remaining)|remaining\s*(?:tokens?|credits?)|剩余|剩餘|还剩|還剩)[^()（）]{0,60}?)\s*[\)）]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TopupLeftBare = new(
        @"(\d[\d,.]*\s*[BMK]?\s*(?:tokens?|credits?)\s*(?:left|remaining)|remaining\s*\d[\d,.]*\s*[BMK]?\s*(?:tokens?|credits?)|(?:剩余|剩餘|还剩|還剩)\s*\d[\d,.]*\s*[BMK]?(?:\s*(?:tokens?|credits?))?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UsageSectionStart = new(
        @"^(?:Usage|用量|使用量)\s*[:：]?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UsageSectionEnd = new(
        @"^(?:Language|语言|語言)(?:\s*[:：].*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AdditionalTokensDivider = new(
        @"^(?:Additional tokens|额外令牌|額外令牌)\s*[:：]?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EnglishPlanLine = new(
        @"^([A-Za-z][A-Za-z0-9_-]*)\s+plan$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ChinesePlanLine = new(
        @"^(.{1,12}?)(?:计划|計劃)$",
        RegexOptions.Compiled);

    public static double ClampPercent(double value)
        => double.IsNaN(value) || double.IsInfinity(value)
            ? 0
            : Math.Min(100, Math.Max(0, value));

    public static UsageBand BandOf(double? usedPct) => usedPct is not { } pct
        ? UsageBand.Unknown
        : pct >= DangerThreshold ? UsageBand.Danger
        : pct >= WarnThreshold ? UsageBand.Warn
        : UsageBand.Normal;

    /// <summary>
    /// 从用量页的可见文本（innerText）解析额度快照。周/永久两个百分比与套餐全都没识别到时返回 false。
    /// </summary>
    public static bool TryParsePageText(string? text, DateTimeOffset fetchedAt, out UsageQuotaSnapshot snapshot)
    {
        snapshot = new UsageQuotaSnapshot(null, null, null, null, fetchedAt);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var lines = text.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        if (lines.Length == 0) return false;

        if (TryParseUsageSection(lines, fetchedAt, out snapshot)) return true;

        var weekly = FindWeeklyPercent(lines);
        var topup = FindPercentNearLabel(lines, TopupKeywords, out var topupLine,
            line => WeeklyKeywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase))
                && !line.Contains("additional", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("extra", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("bonus", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("额外", StringComparison.Ordinal)
                && !line.Contains("附加", StringComparison.Ordinal)
                && !line.Contains("永久", StringComparison.Ordinal));
        if (topup == null)
            topup = FindPercentNearMatchingLabel(lines, TopupFallbackLabel, out topupLine);
        var left = topup != null && topupLine >= 0 ? FindTopupLeftLabel(lines, topupLine) : null;
        var plan = FindPlan(lines);
        if (weekly == null && topup == null && plan == null) return false;
        snapshot = new UsageQuotaSnapshot(weekly, topup, left, plan, fetchedAt);
        return true;
    }

    /// <summary>
    /// 实测 Settings &gt; General 区块解析：Usage/用量/使用量 起、Language/语言/語言 止；
    /// Additional tokens/额外令牌 为分界，之前第一个 used/已使用百分比是周额度，之后第一个是永久额度。
    /// 区块存在时以区块为准，避免 Language 之后或对话框外文本的百分比串入。
    /// </summary>
    private static bool TryParseUsageSection(
        string[] lines, DateTimeOffset fetchedAt, out UsageQuotaSnapshot snapshot)
    {
        snapshot = new UsageQuotaSnapshot(null, null, null, null, fetchedAt);
        var start = Array.FindIndex(lines, line => UsageSectionStart.IsMatch(line));
        if (start < 0) return false;
        var end = lines.Length;
        for (var i = start + 1; i < lines.Length; i++)
        {
            if (UsageSectionEnd.IsMatch(lines[i])) { end = i; break; }
        }
        var section = lines[start..end];
        var divider = Array.FindIndex(section, line => AdditionalTokensDivider.IsMatch(line));

        double? weekly = null;
        double? topup = null;
        for (var i = 0; i < section.Length; i++)
        {
            if (ExtractUsedPercent(section[i]) is not { } pct) continue;
            if (divider < 0 || i < divider)
            {
                weekly ??= pct;
            }
            else if (i > divider)
            {
                topup ??= pct;
            }
            if (weekly != null && (divider < 0 || topup != null)) break;
        }
        weekly ??= FindWeeklyPercent(section);
        var topupLine = divider >= 0 ? start + divider : -1;
        if (topup == null)
        {
            topup = FindPercentNearLabel(section, TopupKeywords, out var sectionTopupLine);
            if (topup != null) topupLine = start + sectionTopupLine;
        }
        if (topup == null)
        {
            topup = FindPercentNearMatchingLabel(section, TopupFallbackLabel, out var sectionTopupLine);
            if (topup != null) topupLine = start + sectionTopupLine;
        }
        var left = topup != null && topupLine >= 0 ? FindTopupLeftLabel(lines, topupLine) : null;
        var plan = FindSectionPlan(section) ?? FindPlan(lines);
        if (weekly == null && topup == null && plan == null) return false;
        snapshot = new UsageQuotaSnapshot(weekly, topup, left, plan, fetchedAt);
        return true;
    }

    private static double? ExtractUsedPercent(string line)
    {
        foreach (var regex in new[] { PercentAfterWord, PercentBeforeWord })
        {
            var match = regex.Match(line);
            if (match.Success
                && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return ClampPercent(value);
        }
        return null;
    }

    private static string? FindSectionPlan(string[] section)
    {
        foreach (var line in section)
        {
            var english = EnglishPlanLine.Match(line);
            if (english.Success)
            {
                var name = english.Groups[1].Value;
                if (!name.Equals("Current", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("Your", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("Subscription", StringComparison.OrdinalIgnoreCase))
                    return name;
            }
            var chinese = ChinesePlanLine.Match(line);
            if (chinese.Success)
            {
                var name = chinese.Groups[1].Value.Trim();
                if (name is not ("当前" or "目前" or "订阅" or "訂閱"))
                    return name;
            }
        }
        return null;
    }

    private static double? FindWeeklyPercent(string[] lines)
    {
        var specific = FindPercentNearLabel(lines, WeeklyKeywords, out _,
            line => TopupKeywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase))
                && !WeeklyKeywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase)));
        if (specific != null) return specific;

        var generic = FindPercentNearLabel(lines, GenericAllowanceKeywords, out _,
            line => TopupKeywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase)));
        if (generic != null) return generic;

        // 无 weekly 标签时，reset/resets/重置 附近的百分比通常就是周额度；
        // 仍要求 reset 上下文，避免普通聊天页的裸百分比被误报。
        for (var i = 0; i < lines.Length; i++)
        {
            if (!ResetKeywords.Any(k => lines[i].Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
            for (var j = Math.Max(0, i - 2); j < Math.Min(lines.Length, i + 3); j++)
            {
                if (TopupKeywords.Any(k => lines[j].Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
                if (j > 0 && TopupKeywords.Any(k => lines[j - 1].Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
                if (ExtractPercent(lines[j]) is { } pct) return pct;
            }
        }
        return null;
    }

    private static double? FindPercentNearMatchingLabel(string[] lines, Regex label, out int labelLine)
    {
        labelLine = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!label.IsMatch(lines[i])) continue;
            if (WeeklyKeywords.Any(k => lines[i].Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
            for (var j = i; j < Math.Min(lines.Length, i + 3); j++)
            {
                if (ExtractPercent(lines[j]) is { } pct)
                {
                    labelLine = i;
                    return pct;
                }
            }
        }
        return null;
    }

    /// <summary>在每个标签行及其后 2 行内找第一个百分比；标签行下标经 labelLine 返回（供剩余额度文案定位）。</summary>
    private static double? FindPercentNearLabel(
        string[] lines, string[] keywords, out int labelLine, Func<string, bool>? skipLine = null)
    {
        labelLine = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (skipLine?.Invoke(lines[i]) == true) continue;
            if (!keywords.Any(k => lines[i].Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
            for (var j = i; j < Math.Min(lines.Length, i + 3); j++)
            {
                if (ExtractPercent(lines[j]) is { } pct)
                {
                    labelLine = i;
                    return pct;
                }
            }
        }
        return null;
    }

    private static double? ExtractPercent(string line)
    {
        foreach (var regex in new[] { PercentAfterWord, PercentBeforeWord })
        {
            var match = regex.Match(line);
            if (match.Success
                && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return ClampPercent(value);
        }
        // 「剩余 88% / 88% remaining」是剩余比例，界面展示的是已用比例，需换算。
        foreach (var regex in new[] { RemainingPercentAfterWord, RemainingPercentBeforeWord })
        {
            var match = regex.Match(line);
            if (match.Success
                && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var remaining))
                return ClampPercent(100 - ClampPercent(remaining));
        }
        var bare = BarePercent.Match(line);
        if (bare.Success
            && double.TryParse(bare.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bareValue))
            return ClampPercent(bareValue);
        return null;
    }

    private static string? FindTopupLeftLabel(string[] lines, int labelLine)
    {
        for (var j = labelLine; j < Math.Min(lines.Length, labelLine + 3); j++)
        {
            var paren = TopupLeftParen.Match(lines[j]);
            if (paren.Success) return paren.Groups[1].Value.Trim();
            var bare = TopupLeftBare.Match(lines[j]);
            if (bare.Success) return bare.Groups[1].Value.Trim();
        }
        return null;
    }

    private static string? FindPlan(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (!PlanLabelKeywords.Any(k => lines[i].Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
            var sameLine = KnownPlans.FirstOrDefault(p =>
                lines[i].Contains(p, StringComparison.OrdinalIgnoreCase));
            if (sameLine != null) return sameLine;
            if (i + 1 < lines.Length && MatchKnownPlan(lines[i + 1]) is { } next) return next;
        }
        foreach (var line in lines)
        {
            if (MatchKnownPlan(line) is { } standalone) return standalone;
        }
        return null;
    }

    private static string? MatchKnownPlan(string line)
        => KnownPlans.FirstOrDefault(p => string.Equals(line, p, StringComparison.OrdinalIgnoreCase));
}
