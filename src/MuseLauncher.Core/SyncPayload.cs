using System.Text.Encodings.Web;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>同步文件里的一条账号记录（与安卓端同一 JSON 结构）。id 是不透明字符串（跨端身份）。</summary>
public sealed class SyncAccountRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>标签原文（逗号分隔字符串，与夹具一致）。</summary>
    public string Tags { get; set; } = "";
    public string Avatar { get; set; } = "";
    public string ProxyHome { get; set; } = "";
    public string ProxyOutside { get; set; } = "";
    public string ProxyMode { get; set; } = "auto";
    public bool HasBackground { get; set; }
    public string BgSha256 { get; set; } = "";
    public long BgUpdatedAt { get; set; }
    /// <summary>是否有自定义图片头像（字节走独立文件 av_&lt;id&gt;.png，与背景图同机制）。</summary>
    public bool HasAvatar { get; set; }
    public string AvatarSha256 { get; set; } = "";
    public long AvatarUpdatedAt { get; set; }
    public string Ck { get; set; } = "";
    public long CkUpdatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public bool Deleted { get; set; }

    public SyncAccountRecord Clone() => new()
    {
        Id = Id,
        Name = Name,
        Tags = Tags,
        Avatar = Avatar,
        ProxyHome = ProxyHome,
        ProxyOutside = ProxyOutside,
        ProxyMode = ProxyMode,
        HasBackground = HasBackground,
        BgSha256 = BgSha256,
        BgUpdatedAt = BgUpdatedAt,
        HasAvatar = HasAvatar,
        AvatarSha256 = AvatarSha256,
        AvatarUpdatedAt = AvatarUpdatedAt,
        Ck = Ck,
        CkUpdatedAt = CkUpdatedAt,
        UpdatedAt = UpdatedAt,
        Deleted = Deleted,
    };

    /// <summary>本地标签列表 → 同步字符串（逗号连接）。</summary>
    public static string TagsToSync(IReadOnlyList<string> tags)
        => string.Join(",", tags.Select(tag => tag.Trim()).Where(tag => tag.Length > 0));

    /// <summary>同步字符串 → 本地标签列表（兼容半角/全角逗号）。</summary>
    public static List<string> TagsFromSync(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return result;
        foreach (var part in raw.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var tag = part.Trim();
            if (tag.Length > 0 && !result.Contains(tag)) result.Add(tag);
        }
        return result;
    }
}

/// <summary>同步文件明文（UTF-8 JSON）。</summary>
public sealed class SyncPayload
{
    public int Version { get; set; } = 1;
    public string DeviceId { get; set; } = "";
    public long UpdatedAt { get; set; }
    public List<SyncAccountRecord> Accounts { get; set; } = new();

    /// <summary>账号显示顺序（syncId 序列，可选）：null = 本端未提供（旧文档），合并与应用时按未提供处理。</summary>
    public List<string>? AccountOrder { get; set; }

    /// <summary>顺序最后一次变更时间（毫秒）；合并时大的一方的 AccountOrder 胜出。</summary>
    public long OrderUpdatedAt { get; set; }
}

