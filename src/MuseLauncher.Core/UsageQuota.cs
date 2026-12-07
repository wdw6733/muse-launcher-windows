using System.Globalization;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// 一个账号的额度快照（来自 muse.ai 设置 → 用量页的可见文案解析）：
/// WeeklyUsedPct = 周额度已用百分比；TopupUsedPct = 永久额度（附加 tokens，不过期）已用百分比；
/// TopupLeftLabel = 页面原文的剩余额度文案（如 "1B tokens left" / "剩余 30B tokens"），仅供悬停提示展示；
/// Plan = 套餐名（Free / Power / Maximum）。任一字段拿不到即为 null，界面显示占位，绝不臆测数字。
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
/// - 解析是启发式的：按标签行（每周/weekly、额外/additional tokens 等）就近找百分比，
///   中英（简/繁）文案都覆盖；页面改版时只改本类的关键词表。找不到就返回 false，保留旧值/占位。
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
        "weekly limit", "weekly usage", "weekly allowance", "weekly quota", "weekly",
        "每周额度", "每周用量", "每周限额", "每週額度", "每週用量", "每週限額",
        "周额度", "周用量", "周限额", "本周额度", "本周用量", "本週額度", "本週用量",
    };

    private static readonly string[] TopupKeywords =
    {
        "additional tokens", "extra tokens", "bonus tokens", "additional allowance",
        "extra allowance", "additional quota", "extra quota", "top-up", "topup", "top up",
        "额外额度", "额外令牌", "額外額度", "額外令牌", "附加额度", "附加令牌",
        "加购额度", "加購額度", "永久额度", "永久額度", "额外", "附加", "加购",
    };

    private static readonly string[] PlanLabelKeywords =
        { "current plan", "your plan", "当前套餐", "目前套餐", "当前计划", "目前計劃", "套餐", "plan" };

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
        @"[\(（]\s*([^()（）]{0,60}?(?:tokens?\s*(?:left|remaining)|remaining\s*tokens?|剩余|剩餘|还剩|還剩)[^()（）]{0,60}?)\s*[\)）]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TopupLeftBare = new(
        @"(\d[\d,.]*\s*[BMK]?\s*tokens?\s*(?:left|remaining)|remaining\s*\d[\d,.]*\s*[BMK]?\s*tokens?|(?:剩余|剩餘|还剩|還剩)\s*\d[\d,.]*\s*[BMK]?(?:\s*tokens?)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

        var weekly = FindPercentNearLabel(lines, WeeklyKeywords, out _);
        var topup = FindPercentNearLabel(lines, TopupKeywords, out var topupLine);
        var left = topup != null && topupLine >= 0 ? FindTopupLeftLabel(lines, topupLine) : null;
        var plan = FindPlan(lines);
        if (weekly == null && topup == null && plan == null) return false;
        snapshot = new UsageQuotaSnapshot(weekly, topup, left, plan, fetchedAt);
        return true;
    }

    /// <summary>在每个标签行及其后 2 行内找第一个百分比；标签行下标经 labelLine 返回（供剩余额度文案定位）。</summary>
    private static double? FindPercentNearLabel(string[] lines, string[] keywords, out int labelLine)
    {
        labelLine = -1;
        for (var i = 0; i < lines.Length; i++)
        {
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
