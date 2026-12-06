namespace MuseLauncher.Core;

/// <summary>合并产物 + 本轮自动去重合并掉的账号名（幸存者名称，按处理顺序）。</summary>
public sealed record SyncMergeResult(SyncPayload Payload, IReadOnlyList<string> MergedDuplicateNames);

/// <summary>
/// 同步合并（纯逻辑，与安卓端同一规则）：
/// 按 id 取并集；账号字段取 updatedAt 大的一方；CK 独立按 ckUpdatedAt 取新；
/// 背景三字段（hasBackground/bgSha256/bgUpdatedAt）独立按 bgUpdatedAt 取新；
/// 头像三字段（hasAvatar/avatarSha256/avatarUpdatedAt）独立按 avatarUpdatedAt 取新；
/// deleted=true 是墓碑——字段胜出方带 deleted 时合并结果即墓碑。
/// 时间戳相同则本地优先（保证重复合并结果稳定）。
/// 并集之后再做防重复合并：存活记录中「名称完全相同且家里/外面代理都相同」而 id 不同的，
/// 判定为两端各建一份的同一账号——以 updatedAt 较新者为幸存者（保留其 id），
/// 字段/CK/背景/头像仍按四路时间戳从组内合并，其余转墓碑（防复发用户手工双建的场景）。
/// </summary>
public static class SyncMerger
{
    public static SyncPayload Merge(SyncPayload local, SyncPayload remote, string deviceId, long nowMs)
        => MergeWithReport(local, remote, deviceId, nowMs).Payload;

    public static SyncMergeResult MergeWithReport(SyncPayload local, SyncPayload remote, string deviceId, long nowMs)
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

        // 防重复合并（同一账号两端各建一份）：在按 id 并集之后、顺序合并之前处理。
        var mergedDuplicateNames = Deduplicate(merged.Accounts, nowMs);

