using System.IO;
using System.Security.Cryptography;
using System.Text;
using MuseLauncher.Core;

namespace MuseLauncher;

public sealed record SyncRunResult(bool Success, string Message);

/// <summary>
/// NAS 账号同步编排（应用层薄封装；编解码/合并纯逻辑在 Core）。
/// 一轮：导出各账号 CK（仅已创建 host 的账号读得到）→ 组本地载荷 → 拉远端 → 解密 → 合并
/// → 应用到本地（导入新账号/字段/CK/背景/头像、删除墓碑账号、传背景图/头像图、清远端头像文件）
/// → 上传合并结果 → 回写本地状态。
/// 失败只记状态（store 的 syncLastError），不弹窗；手动同步由调用方按返回值反馈。
/// </summary>
internal sealed class SyncCoordinator
{
    private readonly AccountsStore store;
    private readonly Func<IReadOnlyDictionary<long, AccountWebHost>> sessionsSnapshot;
    private readonly Func<long, string> profilePath;
    private readonly Func<long, Task> invalidateSessionAsync;
    private readonly Action? onAccountsApplied;
    private readonly SemaphoreSlim runGate = new(1, 1);
    private bool trailingRequested;

    public SyncCoordinator(
        AccountsStore store,
        Func<IReadOnlyDictionary<long, AccountWebHost>> sessionsSnapshot,
        Func<long, string> profilePath,
        Func<long, Task> invalidateSessionAsync,
        Action? onAccountsApplied = null)
    {
        this.store = store;
        this.sessionsSnapshot = sessionsSnapshot;
        this.profilePath = profilePath;
        this.invalidateSessionAsync = invalidateSessionAsync;
        this.onAccountsApplied = onAccountsApplied;
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// 账号增删改保存后的自动同步触发：正在跑则记一轮尾随，绝不并发。
    /// 注意：必须从 UI 线程调用——WebView2 CookieManager 只能在 UI 线程访问，
    /// 本方法靠 await 保持调用方同步上下文，不切后台线程。
    /// </summary>
    public void TriggerBackground()
    {
        if (!store.IsSyncEnabled()) return;
        _ = TriggerAsync();
    }

    private async Task TriggerAsync()
    {
        if (!await runGate.WaitAsync(0))
        {
            trailingRequested = true;
            return;
        }
        try
        {
            await RunCoreAsync();
            while (trailingRequested)
            {
                trailingRequested = false;
                await RunCoreAsync();
            }
        }
        finally { runGate.Release(); }
    }

    /// <summary>手动/启动同步入口（与后台触发共用单飞门）。</summary>
    public async Task<SyncRunResult> RunAsync()
    {
        await runGate.WaitAsync();
        try { return await RunCoreAsync(); }
        finally { runGate.Release(); }
    }

    /// <summary>
    /// 首次启用初始化：给所有存量账号分配同步身份（不透明字符串，跨端保留），
    /// 并把 updatedAt 盖为当前时间（存量账号从此参与合并竞争）。
    /// </summary>
    public void EnsureInitialized()
    {
        if (store.IsSyncInitialized()) return;
        var now = NowMs();
        foreach (var account in store.All())
        {
            var clone = account.Clone();
            if (clone.SyncId.Length == 0) clone.SyncId = NewSyncId();
            clone.UpdatedAt = now;
            store.UpdateFromSync(clone);
        }
        store.SetSyncInitialized(true);
    }

    private static string NewSyncId() => "acc-" + Guid.NewGuid().ToString("N");

    private async Task<SyncRunResult> RunCoreAsync()
    {
        try
        {
            var result = await RunInnerAsync();
            if (result.Success) store.SetSyncLastError("");
            else store.SetSyncLastError(result.Message);
            Log.I("Sync", result.Success ? "ok" : "failed: " + result.Message);
            return result;
        }
        catch (Exception ex)
        {
            store.SetSyncLastError(ex.Message);
            Log.I("Sync", "failed: " + ex.GetType().Name + " " + ex.Message);
            return new SyncRunResult(false, ex.Message);
        }
    }

    private async Task<SyncRunResult> RunInnerAsync()
    {
        var key = store.GetSyncKey();
        if (key.Length == 0) return new SyncRunResult(false, "未设置同步口令");
        var addresses = SyncHttpClient.ParseAddresses(store.GetSyncAddresses());
        if (addresses.Count == 0) return new SyncRunResult(false, "未配置同步地址");
        var deviceId = store.GetSyncDeviceId();
        var state = SyncLocalState.FromJson(store.GetSyncLocalStateJson());
        var now = NowMs();

        var accounts = store.All().ToList();
        // 同步身份/时间戳兜底：初始化之后新建的账号在首轮同步时补齐。
        foreach (var account in accounts)
        {
            if (account.SyncId.Length > 0 && account.UpdatedAt > 0) continue;
            var clone = account.Clone();
            if (clone.SyncId.Length == 0) clone.SyncId = NewSyncId();
            if (clone.UpdatedAt == 0) clone.UpdatedAt = now;
            store.UpdateFromSync(clone);
            account.SyncId = clone.SyncId;
            account.UpdatedAt = clone.UpdatedAt;
        }

        // ---- 1. CK 导出 + 背景/头像指纹（组本地载荷） ----
        var hosts = sessionsSnapshot();
        var localRecords = new Dictionary<string, SyncAccountRecord>(StringComparer.Ordinal);
        var localBgBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var localAvatarBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            var ck = state.KnownCk.GetValueOrDefault(account.SyncId, "");
            var ckAt = account.CkUpdatedAt;
            if (hosts.TryGetValue(account.Id, out var host))
            {
                var live = await TryReadCookieHeaderAsync(host);
                if (live != null && live != ck)
                {
                    ck = live;
                    ckAt = now;
                }
            }
            var bgBytes = BackgroundStore.TryReadBytes(account.BackgroundImage);
            var bgSha = bgBytes == null ? "" : Sha256Hex(bgBytes);
            var knownSha = state.KnownBgSha.GetValueOrDefault(account.SyncId, "");
            var bgAt = bgSha == knownSha ? state.KnownBgUpdatedAt.GetValueOrDefault(account.SyncId, 0) : now;
            if (bgBytes != null) localBgBytes[account.SyncId] = bgBytes;
            var avatarBytes = AvatarStore.TryReadBytes(account.AvatarImage);
            var avatarSha = avatarBytes == null ? "" : Sha256Hex(avatarBytes);
            var knownAvatarSha = state.KnownAvatarSha.GetValueOrDefault(account.SyncId, "");
            var avatarAt = avatarSha == knownAvatarSha ? state.KnownAvatarUpdatedAt.GetValueOrDefault(account.SyncId, 0) : now;
            if (avatarBytes != null) localAvatarBytes[account.SyncId] = avatarBytes;
            localRecords[account.SyncId] = new SyncAccountRecord
            {
                Id = account.SyncId,
                Name = account.Name,
                Tags = SyncAccountRecord.TagsToSync(account.Tags),
                Avatar = account.Avatar,
                ProxyHome = account.ProxyHome,
                ProxyOutside = account.ProxyOutside,
                ProxyMode = SyncPayloadCodec.ModeToSync(account.ProxyMode),
                HasBackground = bgBytes != null,
                BgSha256 = bgSha,
                BgUpdatedAt = bgAt,
                HasAvatar = avatarBytes != null,
                AvatarSha256 = avatarSha,
                AvatarUpdatedAt = avatarAt,
                Ck = ck,
                CkUpdatedAt = ckAt,
                UpdatedAt = account.UpdatedAt,
                Deleted = false,
            };
        }

        // 本地删除检测：上轮已知、本轮不在账号列表、且尚无墓碑 → 新墓碑。
        var tombstones = state.Tombstones.ToDictionary(record => record.Id, StringComparer.Ordinal);
        var knownIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in state.KnownCk.Keys) knownIds.Add(id);
        foreach (var id in state.KnownBgSha.Keys) knownIds.Add(id);
        foreach (var id in state.KnownAvatarSha.Keys) knownIds.Add(id);
        foreach (var id in tombstones.Keys) knownIds.Add(id);
        foreach (var id in knownIds)
        {
            if (localRecords.ContainsKey(id) || tombstones.ContainsKey(id)) continue;
            tombstones[id] = new SyncAccountRecord
            {
                Id = id,
                Ck = state.KnownCk.GetValueOrDefault(id, ""),
                BgSha256 = state.KnownBgSha.GetValueOrDefault(id, ""),
                BgUpdatedAt = state.KnownBgUpdatedAt.GetValueOrDefault(id, 0),
                AvatarSha256 = state.KnownAvatarSha.GetValueOrDefault(id, ""),
                AvatarUpdatedAt = state.KnownAvatarUpdatedAt.GetValueOrDefault(id, 0),
                UpdatedAt = now,
                Deleted = true,
            };
        }

