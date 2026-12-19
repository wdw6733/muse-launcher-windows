using System.Security.Cryptography;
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
                LogLine("tick-error " + ex.GetType().Name);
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

                var target = PickAccount(accounts, busyAccounts, envelope.To);
                if (target == null) break;

                if (!Ledger.TryClaim(record.TaskId, target.Id, now, out var claimed) || claimed == null) continue;
                busyAccounts.Add(target.Id);
                slots--;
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
                return;
            }
            var before = await hosts.SnapshotAsync(target.Id, token);
            var directive = OrchestrationDirective.Compose(record.Envelope);
            var injected = await hosts.InjectAsync(target.Id, directive, token);
            if (injected == null || !injected.Ok)
            {
                Ledger.MarkFailed(taskId, "inject:" + (injected?.Reason ?? "null"), NowMs());
                return;
            }
            if (!injected.Submitted)
            {
                // 首次没提交上去（按钮未就绪/焦点丢失）：把文本保留再触发一次。
                await Task.Delay(600, token);
                var retry = await hosts.InjectAsync(target.Id, directive, token);
                if (retry == null || !retry.Ok || !retry.Submitted)
                {
                    Ledger.MarkFailed(taskId, "inject-not-submitted", NowMs());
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
                    BaselineHash = Hash(before?.AssistantText ?? ""),
                    InjectAttempts = 1,
                });
            }
            LogLine($"dispatch task={taskId} account={target.Id} via={(injected.ViaButton ? "button" : "enter")}");
            RaiseStateChanged();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Ledger.MarkFailed(taskId, "launch-error:" + ex.GetType().Name, NowMs());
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
                    if (run.Misses > 10)
                    {
                        Ledger.MarkFailed(run.TaskId, "page-unavailable", now);
                        RemoveRun(run);
                    }
                    continue;
                }
                run.Misses = 0;

                if (page.ApprovalVisible && now - run.LastApprovalAtMs > 3000)
                {
                    run.LastApprovalAtMs = now;
                    var decision = Policy.Decide(new ApprovalRequest("approval.click",
                        Account: "acct-" + run.AccountId, Capability: "chat.send",
                        Detail: page.Title));
                    if (decision == ApprovalDecision.Allow)
                    {
                        var clicked = await hosts.ApprovePendingAsync(run.AccountId, approvalMaxClicks, token);
                        LogLine($"approval auto task={run.TaskId} account={run.AccountId} clicked={clicked}");
                        continue;
                    }
                    if (decision == ApprovalDecision.Deny)
                    {
                        await SafeStopAsync(run.AccountId, token);
                        Ledger.MarkFailed(run.TaskId, "approval-denied", now);
                        RemoveRun(run);
                        continue;
                    }
                    Ledger.MarkBlocked(run.TaskId, "approval-required:" + Clip(page.Title, 80), now);
                    RemoveRun(run);
                    continue;
                }

                var hash = Hash(page.AssistantText ?? "");
                if (run.BaselineHash == null) run.BaselineHash = hash;
                if (string.Equals(hash, run.BaselineHash, StringComparison.Ordinal)) continue;

                if (page.Busy)
                {
                    run.SawBusy = true;
                    continue;
                }

                var parsed = OrchestrationDirective.Parse(page.AssistantText);
                switch (parsed.Outcome)
                {
                    case DirectiveOutcome.Result when parsed.Ok:
                        Ledger.MarkDone(run.TaskId, string.IsNullOrEmpty(parsed.Summary) ? parsed.Body : parsed.Summary, now);
                        RemoveRun(run);
                        break;
                    case DirectiveOutcome.Result:
                        Ledger.MarkFailed(run.TaskId, "result-not-ok:" + Clip(parsed.Body, 300), now);
                        RemoveRun(run);
                        break;
                    case DirectiveOutcome.Blocked:
                        Ledger.MarkBlocked(run.TaskId, "agent-blocked:" + Clip(parsed.Summary, 200), now);
                        RemoveRun(run);
                        break;
                    default:
                        // 没有结构化块：等到「空闲且已过静默窗」就按纯文本结果收，避免任务悬着。
                        if (!page.Busy && now - run.StartedAtMs > 8000)
                        {
                            Ledger.MarkDone(run.TaskId, Clip(parsed.Body, 6000), now);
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

    private void RemoveRun(ActiveRun run)
    {
        lock (runsGate) runs.Remove(run);
        RaiseStateChanged();
    }

    private static WorkerAccountInfo? PickAccount(IReadOnlyList<WorkerAccountInfo> accounts,
        HashSet<long> busy, string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var wanted = preferred.Trim();
            var byId = ParseAccountHint(wanted);
            var match = accounts.FirstOrDefault(a =>
                (byId != null && a.Id == byId)
                || string.Equals(a.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (match != null && match.LoggedIn && !busy.Contains(match.Id)) return match;
        }
        return accounts
            .Where(a => a.LoggedIn && !busy.Contains(a.Id))
            .OrderByDescending(a => a.SessionAlive)
            .ThenBy(a => a.Id)
            .FirstOrDefault();
    }

    private static long? ParseAccountHint(string hint)
    {
        var text = hint.Trim();
        if (text.StartsWith("acct-", StringComparison.OrdinalIgnoreCase)) text = text[5..];
        return long.TryParse(text, out var id) && id > 0 ? id : null;
    }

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
        public bool SawBusy { get; set; }
        public int Misses { get; set; }
        public int InjectAttempts { get; set; }
        public long LastApprovalAtMs { get; set; }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}