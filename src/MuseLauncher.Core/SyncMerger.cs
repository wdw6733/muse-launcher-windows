namespace MuseLauncher.Core;

/// <summary>
/// 同步合并（纯逻辑，与安卓端同一规则）：
/// 按 id 取并集；账号字段取 updatedAt 大的一方；CK 独立按 ckUpdatedAt 取新；
/// 背景三字段（hasBackground/bgSha256/bgUpdatedAt）独立按 bgUpdatedAt 取新；
/// deleted=true 是墓碑——字段胜出方带 deleted 时合并结果即墓碑。
/// 时间戳相同则本地优先（保证重复合并结果稳定）。
/// </summary>
public static class SyncMerger
{
    public static SyncPayload Merge(SyncPayload local, SyncPayload remote, string deviceId, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        var remoteById = new Dictionary<string, SyncAccountRecord>(StringComparer.Ordinal);
        foreach (var record in remote.Accounts) remoteById[record.Id] = record;

        var merged = new SyncPayload
        {
            Version = 1,
            DeviceId = deviceId,
            UpdatedAt = nowMs,
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var localRecord in local.Accounts)
        {
            seen.Add(localRecord.Id);
            merged.Accounts.Add(remoteById.TryGetValue(localRecord.Id, out var remoteRecord)
                ? MergeRecord(localRecord, remoteRecord)
                : localRecord.Clone());
        }
        foreach (var remoteRecord in remote.Accounts)
        {
            if (seen.Add(remoteRecord.Id)) merged.Accounts.Add(remoteRecord.Clone());
        }
        return merged;
    }

    private static SyncAccountRecord MergeRecord(SyncAccountRecord local, SyncAccountRecord remote)
    {
        var fieldWinner = remote.UpdatedAt > local.UpdatedAt ? remote : local;
        var ckWinner = remote.CkUpdatedAt > local.CkUpdatedAt ? remote : local;
        var bgWinner = remote.BgUpdatedAt > local.BgUpdatedAt ? remote : local;
        return new SyncAccountRecord
        {
            Id = local.Id,
            Name = fieldWinner.Name,
            Tags = fieldWinner.Tags,
            Avatar = fieldWinner.Avatar,
            ProxyHome = fieldWinner.ProxyHome,
            ProxyOutside = fieldWinner.ProxyOutside,
            ProxyMode = fieldWinner.ProxyMode,
            Deleted = fieldWinner.Deleted,
            UpdatedAt = Math.Max(local.UpdatedAt, remote.UpdatedAt),
            Ck = ckWinner.Ck,
            CkUpdatedAt = Math.Max(local.CkUpdatedAt, remote.CkUpdatedAt),
            HasBackground = bgWinner.HasBackground,
            BgSha256 = bgWinner.BgSha256,
            BgUpdatedAt = Math.Max(local.BgUpdatedAt, remote.BgUpdatedAt),
        };
    }

    /// <summary>两条记录的账号字段组（不含 CK/背景）是否一致，用于判断是否需要把合并结果应用回本地账号。</summary>
    public static bool SameAccountFields(SyncAccountRecord a, SyncAccountRecord b)
        => a.Name == b.Name
           && a.Tags == b.Tags
           && a.Avatar == b.Avatar
           && a.ProxyHome == b.ProxyHome
           && a.ProxyOutside == b.ProxyOutside
           && a.ProxyMode == b.ProxyMode
           && a.Deleted == b.Deleted
           && a.UpdatedAt == b.UpdatedAt;
}