        var localPayload = new SyncPayload
        {
            DeviceId = deviceId,
            UpdatedAt = now,
            Accounts = localRecords.Values.Concat(tombstones.Values).ToList(),
            // 本地当前显示顺序（store 列表顺序即显示顺序）+ 本地顺序时间戳，参与顺序合并。
            AccountOrder = accounts.Where(account => account.SyncId.Length > 0).Select(account => account.SyncId).ToList(),
            OrderUpdatedAt = store.GetSyncOrderUpdatedAt(),
        };

        // ---- 2. 拉远端并解密 ----
        using var http = new SyncHttpClient(addresses, store.GetSyncUsername(), key);
        var remoteBytes = await http.GetAsync("/sync.bin");
        var remotePayload = new SyncPayload();
        if (remoteBytes != null)
        {
            byte[] plain;
            try { plain = SyncCrypto.Decrypt(key, remoteBytes); }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
            {
                return new SyncRunResult(false, "远端同步文件解密失败（口令不一致或文件损坏）");
            }
            remotePayload = SyncPayloadCodec.FromJson(Encoding.UTF8.GetString(plain));
        }
        var remoteById = remotePayload.Accounts.ToDictionary(record => record.Id, StringComparer.Ordinal);

        // ---- 3. 合并 ----
        var mergeReport = SyncMerger.MergeWithReport(localPayload, remotePayload, deviceId, now);
        var merged = mergeReport.Payload;
        var mergedById = merged.Accounts.ToDictionary(record => record.Id, StringComparer.Ordinal);