/// <summary>同步明文 JSON 编解码。字段名与协议规格逐字一致；解析宽容（缺字段给缺省），序列化严格。</summary>
public static class SyncPayloadCodec
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Dictionary<string, object?> RecordToDictionary(SyncAccountRecord record) => new()
    {
        ["id"] = record.Id,
        ["name"] = record.Name,
        ["tags"] = record.Tags,
        ["avatar"] = record.Avatar,
        ["proxyHome"] = record.ProxyHome,
        ["proxyOutside"] = record.ProxyOutside,
        ["proxyMode"] = record.ProxyMode,
        ["hasBackground"] = record.HasBackground,
        ["bgSha256"] = record.BgSha256,
        ["bgUpdatedAt"] = record.BgUpdatedAt,
        ["hasAvatar"] = record.HasAvatar,
        ["avatarSha256"] = record.AvatarSha256,
        ["avatarUpdatedAt"] = record.AvatarUpdatedAt,
        ["ck"] = record.Ck,
        ["ckUpdatedAt"] = record.CkUpdatedAt,
        ["updatedAt"] = record.UpdatedAt,
        ["deleted"] = record.Deleted,
    };

    public static string ToJson(SyncPayload payload)
    {
        var root = new Dictionary<string, object?>
        {
            ["version"] = payload.Version,
            ["deviceId"] = payload.DeviceId,
            ["updatedAt"] = payload.UpdatedAt,
            ["accounts"] = payload.Accounts.Select(RecordToDictionary).ToList(),
        };
        // 顺序字段成对写出：未提供顺序（旧行为）时整对省略，保持旧文档形态。
        if (payload.AccountOrder != null)
        {
            root["accountOrder"] = payload.AccountOrder.ToList();
            root["orderUpdatedAt"] = payload.OrderUpdatedAt;
        }
        return JsonSerializer.Serialize(root, WriteOptions);
    }

    public static SyncPayload FromJson(string raw)
    {
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("同步明文不是 JSON 对象");
        var payload = new SyncPayload
        {
            Version = GetInt(root, "version", 1),
            DeviceId = GetString(root, "deviceId"),
            UpdatedAt = GetLong(root, "updatedAt"),
        };
        if (root.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in accounts.EnumerateArray())
            {
                var record = RecordFromElement(item);
                if (record != null) payload.Accounts.Add(record);
            }
        }
        if (root.TryGetProperty("accountOrder", out var order) && order.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in order.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var id = item.GetString() ?? "";
                if (id.Length > 0 && !list.Contains(id)) list.Add(id);
            }
            payload.AccountOrder = list;
            payload.OrderUpdatedAt = GetLong(root, "orderUpdatedAt");
        }
        return payload;
    }

    /// <summary>解析一条账号记录 JSON 对象；id 为空返回 null。</summary>
    public static SyncAccountRecord? RecordFromElement(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var id = GetString(item, "id");
        if (id.Length == 0) return null;
        return new SyncAccountRecord
        {
            Id = id,
            Name = GetString(item, "name"),
            Tags = GetString(item, "tags"),
            Avatar = GetString(item, "avatar"),
            ProxyHome = GetString(item, "proxyHome"),
            ProxyOutside = GetString(item, "proxyOutside"),
            ProxyMode = NormalizeMode(GetString(item, "proxyMode")),
            HasBackground = GetBool(item, "hasBackground"),
            BgSha256 = GetString(item, "bgSha256"),
            BgUpdatedAt = GetLong(item, "bgUpdatedAt"),
            HasAvatar = GetBool(item, "hasAvatar"),
            AvatarSha256 = GetString(item, "avatarSha256"),
            AvatarUpdatedAt = GetLong(item, "avatarUpdatedAt"),
            Ck = GetString(item, "ck"),
            CkUpdatedAt = GetLong(item, "ckUpdatedAt"),
            UpdatedAt = GetLong(item, "updatedAt"),
            Deleted = GetBool(item, "deleted"),
        };
    }

    public static string NormalizeMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "home" => "home",
        "outside" => "outside",
        _ => "auto",
    };

    public static string ModeToSync(ProxyMode mode) => mode switch
    {
        ProxyMode.Home => "home",
        ProxyMode.Outside => "outside",
        _ => "auto",
    };

    public static ProxyMode ModeFromSync(string? value) => NormalizeMode(value) switch
    {
        "home" => ProxyMode.Home,
        "outside" => ProxyMode.Outside,
        _ => ProxyMode.Auto,
    };

    private static string GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static long GetLong(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? Math.Max(0, number)
            : 0;

    private static int GetInt(JsonElement element, string name, int fallback)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : fallback;

    private static bool GetBool(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

/// <summary>
/// 本地同步状态（不进同步文件）：上次合并后每个账号已知的 CK 与背景/头像指纹、墓碑记录。
/// 用于检测本地 CK/背景/头像变化、本地删除（生成墓碑），以及合并后回写。
/// </summary>
public sealed class SyncLocalState
{
    /// <summary>syncId → 上次同步已知的 CK 原文。</summary>
    public Dictionary<string, string> KnownCk { get; set; } = new(StringComparer.Ordinal);

    /// <summary>syncId → 上次同步已知的背景 SHA-256（小写 hex）。</summary>
    public Dictionary<string, string> KnownBgSha { get; set; } = new(StringComparer.Ordinal);

    /// <summary>syncId → 上次同步已知的背景更新时间（毫秒）。</summary>
    public Dictionary<string, long> KnownBgUpdatedAt { get; set; } = new(StringComparer.Ordinal);

    /// <summary>syncId → 上次同步已知的头像图片 SHA-256（小写 hex）。</summary>
    public Dictionary<string, string> KnownAvatarSha { get; set; } = new(StringComparer.Ordinal);

    /// <summary>syncId → 上次同步已知的头像更新时间（毫秒）。</summary>
    public Dictionary<string, long> KnownAvatarUpdatedAt { get; set; } = new(StringComparer.Ordinal);

    /// <summary>墓碑记录（deleted=true 的完整记录，保留在同步文件里）。</summary>
    public List<SyncAccountRecord> Tombstones { get; set; } = new();

    public string ToJson() => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["knownCk"] = KnownCk,
        ["knownBgSha"] = KnownBgSha,
        ["knownBgUpdatedAt"] = KnownBgUpdatedAt,
        ["knownAvatarSha"] = KnownAvatarSha,
        ["knownAvatarUpdatedAt"] = KnownAvatarUpdatedAt,
        ["tombstones"] = Tombstones.Select(SyncPayloadCodec.RecordToDictionary).ToList(),
    }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static SyncLocalState FromJson(string? raw)
    {
        var state = new SyncLocalState();
        if (string.IsNullOrWhiteSpace(raw)) return state;
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return state;
            if (root.TryGetProperty("knownCk", out var ck) && ck.ValueKind == JsonValueKind.Object)
                foreach (var entry in ck.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.String)
                        state.KnownCk[entry.Name] = entry.Value.GetString() ?? "";
            if (root.TryGetProperty("knownBgSha", out var sha) && sha.ValueKind == JsonValueKind.Object)
                foreach (var entry in sha.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.String)
                        state.KnownBgSha[entry.Name] = entry.Value.GetString() ?? "";
            if (root.TryGetProperty("knownBgUpdatedAt", out var at) && at.ValueKind == JsonValueKind.Object)
                foreach (var entry in at.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt64(out var ms))
                        state.KnownBgUpdatedAt[entry.Name] = ms;
            if (root.TryGetProperty("knownAvatarSha", out var avSha) && avSha.ValueKind == JsonValueKind.Object)
                foreach (var entry in avSha.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.String)
                        state.KnownAvatarSha[entry.Name] = entry.Value.GetString() ?? "";
            if (root.TryGetProperty("knownAvatarUpdatedAt", out var avAt) && avAt.ValueKind == JsonValueKind.Object)
                foreach (var entry in avAt.EnumerateObject())
                    if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetInt64(out var ms))
                        state.KnownAvatarUpdatedAt[entry.Name] = ms;
            if (root.TryGetProperty("tombstones", out var stones) && stones.ValueKind == JsonValueKind.Array)
                foreach (var item in stones.EnumerateArray())
                {
                    var record = SyncPayloadCodec.RecordFromElement(item);
                    if (record != null) state.Tombstones.Add(record);
                }
        }
        catch (JsonException) { /* 状态损坏时按空状态处理，下一次成功同步会重建 */ }
        return state;
    }
}
