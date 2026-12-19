namespace MuseLauncher.Core.Orchestration;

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

    /// <summary>点掉页面上的审批弹窗（按 allow 语义选项），返回点击次数。</summary>
    Task<int> ApprovePendingAsync(long accountId, int maxClicks, CancellationToken token);
}