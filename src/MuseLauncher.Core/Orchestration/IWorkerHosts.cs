namespace MuseLauncher.Core.Orchestration;

/// <summary>页面上一个待确认请求的选项。</summary>
public sealed record PendingApprovalOption(string Id, string Text);

/// <summary>
/// 页面上的待确认请求快照。Detail 把问题与选项拼成一段文本，
/// 供规则引擎按 detail_regex 裁决「这一条该自动放行还是升级」。
/// </summary>
public sealed record PendingApprovalInfo(string RequestId, string Question, IReadOnlyList<PendingApprovalOption> Options)
{
    public string Detail
    {
        get
        {
            var head = Question ?? "";
            if (Options.Count == 0) return head;
            return head + "\n" + string.Join("\n", Options.Select(o => "- " + o.Text));
        }
    }

    public ApiApprovalDto ToDto() => new(RequestId, Question, Options.Select(o => o.Text).ToArray());
}

public sealed record ApiApprovalDto(string RequestId, string Question, IReadOnlyList<string> Options);

/// <summary>一个可用于派单的执行账号快照。</summary>
public sealed record WorkerAccountInfo(
    long Id,
    string Name,
    bool LoggedIn,
    bool SessionAlive,
    bool Busy,
    string CurrentUrl);

/// <summary>
/// 编排引擎与宿主（登录器窗口）之间的窄接口：引擎只负责决策与记账，
/// 所有 WebView2 操作都交给宿主在 UI 线程完成。宿主实现必须线程安全。
/// </summary>
public interface IWorkerHosts
{
    /// <summary>当前账号列表快照（可在任意线程调用）。</summary>
    IReadOnlyList<WorkerAccountInfo> ListAccounts();

    /// <summary>确保该账号的会话可用（后台预载，不接管前台选择）。返回会话是否可用。</summary>
    Task<bool> EnsureSessionAsync(long accountId, CancellationToken token);

    /// <summary>读取页面快照；会话不可用/不在 muse 页面返回 null。</summary>
    Task<ComposerScript.ComposerSnapshot?> SnapshotAsync(long accountId, CancellationToken token);

    /// <summary>把任务文本写入输入框并提交。</summary>
    Task<ComposerScript.InjectResult?> InjectAsync(long accountId, string text, CancellationToken token);

    /// <summary>中断该账号正在生成的回复。</summary>
    Task<bool> StopAsync(long accountId, CancellationToken token);

    /// <summary>点掉页面上的审批弹窗/选项卡：allow 语义优先；普通选项按任务意图选最符合项，
    /// 不等用户点。红线问题宿主不点（返回 0），由引擎升级 blocked。返回点击次数。</summary>
    Task<int> ApprovePendingAsync(long accountId, int maxClicks, string intent, CancellationToken token);

    /// <summary>任务结束释放后台渲染（v1.3.8 不抢屏模式）；默认无操作。</summary>
    Task ReleaseBackgroundAsync(long accountId) => Task.CompletedTask;

    /// <summary>读取页面待确认请求（问题 + 选项）；没有则返回 null。</summary>
    Task<PendingApprovalInfo?> GetPendingApprovalAsync(long accountId, CancellationToken token);
}