        // ---- 4. 应用到本地 ----
        var applied = false;
        var notes = new List<string>();
        foreach (var duplicateName in mergeReport.MergedDuplicateNames)
            notes.Add(Strings.F(nameof(Strings.SyncDedupedFmt), duplicateName));
        var bySyncId = accounts.ToDictionary(account => account.SyncId, StringComparer.Ordinal);
        foreach (var record in merged.Accounts)
        {
            if (record.Deleted)
            {
                if (!bySyncId.TryGetValue(record.Id, out var victim)) continue;
                await invalidateSessionAsync(victim.Id);
                BackgroundStore.DeleteImage(victim.BackgroundImage);
                AvatarStore.DeleteImage(victim.AvatarImage);
                store.Remove(victim.Id);
                TryDeleteProfile(victim.Id);
                applied = true;
                continue;
            }
            if (!bySyncId.TryGetValue(record.Id, out var local))
            {
                // 远端新账号：保留其同步 id 导入。
                byte[]? bgDownload = null;
                if (record.HasBackground && record.BgUpdatedAt > 0)
                    bgDownload = await TryDownloadBackground(http, record, notes);
                byte[]? avatarDownload = null;
                if (record.HasAvatar && record.AvatarUpdatedAt > 0)
                    avatarDownload = await TryDownloadAvatar(http, record, notes);
                var draft = new Account(1, record.Name.Length > 0 ? record.Name : "Muse")
                {
                    Avatar = record.Avatar.Length > 0 ? record.Avatar : "m",
                    Tags = SyncAccountRecord.TagsFromSync(record.Tags),
                    ProxyHome = record.ProxyHome,
                    ProxyOutside = record.ProxyOutside,
                    ProxyMode = SyncPayloadCodec.ModeFromSync(record.ProxyMode),
                    SyncId = record.Id,
                    UpdatedAt = record.UpdatedAt,
                    CkUpdatedAt = record.CkUpdatedAt,
                };
                var created = store.AddSynced(draft, added =>
                {
                    if (bgDownload != null)
                        added.BackgroundImage = BackgroundStore.SaveSyncedBytes(added.Id, bgDownload);
                    if (avatarDownload != null)
                        added.AvatarImage = AvatarStore.SaveSyncedBytes(added.Id, avatarDownload);
                    if (record.Ck.Length > 0)
                        TryStagePendingCredentials(added.Id, added.Name, record.Ck);
                });
                bySyncId[record.Id] = created;
                applied = true;
                continue;
            }

            // 已有账号：字段 / CK / 背景分别按合并结果回写（合并后一条 UpdateFromSync 落盘）。
            var localRecord = localRecords[record.Id];
            var updated = local.Clone();
            var dirty = false;
            if (!SyncMerger.SameAccountFields(record, localRecord))
            {
                updated.Name = record.Name.Length > 0 ? record.Name : updated.Name;
                updated.Tags = SyncAccountRecord.TagsFromSync(record.Tags);
                updated.Avatar = record.Avatar.Length > 0 ? record.Avatar : "m";
                updated.ProxyHome = record.ProxyHome;
                updated.ProxyOutside = record.ProxyOutside;
                updated.ProxyMode = SyncPayloadCodec.ModeFromSync(record.ProxyMode);
                updated.UpdatedAt = record.UpdatedAt;
                dirty = true;
            }
            if (record.CkUpdatedAt > localRecord.CkUpdatedAt && record.Ck.Length > 0 && record.Ck != localRecord.Ck)
            {
                // 远端 CK 更新：走既有粘贴 CK 的待恢复管线，下次会话重建时消费并校验。
                if (TryStagePendingCredentials(local.Id, local.Name, record.Ck))
                    Log.I("Sync", $"ck staged id={local.Id}");
                updated.CkUpdatedAt = record.CkUpdatedAt;
                dirty = true;
            }
            else if (record.CkUpdatedAt != local.CkUpdatedAt)
            {
                updated.CkUpdatedAt = record.CkUpdatedAt;
                dirty = true;
            }
            if (record.BgUpdatedAt > localRecord.BgUpdatedAt)
            {
                if (record.HasBackground)
                {
                    var downloaded = await TryDownloadBackground(http, record, notes);
                    if (downloaded != null)
                    {
                        updated.BackgroundImage = BackgroundStore.SaveSyncedBytes(local.Id, downloaded);
                        dirty = true;
                        applied = true;
                    }
                }
                else if (localRecord.HasBackground)
                {
                    BackgroundStore.DeleteImage(local.BackgroundImage);
                    updated.BackgroundImage = "";
                    dirty = true;
                    applied = true;
                }
            }
            if (record.AvatarUpdatedAt > localRecord.AvatarUpdatedAt)
            {
                if (record.HasAvatar)
                {
                    var downloaded = await TryDownloadAvatar(http, record, notes);
                    if (downloaded != null)
                    {
                        updated.AvatarImage = AvatarStore.SaveSyncedBytes(local.Id, downloaded);
                        dirty = true;
                        applied = true;
                    }
                }
                else if (localRecord.HasAvatar)
                {
                    AvatarStore.DeleteImage(local.AvatarImage);
                    updated.AvatarImage = "";
                    dirty = true;
                    applied = true;
                }
            }
            if (dirty)
            {
                store.UpdateFromSync(updated);
                bySyncId[record.Id] = updated;
                applied = true;
            }
        }

