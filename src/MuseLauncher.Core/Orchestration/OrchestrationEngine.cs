using System.Security.Cryptography;
using System.Text.Json;
using System.Text;

namespace MuseLauncher.Core.Orchestration;

/// <summary>
/// 编排引擎：PMO 派单的接收端与 Worker 侧的调度器。
/// 职责边界很清楚——
/// - 账本/策略/签名/HTTP 全在这里，纯 .NET，可单测
/// - 所有 WebView2 动作经 <see cref="IWorkerHosts"/> 回到宿主 UI 线程
/// 一个任务的生命周期：Queued → Running → Done/Failed/Blocked，Blocked 等 PMO 裁决后再 Requeue。
/// </summary>
public sealed partial class OrchestrationEngine : IAsyncDisposable
{
    public const string EngineVersion = "1.0.0";
    public const int DefaultPort = 47615;
    public const int TickIntervalMs = 1500;

    private readonly IWorkerHosts hosts;
    private readonly OrchestrationPaths paths;
    private readonly Action<string>? log;
    private readonly List<ActiveRun> runs = new();
    private readonly object runsGate = new();
    private readonly SemaphoreSlim pollGate = new(1, 1);
    private readonly SemaphoreSlim dispatchGate = new(1, 1);
    private readonly int maxConcurrentAccounts;
    private readonly int approvalMaxClicks;
    private readonly int tickIntervalMs;
    private readonly Dictionary<long, AccountRuntime> accountRuntime = new();
    private readonly object runtimeGate = new();

    /// <summary>同一账号 60 秒内最多派发次数（防止把单个账号打到限流）。</summary>
    public const int MaxDispatchesPerMinute = 6;
    public const long BaseCooldownMs = 30_000;
    public const long MaxCooldownMs = 15 * 60_000;
    /// <summary>同一任务自动点审批的上限；超过就升级，避免死循环点击。</summary>
    public const int MaxApprovalClicks = 6;
    public const int CharsPerToken = 4;

    private static readonly JsonSerializerOptions ApprovalJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private CancellationTokenSource? lifetime;
    private Task? loop;
    private HttpMicroServer? server;
    private byte[] key = Array.Empty<byte>();
    private string token = "";
    private long startedAtMs;

    public OrchestrationEngine(IWorkerHosts hosts, OrchestrationPaths paths,
        OrchestrationPolicy? policy = null, Action<string>? log = null,
        int maxConcurrentAccounts = 3, int approvalMaxClicks = 2, int tickIntervalMs = TickIntervalMs)
    {
        this.hosts = hosts ?? throw new ArgumentNullException(nameof(hosts));
        this.paths = paths ?? throw new ArgumentNullException(nameof(paths));
        this.log = log;
        this.maxConcurrentAccounts = Math.Clamp(maxConcurrentAccounts, 1, 8);
        this.approvalMaxClicks = Math.Clamp(approvalMaxClicks, 1, 4);
        this.tickIntervalMs = Math.Clamp(tickIntervalMs, 20, 60000);
        Ledger = new OrchestrationLedger(paths.Ledger);
        Policy = policy ?? OrchestrationPolicy.LoadOrDefault(paths.Policy);
    }

    public OrchestrationLedger Ledger { get; }
    public OrchestrationStats Stats { get; } = new();
    public OrchestrationPolicy Policy { get; private set; }
    public int Port => server?.Port ?? 0;
    public string Token => token;
    public bool IsRunning => server != null;
    public string KeyBase64 => Convert.ToBase64String(key);

    public event Action? StateChanged;

    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>启动 HTTP 接收端与调度循环；重复调用无副作用。</summary>
    public async Task StartAsync(int port = DefaultPort, CancellationToken token = default)
    {
        if (server != null) return;
        paths.EnsureDirectory();
        paths.EnsurePolicyFile(Policy);
        key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
        this.token = OrchestrationSigner.LoadOrCreateToken(paths.Token);
        Policy = OrchestrationPolicy.LoadOrDefault(paths.Policy);

        Ledger.RecoverInterrupted(NowMs());
        server = new HttpMicroServer(HandleRequestAsync, line => LogLine("http " + line));
        await server.StartAsync(port <= 0 ? DefaultPort : port);
        startedAtMs = NowMs();

        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var loopToken = lifetime.Token;
        loop = Task.Run(() => LoopAsync(loopToken), loopToken);
        LogLine($"started port={server.Port} accounts={hosts.ListAccounts().Count} " +
                $"cap={policyCapabilities()} maxConcurrent={maxConcurrentAccounts}");
    }