        // 账号顺序：orderUpdatedAt 大的一方胜出（相同则本地优先）；双方都未提供则保持未提供。
        var orderWinner = remote.OrderUpdatedAt > local.OrderUpdatedAt ? remote : local;
        merged.AccountOrder = orderWinner.AccountOrder == null ? null : new List<string>(orderWinner.AccountOrder);
        merged.OrderUpdatedAt = Math.Max(local.OrderUpdatedAt, remote.OrderUpdatedAt);
        return new SyncMergeResult(merged, mergedDuplicateNames);
    }

    /// <summary>
    /// 存活记录按（名称、家里代理、外面代理）全等分组（大小写敏感、原文比较）：
    /// 组内有多个不同 id 时判为重复账号。幸存者 = updatedAt 最大者（并列取先出现者，
    /// 合并列表里本地记录在前，即本地优先）；幸存者的字段/CK/背景/头像按四路时间戳从组内折叠合并；
    /// 其余成员就地转墓碑（deleted=true、updatedAt=nowMs），其余字段保留原样。
    /// 返回被合并掉的账号名（幸存者名称）列表。
    /// </summary>
    private static List<string> Deduplicate(List<SyncAccountRecord> accounts, long nowMs)
    {
        var groups = new Dictionary<(string Name, string Home, string Outside), List<SyncAccountRecord>>();
        foreach (var record in accounts)
        {
            if (record.Deleted) continue;
            var key = (record.Name, record.ProxyHome, record.ProxyOutside);
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = new List<SyncAccountRecord>();
            group.Add(record);
        }

        var mergedNames = new List<string>();
        foreach (var group in groups.Values)
        {
            if (group.Count < 2) continue;
            var survivor = group[0];
            foreach (var member in group)
            {
                if (member.UpdatedAt > survivor.UpdatedAt) survivor = member;
            }
            var combined = group[0];
            for (var i = 1; i < group.Count; i++) combined = MergeFields(combined, group[i]);
            combined.Id = survivor.Id;
            combined.Deleted = false;
            foreach (var member in group)
            {
                if (ReferenceEquals(member, survivor))
                {
                    CopyFields(combined, member);
                }
                else
                {
                    member.Deleted = true;
                    member.UpdatedAt = nowMs;
                }
            }
            mergedNames.Add(combined.Name);
        }
        return mergedNames;
    }

    private static void CopyFields(SyncAccountRecord from, SyncAccountRecord to)
    {
        to.Name = from.Name;
        to.Tags = from.Tags;
        to.Avatar = from.Avatar;
        to.ProxyHome = from.ProxyHome;
        to.ProxyOutside = from.ProxyOutside;
        to.ProxyMode = from.ProxyMode;
        to.Deleted = from.Deleted;
        to.UpdatedAt = from.UpdatedAt;
        to.Ck = from.Ck;
        to.CkUpdatedAt = from.CkUpdatedAt;
        to.HasBackground = from.HasBackground;
        to.BgSha256 = from.BgSha256;
        to.BgUpdatedAt = from.BgUpdatedAt;
        to.HasAvatar = from.HasAvatar;
        to.AvatarSha256 = from.AvatarSha256;
        to.AvatarUpdatedAt = from.AvatarUpdatedAt;
    }

    /// <summary>
    /// 把期望顺序应用到现有 id 集合：期望顺序里存在于现有集合的 id 按其先后排列在前，
    /// 现有集合里未被提及的 id 按原相对顺序追加尾部；期望顺序里的未知 id（已删除/墓碑）忽略，重复 id 只取首次。
    /// </summary>
    public static List<string> ApplyAccountOrder(IReadOnlyList<string> existingIds, IReadOnlyList<string>? accountOrder)
    {
        var existing = new HashSet<string>(existingIds, StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        if (accountOrder != null)
        {
            foreach (var id in accountOrder)
            {
                if (id.Length > 0 && existing.Contains(id) && used.Add(id)) result.Add(id);
            }
        }
        foreach (var id in existingIds)
        {
            if (used.Add(id)) result.Add(id);
        }
        return result;
    }

    private static SyncAccountRecord MergeRecord(SyncAccountRecord local, SyncAccountRecord remote)
        => MergeFields(local, remote);

    /// <summary>两条记录的四路时间戳合并：字段组/CK/背景/头像各取对应时间戳大的一方（并列取 a），id 取 a。</summary>
    private static SyncAccountRecord MergeFields(SyncAccountRecord a, SyncAccountRecord b)
    {
        var fieldWinner = b.UpdatedAt > a.UpdatedAt ? b : a;
        var ckWinner = b.CkUpdatedAt > a.CkUpdatedAt ? b : a;
        var bgWinner = b.BgUpdatedAt > a.BgUpdatedAt ? b : a;
        var avatarWinner = b.AvatarUpdatedAt > a.AvatarUpdatedAt ? b : a;
        return new SyncAccountRecord
        {
            Id = a.Id,
            Name = fieldWinner.Name,
            Tags = fieldWinner.Tags,
            Avatar = fieldWinner.Avatar,
            ProxyHome = fieldWinner.ProxyHome,
            ProxyOutside = fieldWinner.ProxyOutside,
            ProxyMode = fieldWinner.ProxyMode,
            Deleted = fieldWinner.Deleted,
            UpdatedAt = Math.Max(a.UpdatedAt, b.UpdatedAt),
            Ck = ckWinner.Ck,
            CkUpdatedAt = Math.Max(a.CkUpdatedAt, b.CkUpdatedAt),
            HasBackground = bgWinner.HasBackground,
            BgSha256 = bgWinner.BgSha256,
            BgUpdatedAt = Math.Max(a.BgUpdatedAt, b.BgUpdatedAt),
            HasAvatar = avatarWinner.HasAvatar,
            AvatarSha256 = avatarWinner.AvatarSha256,
            AvatarUpdatedAt = Math.Max(a.AvatarUpdatedAt, b.AvatarUpdatedAt),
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