        // 账号顺序应用：胜出方提供了顺序时按其重排本地（顺序里没有的账号追加尾部、墓碑/未知 id 忽略），
        // 并把本地顺序时间戳对齐到胜出方，避免下一轮重复竞争。
        if (merged.AccountOrder != null)
        {
            if (store.ReorderBySyncIds(merged.AccountOrder)) applied = true;
            store.SetSyncOrderUpdatedAt(merged.OrderUpdatedAt);
        }

        // ---- 5. 背景/头像上传（本地胜出且远端缺失/较旧才传） ----
        foreach (var record in merged.Accounts)
        {
            if (record.Deleted || !record.HasBackground) continue;
            if (!localRecords.TryGetValue(record.Id, out var localRecord)) continue;
            if (localRecord.BgUpdatedAt != record.BgUpdatedAt) continue; // 胜出方不是本地
            var remoteRecord = remoteById.GetValueOrDefault(record.Id);
            if (remoteRecord != null && remoteRecord.BgUpdatedAt >= record.BgUpdatedAt
                && remoteRecord.BgSha256 == record.BgSha256) continue; // 远端已有同一张
            if (!localBgBytes.TryGetValue(record.Id, out var bytes)) continue;
            try { await http.PutAsync(BackgroundPath(record.Id), bytes); }
            catch (Exception ex) { notes.Add($"背景图上传失败（{record.Name}）：{ex.Message}"); }
        }
        foreach (var record in merged.Accounts)
        {
            if (record.Deleted || !record.HasAvatar) continue;
            if (!localRecords.TryGetValue(record.Id, out var localRecord)) continue;
            if (localRecord.AvatarUpdatedAt != record.AvatarUpdatedAt) continue; // 胜出方不是本地
            var remoteRecord = remoteById.GetValueOrDefault(record.Id);
            if (remoteRecord != null && remoteRecord.AvatarUpdatedAt >= record.AvatarUpdatedAt
                && remoteRecord.AvatarSha256 == record.AvatarSha256) continue; // 远端已有同一张
            if (!localAvatarBytes.TryGetValue(record.Id, out var bytes)) continue;
            try { await http.PutAsync(AvatarPath(record.Id), bytes); }
            catch (Exception ex) { notes.Add($"头像图上传失败（{record.Name}）：{ex.Message}"); }
        }

