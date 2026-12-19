namespace MuseLauncher.Core.Orchestration;

/// <summary>
/// 编排运行计数：派单/完成/失败/阻塞、审批自动放行与升级、规则命中分布、被限速拦下的次数。
/// 只做内存计数（重启清零），用于 /v1/stats 观测「自动化到底省了多少手动确认」。
/// </summary>
public sealed class OrchestrationStats
{
    private readonly object gate = new();
    private readonly Dictionary<string, int> ruleHits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> blockedReasons = new(StringComparer.Ordinal);

    private long dispatched;
    private long completed;
    private long failed;
    private long blocked;
    private long rejected;
    private long approvalAuto;
    private long approvalDenied;
    private long approvalEscalated;
    private long approvalClicked;
    private long throttled;
    private long tokenBudgetStops;

    public void RecordDispatch() { lock (gate) dispatched++; }
    public void RecordCompleted() { lock (gate) completed++; }
    public void RecordFailed() { lock (gate) failed++; }
    public void RecordRejected() { lock (gate) rejected++; }
    public void RecordThrottled() { lock (gate) throttled++; }
    public void RecordTokenStop() { lock (gate) tokenBudgetStops++; }

    public void RecordBlocked(string? reason)
    {
        lock (gate)
        {
            blocked++;
            var key = string.IsNullOrEmpty(reason) ? "unknown" : reason.Split(':')[0];
            blockedReasons[key] = blockedReasons.GetValueOrDefault(key) + 1;
        }
    }

    public void RecordApprovalAuto() { lock (gate) approvalAuto++; }
    public void RecordApprovalDenied() { lock (gate) approvalDenied++; }
    public void RecordApprovalEscalated() { lock (gate) approvalEscalated++; }
    public void RecordApprovalClicks(int clicks) { lock (gate) approvalClicked += Math.Max(clicks, 0); }

    public void RecordVerdict(ApprovalVerdict verdict)
    {
        lock (gate)
        {
            var key = verdict.RuleIndex < 0
                ? "escalate:*"
                : verdict.RuleDecision + ":" + verdict.RuleAction + "#" + verdict.RuleIndex;
            ruleHits[key] = ruleHits.GetValueOrDefault(key) + 1;
        }
    }

    public Dictionary<string, object?> Snapshot()
    {
        lock (gate)
        {
            var total = approvalAuto + approvalDenied + approvalEscalated;
            return new Dictionary<string, object?>
            {
                ["dispatched"] = dispatched,
                ["completed"] = completed,
                ["failed"] = failed,
                ["blocked"] = blocked,
                ["rejected"] = rejected,
                ["throttled"] = throttled,
                ["token_budget_stops"] = tokenBudgetStops,
                ["approval"] = new Dictionary<string, object?>
                {
                    ["auto_allowed"] = approvalAuto,
                    ["denied"] = approvalDenied,
                    ["escalated"] = approvalEscalated,
                    ["clicks"] = approvalClicked,
                    ["auto_ratio"] = total == 0 ? 0 : Math.Round((double)approvalAuto / total, 3),
                },
                ["rule_hits"] = ruleHits.OrderByDescending(p => p.Value).ToDictionary(p => p.Key, p => p.Value),
                ["blocked_reasons"] = blockedReasons.ToDictionary(p => p.Key, p => p.Value),
            };
        }
    }

    public void Reset()
    {
        lock (gate)
        {
            dispatched = completed = failed = blocked = rejected = 0;
            approvalAuto = approvalDenied = approvalEscalated = approvalClicked = 0;
            throttled = tokenBudgetStops = 0;
            ruleHits.Clear();
            blockedReasons.Clear();
        }
    }
}