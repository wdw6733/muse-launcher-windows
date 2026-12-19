using System.Security.Cryptography;
using System.Text;

namespace MuseLauncher.Core;

/// <summary>保存候选成功后才发布账号快照，ID 不复用，文件损坏不能静默当作首次运行。</summary>
public sealed class AccountsStore
{
    private readonly object gate = new();
    private readonly IKeyValueStore prefs;
    private readonly Func<long, bool> isIdReserved;
    private List<Account> accounts = new();
    private long nextId = 1;
    private long currentId = -1;
    private string? loadNotice;

    public AccountsStore(IKeyValueStore store, Func<long, bool>? isIdReserved = null)
    {
        prefs = store;
        this.isIdReserved = isIdReserved ?? (_ => false);
        Load();
    }

    public void Reload() { lock (gate) Load(); }

    private void Load()
    {
        var notice = (prefs as IStoreLoadNotice)?.TakeLoadNotice();
        var raw = prefs.GetString("list", "[]");
        var parsed = AccountJsonCodec.FromJsonOrNull(raw, out var skipped);
        if (parsed == null)
        {
            var backup = AccountJsonCodec.FromJsonOrNull(prefs.GetString("list_prev", null), out skipped);
            if (backup == null) throw new StoreLoadException("账号列表与历史备份均无法解析，停止修改账号数据");
            var values = new Dictionary<string, object?>
            {
                ["list"] = AccountJsonCodec.ToJson(backup),
                ["list_corrupt"] = raw,
            };
            prefs.PutAll(values);
            parsed = backup;
            notice = "recovered";
        }
        if (skipped)
        {
            prefs.PutString("list_corrupt", raw);
            notice ??= "corrupt";
        }
        var persistedNext = prefs.GetLong("nextId", 1);
        var largest = parsed.Count == 0 ? 0 : parsed.Max(account => account.Id);
        if (largest == long.MaxValue) throw new StoreLoadException("账号 ID 已到上限，无法安全分配新环境");
        var correctedNext = Math.Max(largest + 1, Math.Max(1, persistedNext));
        if (correctedNext != persistedNext) notice ??= "corrupt";
        var loadedCurrent = prefs.GetLong("currentId", -1);
        if (!parsed.Any(account => account.Id == loadedCurrent)) loadedCurrent = parsed.Count == 0 ? -1 : parsed[0].Id;
        accounts = parsed;
        nextId = correctedNext;
        currentId = loadedCurrent;
        loadNotice = notice;
    }

    private void Persist(List<Account> candidate, long candidateNext, long candidateCurrent)
    {
        var json = AccountJsonCodec.ToJson(candidate) ?? throw new InvalidDataException("账号序列化失败");
        var values = new Dictionary<string, object?>
        {
            ["list"] = json,
            ["nextId"] = candidateNext,
            ["currentId"] = candidateCurrent,
        };
        var previous = prefs.GetString("list", null);
        if (AccountJsonCodec.FromJsonOrNull(previous) != null) values["list_prev"] = previous;
        prefs.PutAll(values);
        accounts = candidate;
        nextId = candidateNext;
        currentId = candidateCurrent;
    }

    public void Save() { lock (gate) Persist(accounts.Select(account => account.Clone()).ToList(), nextId, currentId); }
    public string? TakeLoadNotice()
    {
        lock (gate)
        {
            var notice = loadNotice;
            loadNotice = null;
            return notice;
        }
    }
    public IReadOnlyList<Account> All() { lock (gate) return accounts.Select(account => account.Clone()).ToArray(); }
    public Account? FindById(long id) { lock (gate) return accounts.FirstOrDefault(account => account.Id == id)?.Clone(); }
    public long GetCurrentId() { lock (gate) return currentId; }

    public Account AddDefault() => AddDefault(null);

    public Account AddDefault(string? inheritProxy, bool inheritForceProxy = false)
    {
        lock (gate)
        {
            var id = nextId;
            while (accounts.Any(account => account.Id == id) || isIdReserved(id))
            {
                if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                id = checked(id + 1);
            }
            if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
            var added = new Account(id, "Muse " + id)
            {
                Proxy = inheritProxy ?? "",
                ForceProxy = inheritForceProxy,
            };
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate.Add(added);
            Persist(candidate, checked(id + 1), id);
            return added.Clone();
        }
    }

    /// <summary>新建账号并继承来源账号的完整代理配置（双地址 + 模式 + 强制走代理）。</summary>
    public Account AddInheriting(Account? source)
    {
        if (source == null) return AddDefault();
        var added = AddDefault(source.Proxy, source.ForceProxy);
        var draft = added.Clone();
        draft.ProxyHome = source.ProxyHome;
        draft.ProxyOutside = source.ProxyOutside;
        draft.ProxyMode = source.ProxyMode;
        Update(draft);
        return FindById(added.Id) ?? draft;
    }