        // ---- 5b. 远端头像文件清理：合并结果为墓碑或无头像、而远端文档此前记有头像 → 删 av_ 文件。
        // 失败只记日志：文件成孤儿也无害（文档已不引用，日后重设头像会覆盖同名文件）。 ----
        foreach (var record in merged.Accounts)
        {
            if (!record.Deleted && record.HasAvatar) continue;
            var remoteRecord = remoteById.GetValueOrDefault(record.Id);
            if (remoteRecord == null || !remoteRecord.HasAvatar) continue;
            try { await http.DeleteAsync(AvatarPath(record.Id)); }
            catch (Exception ex) { Log.I("Sync", "avatar remote delete failed: " + ex.GetType().Name); }
        }

        // ---- 6. 上传合并结果 ----
        var mergedJson = SyncPayloadCodec.ToJson(merged);
        await http.PutAsync("/sync.bin", SyncCrypto.Encrypt(key, Encoding.UTF8.GetBytes(mergedJson)));

        // ---- 7. 回写本地状态与时间戳 ----
        var newState = new SyncLocalState();
        foreach (var record in merged.Accounts)
        {
            if (record.Deleted)
            {
                newState.Tombstones.Add(record);
                continue;
            }
            newState.KnownCk[record.Id] = record.Ck;
            newState.KnownBgSha[record.Id] = record.BgSha256;
            newState.KnownBgUpdatedAt[record.Id] = record.BgUpdatedAt;
            newState.KnownAvatarSha[record.Id] = record.AvatarSha256;
            newState.KnownAvatarUpdatedAt[record.Id] = record.AvatarUpdatedAt;
        }
        store.SetSyncLocalStateJson(newState.ToJson());
        foreach (var account in store.All())
        {
            if (!mergedById.TryGetValue(account.SyncId, out var record) || record.Deleted) continue;
            if (account.CkUpdatedAt == record.CkUpdatedAt && account.UpdatedAt == record.UpdatedAt) continue;
            var clone = account.Clone();
            clone.CkUpdatedAt = record.CkUpdatedAt;
            clone.UpdatedAt = record.UpdatedAt;
            store.UpdateFromSync(clone);
        }
        store.SetSyncLastAt(now);
        if (applied) onAccountsApplied?.Invoke();
        return new SyncRunResult(true, notes.Count > 0 ? "同步完成（" + string.Join("；", notes) + "）" : "同步完成");
    }

    private static string BackgroundPath(string syncId) => "/bg_" + Uri.EscapeDataString(syncId) + ".jpg";

    private static string AvatarPath(string syncId) => "/av_" + Uri.EscapeDataString(syncId) + ".png";

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private async Task<byte[]?> TryDownloadBackground(SyncHttpClient http, SyncAccountRecord record, List<string> notes)
    {
        try
        {
            var bytes = await http.GetAsync(BackgroundPath(record.Id));
            if (bytes == null) return null;
            if (record.BgSha256.Length > 0 && Sha256Hex(bytes) != record.BgSha256)
            {
                notes.Add($"背景图校验不一致，已跳过（{record.Name}）");
                return null;
            }
            return bytes;
        }
        catch (Exception ex)
        {
            notes.Add($"背景图下载失败（{record.Name}）：{ex.Message}");
            return null;
        }
    }

    private async Task<byte[]?> TryDownloadAvatar(SyncHttpClient http, SyncAccountRecord record, List<string> notes)
    {
        try
        {
            var bytes = await http.GetAsync(AvatarPath(record.Id));
            if (bytes == null) return null;
            if (record.AvatarSha256.Length > 0 && Sha256Hex(bytes) != record.AvatarSha256)
            {
                notes.Add($"头像图校验不一致，已跳过（{record.Name}）");
                return null;
            }
            return bytes;
        }
        catch (Exception ex)
        {
            notes.Add($"头像图下载失败（{record.Name}）：{ex.Message}");
            return null;
        }
    }

    /// <summary>把远端 CK 写进该账号档案的待恢复文件（与粘贴 CK 完全同一条管线）。成功返回 true。</summary>
    private bool TryStagePendingCredentials(long accountId, string accountName, string cookieHeader)
    {
        try
        {
            var cookies = CookieHeaderParser.Parse(cookieHeader);
            if (cookies.Count == 0) return false;
            var profile = profilePath(accountId);
            if (PendingCredentials.Exists(profile)) PendingCredentials.Delete(profile);
            PendingCredentials.Write(profile, new CredentialAccount
            {
                Name = accountName,
                CookiesCaptured = true,
                Cookies = cookies,
            });
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.I("Sync", "ck stage failed: " + ex.GetType().Name);
            return false;
        }
    }

    private void TryDeleteProfile(long accountId)
    {
        try
        {
            var profile = profilePath(accountId);
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 档案目录被占用时留待下次启动清理，账号本身已删除、ID 不会复用。
            Log.I("Sync", "profile delete deferred: " + ex.GetType().Name);
        }
    }

    /// <summary>读一个已创建 host 的 muse.ai Cookie 串；无 hatch_sess / 读不到返回 null（不报错）。</summary>
    private static async Task<string?> TryReadCookieHeaderAsync(AccountWebHost host)
    {
        try
        {
            var cookies = await host.Core.CookieManager.GetCookiesAsync("https://muse.ai/")
                .WaitAsync(TimeSpan.FromSeconds(5));
            var museCookies = cookies
                .Where(cookie => (cookie.Domain ?? "").EndsWith("muse.ai", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (!museCookies.Any(cookie => cookie.Name == CookieProbe.AuthCookieName)) return null;
            return string.Join("; ", museCookies.Select(cookie => cookie.Name + "=" + cookie.Value));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
