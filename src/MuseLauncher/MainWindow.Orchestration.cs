using System.Text.RegularExpressions;
using System.Windows;
using MuseLauncher.Core;
using MuseLauncher.Core.Orchestration;

namespace MuseLauncher;

/// <summary>
/// PMO 编排接入层：MainWindow 直接实现 <see cref="IWorkerHosts"/>，
/// 把「账号列表 / 会话预载 / 页面快照 / 注入 / 中断 / 点审批」暴露给编排引擎。
/// 引擎在后台线程决策，WebView2 调用一律 Dispatcher 回 UI 线程，避免线程亲和崩溃。
/// </summary>
public partial class MainWindow : IWorkerHosts
{
    private static readonly Regex AllowOptionPattern =
        new("(允许|批准|同意|授权|allow|approve|permit)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DenyOptionPattern =
        new("(拒绝|不允许|取消|reject|deny|cancel|never)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private OrchestrationEngine? orchestrator;
    private OrchestrationPaths? orchestrationPaths;

    internal bool IsOrchestrationRunning => orchestrator?.IsRunning == true;

    /// <summary>启动时按持久化开关自动拉起编排服务。</summary>
    private void StartOrchestrationIfEnabled()
    {
        if (orchestrator != null) return;
        if (!store.IsOrchestrationEnabled()) return;
        StartOrchestrator();
    }

    internal bool ToggleOrchestration() => SetOrchestrationEnabled(!store.IsOrchestrationEnabled());

    internal bool SetOrchestrationEnabled(bool enabled)
    {
        if (closing) return store.IsOrchestrationEnabled();
        try { store.SetOrchestrationEnabled(enabled); }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.OrchSaveFailed, ex);
            return store.IsOrchestrationEnabled();
        }
        if (enabled) StartOrchestrator();
        else StopOrchestrator();
        UpdateOrchestrationBadge();
        Toast(enabled ? Strings.ToastOrchestrationOn : Strings.ToastOrchestrationOff);
        return enabled;
    }