    public IReadOnlyList<Account> AppendImported(IReadOnlyList<Account> drafts, Action<IReadOnlyList<Account>>? prepare = null)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        lock (gate)
        {
            if (drafts.Count > 200) throw new ArgumentOutOfRangeException(nameof(drafts), "单次最多导入 200 个账号");
            if (drafts.Count == 0) return Array.Empty<Account>();

            var candidateNext = nextId;
            var added = new List<Account>(drafts.Count);
            foreach (var draft in drafts)
            {
                ArgumentNullException.ThrowIfNull(draft);
                var id = candidateNext;
                while (accounts.Any(account => account.Id == id) || isIdReserved(id))
                {
                    if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                    id = checked(id + 1);
                }
                if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                added.Add(new Account(id, draft.Name)
                {
                    Avatar = draft.Avatar,
                    AvatarImage = draft.AvatarImage,
                    Proxy = draft.Proxy,
                    ProxyHome = draft.ProxyHome,
                    ProxyOutside = draft.ProxyOutside,
                    ProxyMode = draft.ProxyMode,
                    ForceProxy = draft.ForceProxy,
                    Tags = new List<string>(draft.Tags),
                    Logged = false,
                });
                candidateNext = checked(id + 1);
            }

            var candidate = accounts.Select(account => account.Clone()).ToList();
            var candidateCurrent = accounts.Count == 0 ? added[0].Id : currentId;
            prepare?.Invoke(added.AsReadOnly());
            // prepare 可以保留这些草稿的引用，发布前再次深拷贝，且导入不携带登录态。
            added = added.Select(account =>
            {
                var clone = account.Clone();
                clone.Logged = false;
                return clone;
            }).ToList();
            candidate.AddRange(added);
            Persist(candidate, candidateNext, candidateCurrent);
            return added.Select(account => account.Clone()).ToArray();
        }
    }

    public void Move(long id, long targetId, bool after)
    {
        lock (gate)
        {
            var candidate = accounts.Select(account => account.Clone()).ToList();
            var index = candidate.FindIndex(account => account.Id == id);
            var targetIndex = candidate.FindIndex(account => account.Id == targetId);
            if (index < 0) throw new ArgumentOutOfRangeException(nameof(id));
            if (targetIndex < 0) throw new ArgumentOutOfRangeException(nameof(targetId));
            if (id == targetId) return;

            var insertionIndex = targetIndex + (after ? 1 : 0);
            if (index < insertionIndex) insertionIndex--;
            if (insertionIndex == index) return;

            var moved = candidate[index];
            candidate.RemoveAt(index);
            candidate.Insert(insertionIndex, moved);
            Persist(candidate, nextId, currentId);
        }
    }

    public void Update(Account updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        lock (gate)
        {
            var candidate = accounts.Select(account => account.Clone()).ToList();
            var index = candidate.FindIndex(account => account.Id == updated.Id);
            if (index < 0) throw new InvalidOperationException("账号已不存在");
            var replacement = updated.Clone();
            replacement.Logged = candidate[index].Logged;
            // 本地编辑即一次修改：盖上当前时间，同步合并时才能胜过远端旧副本。
            replacement.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            candidate[index] = replacement;
            Persist(candidate, nextId, currentId);
        }
    }

    /// <summary>同步专用更新：原样采用传入的时间戳（不盖当前时间），避免合并结果回写造成时间戳反馈循环。</summary>
    public void UpdateFromSync(Account updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        lock (gate)
        {
            var candidate = accounts.Select(account => account.Clone()).ToList();
            var index = candidate.FindIndex(account => account.Id == updated.Id);
            if (index < 0) throw new InvalidOperationException("账号已不存在");
            var replacement = updated.Clone();
            replacement.Logged = candidate[index].Logged;
            candidate[index] = replacement;
            Persist(candidate, nextId, currentId);
        }
    }

    /// <summary>
    /// 同步导入新账号：分配新的本地数字 ID，但完整保留草稿的同步身份（SyncId）、
    /// 背景图与时间戳。prepare 在落盘前调用（建档案目录、写待恢复 CK 等），与凭证导入同一套路。
    /// </summary>
    public Account AddSynced(Account draft, Action<Account>? prepare = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        lock (gate)
        {
            var id = nextId;
            while (accounts.Any(account => account.Id == id) || isIdReserved(id))
            {
                if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
                id = checked(id + 1);
            }
            if (id == long.MaxValue) throw new InvalidOperationException("账号 ID 已耗尽");
            var added = new Account(id, draft.Name)
            {
                Avatar = draft.Avatar,
                AvatarImage = draft.AvatarImage,
                BackgroundImage = draft.BackgroundImage,
                Proxy = draft.Proxy,
                ProxyHome = draft.ProxyHome,
                ProxyOutside = draft.ProxyOutside,
                ProxyMode = draft.ProxyMode,
                ForceProxy = draft.ForceProxy,
                Tags = new List<string>(draft.Tags),
                SyncId = draft.SyncId,
                UpdatedAt = draft.UpdatedAt,
                CkUpdatedAt = draft.CkUpdatedAt,
                Logged = false,
            };
            prepare?.Invoke(added);
            var published = added.Clone();
            published.Logged = false;
            var candidate = accounts.Select(account => account.Clone()).ToList();
            candidate.Add(published);
            var candidateCurrent = accounts.Count == 0 ? id : currentId;
            Persist(candidate, checked(id + 1), candidateCurrent);
            return published.Clone();
        }
    }

    public void Rename(long id, string name)
    {
        lock (gate)
        {
            var account = FindById(id);
            if (account == null) return;
            account.Name = name;
            Update(account);
        }
    }

    public void Remove(long id)
    {
        lock (gate)
        {
            if (!accounts.Any(account => account.Id == id)) return;
            var candidate = accounts.Where(account => account.Id != id).Select(account => account.Clone()).ToList();
            var selected = currentId == id ? candidate.FirstOrDefault()?.Id ?? -1 : currentId;
            Persist(candidate, nextId, selected);
        }
    }

    public void SetCurrent(long id)
    {
        lock (gate)
        {
            if (!accounts.Any(account => account.Id == id)) throw new ArgumentOutOfRangeException(nameof(id));
            if (id == currentId) return;
            prefs.PutLong("currentId", id);
            currentId = id;
        }
    }

    public void SetLogged(long id, bool logged)
    {
        lock (gate)
        {
            var account = accounts.FirstOrDefault(account => account.Id == id);
            if (account != null) account.Logged = logged;
        }
    }

    public bool IsFullscreen() { lock (gate) return prefs.GetBoolean("fullscreen", false); }
    public void SetFullscreen(bool value) { lock (gate) prefs.PutBoolean("fullscreen", value); }

    public bool IsDarkTheme() { lock (gate) return prefs.GetBoolean("darkTheme", true); }
    public void SetDarkTheme(bool value) { lock (gate) prefs.PutBoolean("darkTheme", value); }

    public string GetDownloadDirectory() { lock (gate) return (prefs.GetString("downloadDir", "") ?? "").Trim(); }
    public void SetDownloadDirectory(string? path) { lock (gate) prefs.PutString("downloadDir", (path ?? "").Trim()); }

    public long GetLastUpdateCheckAt() { lock (gate) return prefs.GetLong("lastUpdateCheckAt", 0); }
    public void SetLastUpdateCheckAt(long unixMs) { lock (gate) prefs.PutLong("lastUpdateCheckAt", unixMs); }

    public bool IsAutoApproveEnabled() => GetAutoApproveLevel() > AutoApproveHelper.LevelOff;
    public void SetAutoApproveEnabled(bool value) => SetAutoApproveLevel(value ? AutoApproveHelper.LevelForeground : AutoApproveHelper.LevelOff);

    public int GetAutoApproveLevel()
    {
        lock (gate)
        {
            var stored = prefs.GetLong("autoApproveLevel", -1);
            if (stored >= 0) return AutoApproveHelper.ClampLevel((int)stored);
            return prefs.GetBoolean("autoApprove", false) ? AutoApproveHelper.LevelForeground : AutoApproveHelper.LevelOff;
        }
    }

    public void SetAutoApproveLevel(int level)
    {
        lock (gate)
        {
            var clamped = AutoApproveHelper.ClampLevel(level);
            prefs.PutLong("autoApproveLevel", clamped);
            prefs.PutBoolean("autoApprove", clamped > AutoApproveHelper.LevelOff);
        }
    }

    // ---------- 客户端登录锁（默认开启，默认账号 admin / admin） ----------

    public bool IsLoginEnabled() { lock (gate) return prefs.GetBoolean("loginEnabled", true); }
    public void SetLoginEnabled(bool value)
    {
        lock (gate)
        {
            prefs.PutBoolean("loginEnabled", value);
            if (!value) prefs.PutLong("loginPassedAt", 0);
        }
    }

    // 登录免验：通过后 30 天内打开不再重复登录；改密码后失效
    public void MarkLoginPassed(long unixMs) { lock (gate) prefs.PutLong("loginPassedAt", unixMs); }

    public bool IsLoginRemembered(long unixMs)
    {
        lock (gate)
        {
            var at = prefs.GetLong("loginPassedAt", 0);
            return at > 0 && unixMs >= at && unixMs - at < 30L * 24 * 3600 * 1000;
        }
    }

    public string GetLoginUsername()
    {
        lock (gate)
        {
            var user = (prefs.GetString("loginUsername", "") ?? "").Trim();
            return user.Length == 0 ? "admin" : user;
        }
    }

    public void SetLoginCredentials(string? username, string? password)
    {
        lock (gate)
        {
            var user = (username ?? "").Trim();
            if (user.Length > 0) prefs.PutString("loginUsername", user);
            if (!string.IsNullOrEmpty(password))
            {
                prefs.PutString("loginPasswordHash", HashLoginPassword(password));
                prefs.PutLong("loginPassedAt", 0);
            }
        }
    }

    public bool VerifyLogin(string? username, string? password)
    {
        lock (gate)
        {
            if (!string.Equals((username ?? "").Trim(), GetLoginUsername(), StringComparison.Ordinal)) return false;
            var stored = prefs.GetString("loginPasswordHash", "") ?? "";
            if (stored.Length == 0) stored = HashLoginPassword("admin");
            return string.Equals(stored, HashLoginPassword(password ?? ""), StringComparison.Ordinal);
        }
    }

    private static string HashLoginPassword(string password)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("MuseLauncherLogin|" + password)));

    /// <summary>PMO 编排服务（本机 loopback RPC）。默认关闭，令牌/密钥在 Orchestration 目录下生成。</summary>
    public bool IsOrchestrationEnabled() { lock (gate) return prefs.GetBoolean("orchestrationEnabled", false); }
    public void SetOrchestrationEnabled(bool value) { lock (gate) prefs.PutBoolean("orchestrationEnabled", value); }

    public const int DefaultOrchestrationPort = 47615;

    public int GetOrchestrationPort()
    {
        lock (gate)
        {
            var stored = prefs.GetLong("orchestrationPort", DefaultOrchestrationPort);
            return (int)Math.Clamp(stored, 1024, 65535);
        }
    }

    public void SetOrchestrationPort(int port)
    {
        lock (gate) prefs.PutLong("orchestrationPort", Math.Clamp(port, 1024, 65535));
    }

    public bool IsTaskBoardEnabled() { lock (gate) return prefs.GetBoolean("taskBoardEnabled", false); }
    public void SetTaskBoardEnabled(bool value) { lock (gate) prefs.PutBoolean("taskBoardEnabled", value); }

    /// <summary>任务完成提示音（默认开启；与任务面板共用同一任务探针的 completed 事件）。</summary>
    public bool IsCompletionSoundEnabled() { lock (gate) return prefs.GetBoolean("completionSoundEnabled", true); }
    public void SetCompletionSoundEnabled(bool value) { lock (gate) prefs.PutBoolean("completionSoundEnabled", value); }

    public string GetLanguage() { lock (gate) return LanguageHelper.Normalize(prefs.GetString("language", LanguageHelper.System)); }
    public void SetLanguage(string? language) { lock (gate) prefs.PutString("language", LanguageHelper.Normalize(language)); }

    // ---------- NAS 账号同步设置 ----------

    /// <summary>同步基地址默认值：空——不预置任何服务器地址，全新安装时由用户在设置里填自己的 NAS 地址；本地已保存过地址的用户继续用已存值。</summary>
    public const string DefaultSyncAddresses = "";

    public bool IsSyncEnabled() { lock (gate) return prefs.GetBoolean("syncEnabled", false); }
    public void SetSyncEnabled(bool value) { lock (gate) prefs.PutBoolean("syncEnabled", value); }

    /// <summary>同步口令：一物两用——既是 MLSYNC1 加密口令，也是 NAS 传输的 Basic Auth 密码。</summary>
    public string GetSyncKey() { lock (gate) return prefs.GetString("syncKey", "") ?? ""; }
    public void SetSyncKey(string? key) { lock (gate) prefs.PutString("syncKey", (key ?? "").Trim()); }

    /// <summary>NAS 传输 Basic Auth 用户名默认值：从未存过用户名（或存了空）时回退此值，保证老用户升级后连接行为与写死时完全一致。</summary>
    public const string DefaultSyncUsername = "muse";

    /// <summary>同步用户名（NAS 传输 Basic Auth 用）：存了就用存的（去空白后非空），未存/存空回退 DefaultSyncUsername。</summary>
    public string GetSyncUsername()
    {
        lock (gate)
        {
            var stored = (prefs.GetString("syncUsername", "") ?? "").Trim();
            return stored.Length > 0 ? stored : DefaultSyncUsername;
        }
    }
    public void SetSyncUsername(string? username) { lock (gate) prefs.PutString("syncUsername", (username ?? "").Trim()); }

    public string GetSyncAddresses() { lock (gate) return prefs.GetString("syncAddresses", DefaultSyncAddresses) ?? DefaultSyncAddresses; }
    public void SetSyncAddresses(string? addresses) { lock (gate) prefs.PutString("syncAddresses", (addresses ?? "").Trim()); }

    // ---------- CEO 平台入口 ----------

    /// <summary>CEO 平台地址：存了就用存的（去空白后非空），未存/存空回退 CeoPlatformHelper.DefaultUrl。</summary>
    public string GetCeoPlatformUrl()
    {
        lock (gate) return CeoPlatformHelper.Normalize(prefs.GetString("ceoPlatformUrl", ""));
    }
    public void SetCeoPlatformUrl(string? url) { lock (gate) prefs.PutString("ceoPlatformUrl", (url ?? "").Trim()); }

    /// <summary>本机同步身份（写入同步文件 deviceId），首次读取时生成并持久化。</summary>
    public string GetSyncDeviceId()
    {
        lock (gate)
        {
            var existing = prefs.GetString("syncDeviceId", "");
            if (!string.IsNullOrWhiteSpace(existing)) return existing;
            var created = "win-" + Guid.NewGuid().ToString("N");
            prefs.PutString("syncDeviceId", created);
            return created;
        }
    }

    /// <summary>是否已完成首次启用初始化（给存量账号盖时间戳、分配同步身份）。</summary>
    public bool IsSyncInitialized() { lock (gate) return prefs.GetBoolean("syncInitialized", false); }
    public void SetSyncInitialized(bool value) { lock (gate) prefs.PutBoolean("syncInitialized", value); }

    public long GetSyncLastAt() { lock (gate) return prefs.GetLong("syncLastAt", 0); }
    public void SetSyncLastAt(long unixMs) { lock (gate) prefs.PutLong("syncLastAt", unixMs); }

    public string GetSyncLastError() { lock (gate) return prefs.GetString("syncLastError", "") ?? ""; }
    public void SetSyncLastError(string? error) { lock (gate) prefs.PutString("syncLastError", error ?? ""); }

    /// <summary>本地同步状态 JSON（SyncLocalState：已知 CK/背景指纹 + 墓碑）。</summary>
    public string GetSyncLocalStateJson() { lock (gate) return prefs.GetString("syncLocalState", "") ?? ""; }
    public void SetSyncLocalStateJson(string? json) { lock (gate) prefs.PutString("syncLocalState", json ?? ""); }

    /// <summary>本地账号顺序最后一次变更时间（毫秒）：本地拖动时盖当前时间，同步应用远端顺序时改为胜出方的时间戳。</summary>
    public long GetSyncOrderUpdatedAt() { lock (gate) return prefs.GetLong("syncOrderUpdatedAt", 0); }
    public void SetSyncOrderUpdatedAt(long unixMs) { lock (gate) prefs.PutLong("syncOrderUpdatedAt", unixMs); }

    /// <summary>
    /// 按同步顺序（syncId 序列）重排本地账号：顺序里没有的账号按原相对顺序追加尾部，未知 id 忽略。
    /// 顺序无变化时不落盘并返回 false。
    /// </summary>
    public bool ReorderBySyncIds(IReadOnlyList<string> orderedSyncIds)
    {
        lock (gate)
        {
            var currentIds = accounts.Where(account => account.SyncId.Length > 0).Select(account => account.SyncId).ToList();
            var reorderedIds = SyncMerger.ApplyAccountOrder(currentIds, orderedSyncIds);
            if (reorderedIds.SequenceEqual(currentIds)) return false;
            var bySyncId = new Dictionary<string, Account>(StringComparer.Ordinal);
            foreach (var account in accounts)
                if (account.SyncId.Length > 0) bySyncId[account.SyncId] = account;
            var candidate = new List<Account>();
            foreach (var id in reorderedIds) candidate.Add(bySyncId[id].Clone());
            candidate.AddRange(accounts.Where(account => account.SyncId.Length == 0).Select(account => account.Clone()));
            Persist(candidate, nextId, currentId);
            return true;
        }
    }
}
