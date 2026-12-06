namespace MuseLauncher.Core;

/// <summary>
/// 每账号额度缓存与刷新节流：成功/失败都记一次尝试时间，30 分钟内（UsageQuota.RefreshInterval）
/// 不再重复读取；失败保留上一次成功快照继续展示。纯内存状态，调用方负责在 UI 线程访问。
/// </summary>
public sealed class UsageQuotaCache
{
    private sealed class Entry
    {
        public UsageQuotaSnapshot? Snapshot;
        public DateTimeOffset? LastAttemptAt;
    }

    private readonly Dictionary<long, Entry> entries = new();

    public UsageQuotaSnapshot? Get(long accountId)
        => entries.TryGetValue(accountId, out var entry) ? entry.Snapshot : null;

    /// <summary>从未尝试过、或距上次尝试已超过刷新间隔，才允许再读一次。</summary>
    public bool ShouldRefresh(long accountId, DateTimeOffset now)
        => !entries.TryGetValue(accountId, out var entry)
           || entry.LastAttemptAt is not { } last
           || now - last >= UsageQuota.RefreshInterval;

    public void RecordSuccess(long accountId, UsageQuotaSnapshot snapshot)
    {
        var entry = GetOrAdd(accountId);
        entry.Snapshot = snapshot;
        entry.LastAttemptAt = snapshot.FetchedAt;
    }

    /// <summary>失败只记尝试时间（进入节流），旧快照原样保留。</summary>
    public void RecordFailure(long accountId, DateTimeOffset now)
        => GetOrAdd(accountId).LastAttemptAt = now;

    public void Remove(long accountId) => entries.Remove(accountId);

    private Entry GetOrAdd(long accountId)
    {
        if (!entries.TryGetValue(accountId, out var entry))
            entries[accountId] = entry = new Entry();
        return entry;
    }
}
