namespace MuseLauncher.Core;

/// <summary>
/// 每账号额度缓存与刷新节流：成功后 30 分钟（UsageQuota.RefreshInterval）不重复读取；
/// 失败只节流 3 分钟（UsageQuota.FailureRetryInterval），避免首次页面/网络异常把额度锁死半小时。
/// 失败保留上一次成功快照继续展示。纯内存状态，调用方负责在 UI 线程访问。
/// </summary>
public sealed class UsageQuotaCache
{
    private sealed class Entry
    {
        public UsageQuotaSnapshot? Snapshot;
        public DateTimeOffset? LastSuccessAt;
        public DateTimeOffset? LastFailureAt;
    }

    private readonly Dictionary<long, Entry> entries = new();

    public UsageQuotaSnapshot? Get(long accountId)
        => entries.TryGetValue(accountId, out var entry) ? entry.Snapshot : null;

    /// <summary>
    /// 从未尝试过可读；最近一次是失败时按失败间隔重试；最近一次成功时按成功间隔刷新。
    /// 成功后又失败的，以失败时间为准尽快补读，不被旧成功时间拖住。
    /// </summary>
    public bool ShouldRefresh(long accountId, DateTimeOffset now)
    {
        if (!entries.TryGetValue(accountId, out var entry)) return true;
        if (entry.LastFailureAt is { } failure
            && (entry.LastSuccessAt is not { } success || failure >= success))
            return now - failure >= UsageQuota.FailureRetryInterval;
        if (entry.LastSuccessAt is { } lastSuccess)
            return now - lastSuccess >= UsageQuota.RefreshInterval;
        return true;
    }

    public void RecordSuccess(long accountId, UsageQuotaSnapshot snapshot)
    {
        var entry = GetOrAdd(accountId);
        entry.Snapshot = snapshot;
        entry.LastSuccessAt = snapshot.FetchedAt;
        entry.LastFailureAt = null;
    }

    /// <summary>失败只记失败时间（短节流），旧快照原样保留。</summary>
    public void RecordFailure(long accountId, DateTimeOffset now)
        => GetOrAdd(accountId).LastFailureAt = now;

    public void Remove(long accountId) => entries.Remove(accountId);

    private Entry GetOrAdd(long accountId)
    {
        if (!entries.TryGetValue(accountId, out var entry))
            entries[accountId] = entry = new Entry();
        return entry;
    }
}