    private void StartOrchestrator(bool ignoreEnabledCheck = false)
    {
        if (orchestrator != null)
        {
            if (orchestrator.IsRunning) return;
            // 上次启动失败（端口被占用等）残留的实例：清掉再重建，否则开关会卡在「打不开」。
            var stale = orchestrator;
            orchestrator = null;
            _ = stale.StopAsync();
        }
        if (!ignoreEnabledCheck && !store.IsOrchestrationEnabled()) return;
        orchestrationPaths ??= OrchestrationPaths.Default();
        var engine = new OrchestrationEngine(this, orchestrationPaths,
            log: line => Log.I("MusePMO", line));
        engine.StateChanged += OnOrchestrationStateChanged;
        orchestrator = engine;
        var port = store.GetOrchestrationPort();
        _ = Task.Run(async () =>
        {
            try
            {
                await engine.StartAsync(port);
                Log.I("MusePMO", $"started port={engine.Port}");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                Log.I("MusePMO", "start failed " + ex.GetType().Name);
            }
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateOrchestrationBadge();
                Toast(engine.IsRunning
                    ? Strings.F(nameof(Strings.ToastOrchestrationOnFmt), engine.Port)
                    : Strings.ToastOrchestrationFailed);
            }));
        });
    }

    private void StopOrchestrator()
    {
        var engine = orchestrator;
        orchestrator = null;
        if (engine == null) return;
        engine.StateChanged -= OnOrchestrationStateChanged;
        _ = engine.StopAsync();
    }

    private void OnOrchestrationStateChanged()
    {
        if (closing) return;
        _ = Dispatcher.BeginInvoke(new Action(UpdateOrchestrationBadge));
    }

    /// <summary>侧栏/设置里的状态摘要：「运行中 · 端口 47615 · 队列 3」。</summary>
    internal string OrchestrationStatusSummary()
    {
        var engine = orchestrator;
        if (engine == null || !engine.IsRunning) return Strings.OrchStatusOff;
        return Strings.F(nameof(Strings.OrchStatusRunningFmt), engine.Port, engine.Ledger.PendingCount);
    }

    internal int GetOrchestrationPort() => store.GetOrchestrationPort();

    internal int SetOrchestrationPort(int port)
    {
        var clamped = Math.Clamp(port, 1024, 65535);
        try { store.SetOrchestrationPort(clamped); }
        catch (Exception ex) { ReportOperationFailure(Strings.OrchSaveFailed, ex); return store.GetOrchestrationPort(); }
        if (orchestrator == null) return clamped;
        var restart = orchestrator;
        orchestrator = null;
        _ = Task.Run(async () =>
        {
            await restart.StopAsync();
            await restart.DisposeAsync();
            _ = Dispatcher.BeginInvoke(new Action(() => StartOrchestrator(ignoreEnabledCheck: true)));
        });
        return clamped;
    }

    internal string CopyOrchestrationToken()
    {
        var engine = orchestrator;
        if (engine == null || !engine.IsRunning) return Strings.OrchTokenUnavailable;
        try
        {
            Clipboard.SetText(engine.Token);
            return Strings.OrchTokenCopied;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            return Strings.OrchTokenCopyFailed;
        }
    }

    private void UpdateOrchestrationBadge() => UpdateGlobalSettingsBadge();

    // ===== IWorkerHosts =====

    public IReadOnlyList<WorkerAccountInfo> ListAccounts()
    {
        // 编排引擎在后台线程调用本方法，而 IsBusyInBackground 会访问 WebView2 控件，
        // 必须回 UI 线程执行，否则跨线程抛 InvalidOperationException。
        if (!Dispatcher.CheckAccess())
            return Dispatcher.Invoke(ListAccountsCore);
        return ListAccountsCore();
    }

    private IReadOnlyList<WorkerAccountInfo> ListAccountsCore()
    {
        var hosted = sessions?.Snapshot() ?? new Dictionary<long, AccountWebHost>();
        var list = new List<WorkerAccountInfo>();
        foreach (var account in store.All())
        {
            hosted.TryGetValue(account.Id, out var host);
            list.Add(new WorkerAccountInfo(
                account.Id,
                account.Name ?? "",
                account.Logged,
                host != null && !host.IsDisposed,
                host?.IsBusyInBackground ?? false,
                host?.CurrentUrl ?? ""));
        }
        return list;
    }

    public Task<bool> EnsureSessionAsync(long accountId, CancellationToken token)
        => Dispatcher.InvokeAsync(() => EnsureWorkerSessionCoreAsync(accountId, token)).Task.Unwrap();

    public Task<ComposerScript.ComposerSnapshot?> SnapshotAsync(long accountId, CancellationToken token)
        => Dispatcher.InvokeAsync(() => SnapshotWorkerCoreAsync(accountId, token)).Task.Unwrap();

    public Task<ComposerScript.InjectResult?> InjectAsync(long accountId, string text, CancellationToken token)
        => Dispatcher.InvokeAsync(() => InjectWorkerCoreAsync(accountId, text, token)).Task.Unwrap();

    public Task<bool> StopAsync(long accountId, CancellationToken token)
        => Dispatcher.InvokeAsync(() => StopWorkerCoreAsync(accountId)).Task.Unwrap();

    public Task<int> ApprovePendingAsync(long accountId, int maxClicks, CancellationToken token)
        => Dispatcher.InvokeAsync(() => ApproveWorkerCoreAsync(accountId, maxClicks)).Task.Unwrap();

    public Task<PendingApprovalInfo?> GetPendingApprovalAsync(long accountId, CancellationToken token)
        => Dispatcher.InvokeAsync(() => PendingApprovalCoreAsync(accountId)).Task.Unwrap();

    /// <summary>把页面待确认请求的「问题 + 选项」交给编排引擎，用于按内容裁决。</summary>
    private async Task<PendingApprovalInfo?> PendingApprovalCoreAsync(long accountId)
    {
        if (closing || sessions == null) return null;
        if (!sessions.Snapshot().TryGetValue(accountId, out var host)) return null;
        if (host.IsDisposed) return null;
        try
        {
            var pending = await host.DetectPendingRequestsAsync();
            if (pending == null || pending.Count == 0) return null;
            var first = pending[0];
            return new PendingApprovalInfo(first.Id, first.Question,
                first.Options.Select(o => new PendingApprovalOption(o.Id, o.Text)).ToArray());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Log.I("MusePMO", $"pending read failed id={accountId} type={ex.GetType().Name}");
            return null;
        }
    }

    private async Task<bool> EnsureWorkerSessionCoreAsync(long accountId, CancellationToken token)
    {
        if (closing || sessions == null) return false;
        var account = store.FindById(accountId);
        if (account is not { Logged: true }) return false;

        if (sessions.Snapshot().TryGetValue(accountId, out var existing) && !existing.IsDisposed)
        {
            if (existing.IsSuspended) existing.ResumeIfSuspended();
            return await EnsureChatPageAsync(existing, accountId, token);
        }
        if (sessions.HasPendingActivations) return false;

        try
        {
            var resolved = await ProxyResolver.ResolveAsync(account, token);
            effectiveProxies[accountId] = resolved;
            var host = await sessions.EnsureAsync(accountId,
                new BrowserSessionConfiguration(resolved.Address, account.ForceProxy,
                    ProfilePath(accountId), resolved.Source),
                token);
            if (host == null)
            {
                Log.I("MusePMO", $"ensure-null id={accountId}");
                return false;
            }
            if (host.IsSuspended) host.ResumeIfSuspended();
            RefreshVisibleState();
            return await EnsureChatPageAsync(host, accountId, token);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Log.I("MusePMO", $"ensure failed id={accountId} type={ex.GetType().Name}");
            return false;
        }
    }


    /// <summary>派单前自动切到聊天页：不在 muse.ai 或找不到输入框时导航回主页并等输入框出现，
    /// 不靠用户手动打开窗口（composer-not-found 的根源）。最长等约 20 秒。</summary>
    private async Task<bool> EnsureChatPageAsync(AccountWebHost host, long accountId, CancellationToken token)
    {
        // 优先在现有会话页注入：url 为空多为页面还在加载，先等它加载完，
        // 不要一上来就导航主页把已有会话冲掉（v1.3.4 任务丢失根源之一）。
        // 导航最多两次（第二次间隔 10 秒重试），总等待约 35 秒；
        // 仍找不到输入框返回 false，引擎侧立即 MarkFailed 终态回传，不晾 running。
        var navigations = 0;
        var lastNavigateAt = -100;
        string? lastProbe = null;
        for (var i = 0; i < 70; i++)
        {
            if (closing || host.IsDisposed || host.Control.CoreWebView2 == null) return false;
            if (host.IsSuspended) host.ResumeIfSuspended();
            var url = host.CurrentUrl ?? "";
            var onMuse = MuseUrlHelper.IsMusePage(url);
            if (onMuse)
            {
                try
                {
                    var raw = await host.Core.ExecuteScriptAsync(ComposerScript.BuildSnapshotScript())
                        .WaitAsync(TimeSpan.FromSeconds(10), token);
                    if (ComposerScript.TryParseSnapshot(raw, out var snap))
                    {
                        if (snap.ComposerFound) return true;
                        lastProbe = $"title={snap.Title} busy={snap.Busy}";
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    Log.I("MusePMO", $"chatpage probe failed id={accountId} type={ex.GetType().Name}");
                }
            }
            // 导航条件：url 非空且不在 Muse 页（等 2 秒确认不是加载中途）；
            // 或在 Muse 页但 5 秒无输入框（设置/库等子页）；url 为空先等 8 秒加载。
            var shouldNavigate =
                (url.Length > 0 && !onMuse && i >= 4) ||
                (onMuse && i >= 10) ||
                (url.Length == 0 && i >= 16);
            if (shouldNavigate && navigations < 2 && i - lastNavigateAt >= 20)
            {
                navigations++;
                lastNavigateAt = i;
                Log.I("MusePMO", $"chatpage navigate-home id={accountId} try={navigations} url={url}");
                try { host.Navigate(AccountWebHost.StartUrl); }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    Log.I("MusePMO", $"chatpage navigate failed id={accountId} type={ex.GetType().Name}");
                    return false;
                }
            }
            await Task.Delay(500, token);
        }
        Log.I("MusePMO", $"chatpage timeout id={accountId} url={host.CurrentUrl} probe={lastProbe}");
        return false;
    }

    private async Task<ComposerScript.ComposerSnapshot?> SnapshotWorkerCoreAsync(long accountId, CancellationToken token)
    {
        if (closing || sessions == null) return null;
        if (!sessions.Snapshot().TryGetValue(accountId, out var host)) return null;
        if (host.IsDisposed || host.IsSuspended || host.Control.CoreWebView2 == null) return null;
        if (!MuseUrlHelper.IsMusePage(host.CurrentUrl)) return null;
        try
        {
            var raw = await host.Core.ExecuteScriptAsync(ComposerScript.BuildSnapshotScript())
                .WaitAsync(TimeSpan.FromSeconds(20), token);
            return ComposerScript.TryParseSnapshot(raw, out var snapshot) ? snapshot : null;
        }
        catch (TimeoutException) { return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Log.I("MusePMO", $"snapshot failed id={accountId} type={ex.GetType().Name}");
            return null;
        }
    }

    private async Task<ComposerScript.InjectResult?> InjectWorkerCoreAsync(long accountId, string text,
        CancellationToken token)
    {
        if (closing || sessions == null) return null;
        if (!sessions.Snapshot().TryGetValue(accountId, out var host)) return null;
        if (host.IsDisposed || host.Control.CoreWebView2 == null) return null;
        try
        {
            if (host.IsSuspended) host.ResumeIfSuspended();
            // ExecuteScriptAsync 不等待 Promise：注入脚本把结果存 window 变量，这里轮询取回。
            await host.Core.ExecuteScriptAsync(ComposerScript.BuildInjectScript(text))
                .WaitAsync(TimeSpan.FromSeconds(20), token);
            for (var i = 0; i < 60; i++)
            {
                await Task.Delay(250, token);
                var raw = await host.Core.ExecuteScriptAsync(ComposerScript.BuildInjectPollScript())
                    .WaitAsync(TimeSpan.FromSeconds(10), token);
                if (ComposerScript.UnwrapScriptString(raw).Length == 0) continue;
                if (ComposerScript.TryParseInjectResult(raw, out var result)) return result;
                return new ComposerScript.InjectResult(false,
                    "unparsable:" + (raw.Length > 120 ? raw[..120] : raw), false, false, 0, 0);
            }
            return new ComposerScript.InjectResult(false, "inject-timeout", false, false, 0, 0);
        }
        catch (TimeoutException)
        {
            return new ComposerScript.InjectResult(false, "inject-timeout", false, false, 0, 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Log.I("MusePMO", $"inject failed id={accountId} type={ex.GetType().Name}");
            return new ComposerScript.InjectResult(false, ex.GetType().Name, false, false, 0, 0);
        }
    }

    private async Task<bool> StopWorkerCoreAsync(long accountId)
    {
        if (closing || sessions == null) return false;
        if (!sessions.Snapshot().TryGetValue(accountId, out var host)) return false;
        if (host.IsDisposed || host.Control.CoreWebView2 == null) return false;
        try
        {
            var raw = await host.Core.ExecuteScriptAsync(ComposerScript.BuildStopScript());
            return ComposerScript.UnwrapScriptString(raw).Contains("stopped", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Log.I("MusePMO", $"stop failed id={accountId} type={ex.GetType().Name}");
            return false;
        }
    }

    private async Task<int> ApproveWorkerCoreAsync(long accountId, int maxClicks)
    {
        if (closing || sessions == null) return 0;
        if (!sessions.Snapshot().TryGetValue(accountId, out var host)) return 0;
        if (host.IsDisposed) return 0;
        try
        {
            var pending = await host.DetectPendingRequestsAsync();
            if (pending == null || pending.Count == 0) return 0;
            var clicked = 0;
            foreach (var request in pending)
            {
                if (clicked >= maxClicks) break;
                var option = request.Options.FirstOrDefault(o =>
                    AllowOptionPattern.IsMatch(o.Text) && !DenyOptionPattern.IsMatch(o.Text));
                if (option == null) continue;
                if (await host.ClickPendingOptionAsync(request, option))
                {
                    clicked++;
                    Log.I("MusePMO", $"approval clicked id={accountId} text={option.Text}");
                }
            }
            return clicked;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            Log.I("MusePMO", $"approve failed id={accountId} type={ex.GetType().Name}");
            return 0;
        }
    }
}