    public async Task StopAsync()
    {
        if (lifetime != null)
        {
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
            lifetime.Dispose();
            lifetime = null;
        }
        if (loop != null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
            loop = null;
        }
        if (server != null)
        {
            await server.StopAsync();
            await server.DisposeAsync();
            server = null;
        }
        lock (runsGate) runs.Clear();
        LogLine("stopped");
    }

    public OrchestrationPolicy ReloadPolicy()
    {
        Policy = OrchestrationPolicy.LoadOrDefault(paths.Policy);
        LogLine("policy reloaded rules=" + Policy.Rules.Count);
        return Policy;
    }

    private string policyCapabilities() => string.Join(",", Policy.AllowedCapabilities);

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await PollAsync(token);
                await DispatchAsync(token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                LogLine("tick-error " + ex.ToString());
            }
            try { await Task.Delay(tickIntervalMs, token); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>把排队任务派给空闲账号。签名/能力/过期在派发前一次性裁决。</summary>
    private async Task DispatchAsync(CancellationToken token)
    {
        if (!await dispatchGate.WaitAsync(0, token)) return;
        try
        {
            var accounts = hosts.ListAccounts();
            var busyAccounts = BusyAccountIds();
            var slots = maxConcurrentAccounts - busyAccounts.Count;
            if (slots <= 0) return;

            var queued = Ledger.Snapshot()
                .Where(r => r.State == OrchestrationTaskState.Queued)
                .OrderBy(r => r.CreatedAtMs)
                .Take(24)
                .ToArray();
            if (queued.Length == 0) return;

            foreach (var record in queued)
            {
                if (slots <= 0) break;
                if (token.IsCancellationRequested) break;
                var envelope = record.Envelope;
                var now = NowMs();

                if (envelope.IsExpired(now))
                {
                    Ledger.Reject(record.TaskId, "expired", now);
                    continue;
                }
                if (Policy.RequireSignature && !OrchestrationSigner.Verify(envelope, key, out var signatureError))
                {
                    Ledger.Reject(record.TaskId, "signature:" + signatureError, now);
                    continue;
                }
                var rejectedCaps = Policy.RejectedCapabilities(envelope.Capability).ToArray();
                if (rejectedCaps.Length > 0)
                {
                    Ledger.Reject(record.TaskId, "capability:" + string.Join(",", rejectedCaps), now);
                    continue;
                }

                var target = PickAccount(accounts, busyAccounts, envelope.To, id => !IsThrottled(id, now),
                    out var pickReason);
                if (target == null)
                {
                    if (pickReason == "unknown-account")
                    {
                        Ledger.Reject(record.TaskId, "unknown-account:" + envelope.To, now);
                        LogLine($"dispatch reject task={record.TaskId} reason=unknown-account to={envelope.To}");
                    }
                    else if (now - lastWaitLogMs >= 15000)
                    {
                        lastWaitLogMs = now;
                        LogLine($"dispatch wait task={record.TaskId} to={envelope.To} reason={pickReason}");
                    }
                    continue;
                }

                if (!Ledger.TryClaim(record.TaskId, target.Id, now, out var claimed) || claimed == null) continue;
                busyAccounts.Add(target.Id);
                slots--;
                MarkDispatched(target.Id, now);
                Stats.RecordDispatch();
                await LaunchAsync(claimed, target, token);
            }
        }
        finally
        {
            dispatchGate.Release();
        }
    }

    private async Task LaunchAsync(TaskRecord record, WorkerAccountInfo target, CancellationToken token)
    {
        var taskId = record.TaskId;
        try
        {
            if (!await hosts.EnsureSessionAsync(target.Id, token))
            {
                Ledger.MarkFailed(taskId, "session-unavailable", NowMs());
                OnAccountFailure(target.Id);
                Stats.RecordFailed();
                return;
            }
            LogLine($"launch task={taskId} account={target.Id} session=ok");
            var before = await hosts.SnapshotAsync(target.Id, token);
            if (before == null) LogLine($"launch task={taskId} baseline-snapshot=null");
            var directive = OrchestrationDirective.Compose(record.Envelope);
            var injected = await hosts.InjectAsync(target.Id, directive, token);
            if (injected == null || !injected.Ok)
            {
                Ledger.MarkFailed(taskId, "inject:" + (injected?.Reason ?? "null")
                    + $" written={injected?.Written ?? 0} left={injected?.ComposerLeft ?? 0}", NowMs());
                OnAccountFailure(target.Id);
                Stats.RecordFailed();
                return;
            }
            if (!injected.Submitted)
            {
                // 首次没提交上去（按钮未就绪/焦点丢失）：把文本保留再触发一次。
                await Task.Delay(600, token);
                var retry = await hosts.InjectAsync(target.Id, directive, token);
                if (retry == null || !retry.Ok || !retry.Submitted)
                {
                    Ledger.MarkFailed(taskId,
                        $"inject-not-submitted written={retry?.Written ?? injected.Written} left={retry?.ComposerLeft ?? injected.ComposerLeft} attempts={retry?.Attempts ?? injected.Attempts}",
                        NowMs());
                    OnAccountFailure(target.Id);
                    Stats.RecordFailed();
                    return;
                }
            }

            lock (runsGate)
            {
                runs.Add(new ActiveRun
                {
                    TaskId = taskId,
                    AccountId = target.Id,
                    StartedAtMs = NowMs(),
                    BaselineHash = Hash(CombinedText(before)),
                    BaselineResultBody = ResultBodyOf(before),
                    InjectAttempts = 1,
                });
            }
            LogLine($"dispatch task={taskId} account={target.Id} via={(injected.SubmitVia.Length > 0 ? injected.SubmitVia : injected.ViaButton ? "button" : "enter")} attempts={injected.Attempts}");
            RaiseStateChanged();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Ledger.MarkFailed(taskId, "launch-error:" + ex.GetType().Name, NowMs());
            OnAccountFailure(target.Id);
            Stats.RecordFailed();
        }
    }

    /// <summary>轮询在跑的账号：完成判定、审批裁决、超时止损。</summary>
    private async Task PollAsync(CancellationToken token)
    {
        if (!await pollGate.WaitAsync(0, token)) return;
        try
        {
            ActiveRun[] snapshot;
            lock (runsGate) snapshot = runs.ToArray();
            foreach (var run in snapshot)
            {
                if (token.IsCancellationRequested) return;
                var record = Ledger.Get(run.TaskId);
                if (record == null || record.State != OrchestrationTaskState.Running)
                {
                    RemoveRun(run);
                    continue;
                }
                var now = NowMs();
                var deadline = run.StartedAtMs + record.Envelope.Budget.MaxSeconds * 1000L;
                if (now > deadline)
                {
                    await SafeStopAsync(run.AccountId, token);
                    Ledger.MarkFailed(run.TaskId, "timeout", now);
                    RemoveRun(run);
                    continue;
                }

                ComposerScript.ComposerSnapshot? page;
                try { page = await hosts.SnapshotAsync(run.AccountId, token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { page = null; LogLine("snapshot-error " + ex.GetType().Name); }

                if (page == null)
                {
                    run.Misses++;
                    if (run.Misses == 1 || run.Misses % 10 == 0)
                        LogLine($"poll miss task={run.TaskId} account={run.AccountId} misses={run.Misses}");
                    if (run.Misses > 40)
                    {
                        Ledger.MarkFailed(run.TaskId, "page-unavailable", now);
                        RemoveRun(run);
                    }
                    continue;
                }
                run.Misses = 0;

                // ---- L4 预算：按回复长度估算 tokens，按快照次数估算 calls ----
                var textLength = (page.AssistantText ?? "").Length;
                if (textLength > run.LastTextLength)
                {
                    run.ApproxTokens += (textLength - run.LastTextLength) / CharsPerToken;
                    run.LastTextLength = textLength;
                }
                run.Polls++;
                if (record.Envelope.Budget.MaxTokens > 0 && run.ApproxTokens > record.Envelope.Budget.MaxTokens)
                {
                    await SafeStopAsync(run.AccountId, token);
                    Ledger.MarkFailed(run.TaskId, "token-budget:" + run.ApproxTokens, now);
                    Stats.RecordTokenStop();
                    Stats.RecordFailed();
                    OnAccountSuccess(run.AccountId);
                    RemoveRun(run);
                    continue;
                }
                var callLimit = (long)record.Envelope.Budget.MaxCalls
                    * Math.Max(1, record.Envelope.Budget.MaxSeconds / 60);
                if (callLimit > 0 && run.Polls > callLimit)
                {
                    await SafeStopAsync(run.AccountId, token);
                    Ledger.MarkFailed(run.TaskId, "call-budget:" + run.Polls, now);
                    Stats.RecordTokenStop();
                    Stats.RecordFailed();
                    OnAccountSuccess(run.AccountId);
                    RemoveRun(run);
                    continue;
                }

                // ---- L5 审批代理：把页面弹窗的问题与选项喂给规则引擎再裁决 ----
                // 快照审批判定可能漏检（页面结构变化）：页面不忙时每 10 秒直接查一次待确认请求兜底。
                var approvalDue = page.ApprovalVisible
                    || (!page.Busy && now - run.LastPendingCheckMs > 10000);
                if (approvalDue && now - run.LastApprovalAtMs > 3000)
                {
                    run.LastPendingCheckMs = now;
                    var approvalInfo = await hosts.GetPendingApprovalAsync(run.AccountId, token);
                    if (approvalInfo != null || page.ApprovalVisible)
                    {
                    run.LastApprovalAtMs = now;
                    var detail = approvalInfo?.Detail ?? ("page=" + Clip(page.Title, 120));
                    // 红线问题（删数据/付款/发布/明文密码）不自动点，直接升级等用户裁决。
                    if (approvalInfo != null && RedlineQuestionPattern.IsMatch(approvalInfo.Question))
                    {
                        Ledger.MarkBlocked(run.TaskId, "approval-redline:" + Clip(approvalInfo.Question, 120), now,
                            JsonSerializer.Serialize(approvalInfo.ToDto(), ApprovalJson));
                        Stats.RecordApprovalEscalated();
                        OnAccountSuccess(run.AccountId);
                        RemoveRun(run);
                        continue;
                    }
                    var verdict = Policy.Evaluate(new ApprovalRequest("approval.click",
                        Account: "acct-" + run.AccountId,
                        Capability: "chat.send",
                        Detail: detail));
                    Stats.RecordVerdict(verdict);
                    LogLine($"approval verdict={verdict.Decision} rule=#{verdict.RuleIndex} " +
                            $"task={run.TaskId} account={run.AccountId}");

                    switch (verdict.Decision)
                    {
                        case ApprovalDecision.Allow:
                        {
                            if (run.ApprovalClicks >= MaxApprovalClicks)
                            {
                                Ledger.MarkBlocked(run.TaskId, "approval-unresolved", now,
                                    approvalInfo == null ? null : JsonSerializer.Serialize(approvalInfo.ToDto(), ApprovalJson));
                                Stats.RecordApprovalEscalated();
                                OnAccountSuccess(run.AccountId);
                                RemoveRun(run);
                                break;
                            }
                            var clicked = await hosts.ApprovePendingAsync(run.AccountId, approvalMaxClicks, record.Envelope.Intent, token);
                            run.ApprovalClicks += Math.Max(clicked, 1);
                            Stats.RecordApprovalClicks(clicked);
                            if (clicked > 0) Stats.RecordApprovalAuto();
                            break;
                        }
                        case ApprovalDecision.Deny:
                        {
                            await SafeStopAsync(run.AccountId, token);
                            Ledger.MarkFailed(run.TaskId, "approval-denied:rule#" + verdict.RuleIndex, now);
                            Stats.RecordApprovalDenied();
                            Stats.RecordFailed();
                            OnAccountSuccess(run.AccountId);
                            RemoveRun(run);
                            break;
                        }
                        default:
                        {
                            var question = approvalInfo?.Question ?? page.Title;
                            Ledger.MarkBlocked(run.TaskId, "approval-required:" + Clip(question, 120), now,
                                approvalInfo == null ? null : JsonSerializer.Serialize(approvalInfo.ToDto(), ApprovalJson));
                            Stats.RecordApprovalEscalated();
                            OnAccountSuccess(run.AccountId);
                            RemoveRun(run);
                            break;
                        }
                    }
                    continue;
                    }
                }

                // 结果回收：助手选择器在 Muse 页面可能匹配不到（AssistantText 为空），
                // 必须同时看页面尾部文本；且结果块优先于 Busy 判定——页面上有常驻
                // 「停止」类按钮时 Busy 会恒真，先判 Busy 会把已完成任务永远卡在 running。
                var combined = CombinedText(page);
                var hash = Hash(combined);
                if (run.BaselineHash == null) run.BaselineHash = hash;
                var changed = !string.Equals(hash, run.BaselineHash, StringComparison.Ordinal);
                if (!string.Equals(hash, run.LastHash, StringComparison.Ordinal))
                {
                    run.LastHash = hash;
                    run.LastChangeMs = now;
                }
                var parsed = ParsePageResult(page);
                var isNewResult = parsed.Outcome != DirectiveOutcome.None
                    && !string.Equals(parsed.Body, run.BaselineResultBody, StringComparison.Ordinal);
                if (now - run.LastPollLogMs >= 15000)
                {
                    run.LastPollLogMs = now;
                    LogLine($"poll task={run.TaskId} account={run.AccountId} busy={page.Busy} " +
                            $"changed={changed} assistantLen={(page.AssistantText ?? "").Length} " +
                            $"tailLen={(page.Tail ?? "").Length} source={page.AssistantSource} " +
                            $"composer={page.ComposerFound} outcome={parsed.Outcome} newResult={isNewResult}");
                }
                if (!isNewResult)
                {
                    if (!changed) continue;
                    if (page.Busy)
                    {
                        run.SawBusy = true;
                        // 停止按钮常驻导致 Busy 恒真时，文本稳定 180 秒按纯文本收尾，防永远 running。
                        if (now - run.LastChangeMs >= 180000 && now - run.StartedAtMs > 180000)
                        {
                            LogLine($"poll busy-stuck-finish task={run.TaskId} account={run.AccountId}");
                            Ledger.MarkDone(run.TaskId,
                                Clip(string.IsNullOrWhiteSpace(page.AssistantText) ? page.Tail : page.AssistantText, 6000), now);
                            Stats.RecordCompleted();
                            OnAccountSuccess(run.AccountId);
                            RemoveRun(run);
                        }
                        continue;
                    }
                    // 无结构化结果块：文本变化后稳定 8 秒且不忙，按纯文本收尾（防回收卡死）。
                    if (now - run.LastChangeMs >= 8000 && (run.SawBusy || now - run.StartedAtMs > 60000))
                    {
                        Ledger.MarkDone(run.TaskId,
                            Clip(string.IsNullOrWhiteSpace(page.AssistantText) ? page.Tail : page.AssistantText, 6000), now);
                        Stats.RecordCompleted();
                        OnAccountSuccess(run.AccountId);
                        RemoveRun(run);
                    }
                    continue;
                }
                switch (parsed.Outcome)
                {
                    case DirectiveOutcome.Result when parsed.Ok:
                        Ledger.MarkDone(run.TaskId, string.IsNullOrEmpty(parsed.Summary) ? parsed.Body : parsed.Summary, now);
                        Stats.RecordCompleted();
                        OnAccountSuccess(run.AccountId);
                        RemoveRun(run);
                        break;
                    case DirectiveOutcome.Result:
                        Ledger.MarkFailed(run.TaskId, "result-not-ok:" + Clip(parsed.Body, 300), now);
                        Stats.RecordFailed();
                        OnAccountFailure(run.AccountId);
                        RemoveRun(run);
                        break;
                    case DirectiveOutcome.Blocked:
                        Ledger.MarkBlocked(run.TaskId, "agent-blocked:" + Clip(parsed.Summary, 200), now, parsed.Body);
                        Stats.RecordBlocked("agent-blocked");
                        OnAccountSuccess(run.AccountId);
                        RemoveRun(run);
                        break;
                    default:
                        if (!page.Busy && now - run.StartedAtMs > 8000)
                        {
                            Ledger.MarkDone(run.TaskId, Clip(parsed.Body, 6000), now);
                            Stats.RecordCompleted();
                            OnAccountSuccess(run.AccountId);
                            RemoveRun(run);
                        }
                        break;
                }
            }
        }
        finally
        {
            pollGate.Release();
        }
    }

    private async Task SafeStopAsync(long accountId, CancellationToken token)
    {
        try { await hosts.StopAsync(accountId, token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            LogLine("stop-error " + ex.GetType().Name);
        }
    }

    private HashSet<long> BusyAccountIds()
    {
        lock (runsGate) return runs.Select(r => r.AccountId).ToHashSet();
    }

    private static readonly System.Text.RegularExpressions.Regex RedlineQuestionPattern = new(
        "(删除|删掉|清空数据|付款|支付|转账|对外发布|发布到|明文密码|delete|payment|publish)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private void RemoveRun(ActiveRun run)
    {
        lock (runsGate) runs.Remove(run);
        RaiseStateChanged();
        // 任务终态释放后台渲染层，不长期占着下层 WebView（v1.3.8 不抢屏）。
        _ = hosts.ReleaseBackgroundAsync(run.AccountId);
    }

    private long lastWaitLogMs;

    private static WorkerAccountInfo? PickAccount(IReadOnlyList<WorkerAccountInfo> accounts,
        HashSet<long> busy, string? preferred, Func<long, bool>? available, out string reason)
    {
        bool Usable(WorkerAccountInfo account)
            => account.LoggedIn && !busy.Contains(account.Id) && (available?.Invoke(account.Id) ?? true);

        reason = "";
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var wanted = preferred.Trim();
            var byId = ParseAccountHint(wanted);
            var match = accounts.FirstOrDefault(a =>
                (byId != null && a.Id == byId)
                || string.Equals(a.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (match == null) { reason = "unknown-account"; return null; }
            if (Usable(match)) return match;
            // 指定账号就等它，绝不静默改派给别的账号（结果会回错窗口）。
            reason = !match.LoggedIn ? "not-logged-in"
                : busy.Contains(match.Id) ? "account-busy" : "account-cooldown";
            return null;
        }
        var picked = accounts
            .Where(Usable)
            .OrderByDescending(a => a.SessionAlive)
            .ThenBy(a => a.Id)
            .FirstOrDefault();
        if (picked == null) reason = "no-usable-account";
        return picked;
    }

    // ===== 账号节流：60 秒窗口 + 失败指数冷却 =====

    private bool IsThrottled(long accountId, long now)
    {
        lock (runtimeGate)
        {
            if (!accountRuntime.TryGetValue(accountId, out var runtime)) return false;
            if (runtime.CooldownUntilMs > now) return true;
            PruneDispatches(runtime, now);
            return runtime.RecentDispatches.Count >= MaxDispatchesPerMinute;
        }
    }

    private static void PruneDispatches(AccountRuntime runtime, long now)
    {
        while (runtime.RecentDispatches.Count > 0 && now - runtime.RecentDispatches.Peek() > 60_000)
            runtime.RecentDispatches.Dequeue();
    }

    private void MarkDispatched(long accountId, long now)
    {
        lock (runtimeGate)
        {
            if (!accountRuntime.TryGetValue(accountId, out var runtime))
                accountRuntime[accountId] = runtime = new AccountRuntime();
            PruneDispatches(runtime, now);
            runtime.RecentDispatches.Enqueue(now);
        }
    }

    private void OnAccountSuccess(long accountId)
    {
        lock (runtimeGate)
        {
            if (!accountRuntime.TryGetValue(accountId, out var runtime)) return;
            runtime.ConsecutiveFailures = 0;
            runtime.CooldownUntilMs = 0;
        }
    }

    /// <summary>连续失败 → 指数退避冷却（30s、60s、2min… 上限 15min），期间不再派单给该账号。</summary>
    private void OnAccountFailure(long accountId)
    {
        long cooldown;
        lock (runtimeGate)
        {
            if (!accountRuntime.TryGetValue(accountId, out var runtime))
                accountRuntime[accountId] = runtime = new AccountRuntime();
            runtime.ConsecutiveFailures = Math.Min(runtime.ConsecutiveFailures + 1, 10);
            cooldown = Math.Min(BaseCooldownMs * (1L << (runtime.ConsecutiveFailures - 1)), MaxCooldownMs);
            runtime.CooldownUntilMs = NowMs() + cooldown;
        }
        LogLine($"account-cooldown account={accountId} ms={cooldown}");
        RaiseStateChanged();
    }

    /// <summary>当前处于冷却的账号（给 /v1/health 观测用）。</summary>
    public IReadOnlyDictionary<long, long> CoolingAccounts()
    {
        var now = NowMs();
        lock (runtimeGate)
        {
            return accountRuntime
                .Where(p => p.Value.CooldownUntilMs > now)
                .ToDictionary(p => p.Key, p => p.Value.CooldownUntilMs);
        }
    }

    private sealed class AccountRuntime
    {
        public readonly Queue<long> RecentDispatches = new();
        public int ConsecutiveFailures;
        public long CooldownUntilMs;
    }

    private static long? ParseAccountHint(string hint)
    {
        var text = hint.Trim();
        if (text.StartsWith("acct-", StringComparison.OrdinalIgnoreCase)) text = text[5..];
        return long.TryParse(text, out var id) && id > 0 ? id : null;
    }

    private static string CombinedText(ComposerScript.ComposerSnapshot? page)
        => page == null ? "" : (page.AssistantText ?? "") + "\n" + (page.Tail ?? "");

    private static DirectiveParseResult ParsePageResult(ComposerScript.ComposerSnapshot page)
    {
        var fromAssistant = OrchestrationDirective.Parse(page.AssistantText);
        if (fromAssistant.Outcome != DirectiveOutcome.None) return fromAssistant;
        return OrchestrationDirective.Parse(page.Tail);
    }

    private static string ResultBodyOf(ComposerScript.ComposerSnapshot? page)
        => page == null ? "" : ParsePageResult(page).Body ?? "";

    private static string Hash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text ?? "");
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant() + ":" + bytes.Length;
    }

    private void LogLine(string message)
    {
        try { log?.Invoke(message); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException) { }
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException) { }
    }

    private static string Clip(string? raw, int max)
        => string.IsNullOrEmpty(raw) ? "" : raw.Length <= max ? raw : raw[..max];

    private sealed class ActiveRun
    {
        public required string TaskId { get; init; }
        public required long AccountId { get; init; }
        public long StartedAtMs { get; init; }
        public string? BaselineHash { get; set; }
        public string BaselineResultBody { get; set; } = "";
        public string? LastHash { get; set; }
        public long LastChangeMs { get; set; }
        public long LastPollLogMs { get; set; }
        public bool SawBusy { get; set; }
        public int Misses { get; set; }
        public int InjectAttempts { get; set; }
        public long LastApprovalAtMs { get; set; }
        public long LastPendingCheckMs { get; set; }
        public long ApproxTokens { get; set; }
        public int LastTextLength { get; set; }
        public int ApprovalClicks { get; set; }
        public int Polls { get; set; }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}