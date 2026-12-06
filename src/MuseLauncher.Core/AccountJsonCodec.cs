using System.Text.Encodings.Web;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>兼容旧账号数组，严格校验正数/唯一 ID，单条损坏留给调用方提示。</summary>
public static class AccountJsonCodec
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string? ToJson(IReadOnlyList<Account> accounts)
    {
        var ids = new HashSet<long>();
        var output = new List<Dictionary<string, object?>>();
        foreach (var account in accounts)
        {
            if (account.Id <= 0 || !ids.Add(account.Id) || string.IsNullOrWhiteSpace(account.Name))
                throw new InvalidDataException("账号 ID 或名称无效，未保存");
            var entry = new Dictionary<string, object?>
            {
                ["id"] = account.Id,
                ["name"] = account.Name,
                ["avatar"] = account.Avatar,
                ["avatarImage"] = account.AvatarImage,
                ["backgroundImage"] = account.BackgroundImage,
                ["proxy"] = LegacyMirror(account),
                ["proxyHome"] = account.ProxyHome,
                ["proxyOutside"] = account.ProxyOutside,
                ["proxyMode"] = ModeToJson(account.ProxyMode),
                ["forceProxy"] = account.ForceProxy,
                ["tags"] = account.Tags,
                ["syncId"] = account.SyncId,
                ["updatedAt"] = account.UpdatedAt,
                ["ckUpdatedAt"] = account.CkUpdatedAt,
            };
            if (!string.IsNullOrWhiteSpace(account.AvatarImage))
                entry["avatarImage"] = account.AvatarImage.Trim();
            output.Add(entry);
        }
        return JsonSerializer.Serialize(output, WriteOptions);
    }

    /// <summary>旧单代理字段的镜像值：家里优先，其次外面，最后回落字段本身，保证旧版本/归档可读。</summary>
    private static string LegacyMirror(Account account)
        => account.ProxyHome.Length > 0 ? account.ProxyHome
            : account.ProxyOutside.Length > 0 ? account.ProxyOutside
            : account.Proxy;

    private static string ModeToJson(ProxyMode mode) => mode switch
    {
        ProxyMode.Home => "home",
        ProxyMode.Outside => "outside",
        _ => "auto",
    };

    private static ProxyMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "home" => ProxyMode.Home,
        "outside" => ProxyMode.Outside,
        _ => ProxyMode.Auto,
    };

    public static List<Account>? FromJsonOrNull(string? raw) => FromJsonOrNull(raw, out _);

    public static List<Account>? FromJsonOrNull(string? raw, out bool skippedEntries)
    {
        skippedEntries = false;
        if (raw == null) return null;
        JsonDocument document;
        try { document = JsonDocument.Parse(raw); }
        catch (JsonException) { return null; }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var result = new List<Account>();
            var ids = new HashSet<long>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                try
                {
                    var id = item.GetProperty("id").GetInt64();
                    var name = item.GetProperty("name").GetString();
                    if (id <= 0 || string.IsNullOrWhiteSpace(name) || !ids.Add(id))
                    {
                        skippedEntries = true;
                        continue;
                    }
                    var account = new Account(id, name);
                    if (item.TryGetProperty("avatar", out var avatar) && avatar.ValueKind == JsonValueKind.String)
                        account.Avatar = avatar.GetString() ?? "m";
                    if (item.TryGetProperty("avatarImage", out var avatarImage) && avatarImage.ValueKind == JsonValueKind.String)
                        account.AvatarImage = (avatarImage.GetString() ?? "").Trim();
                    if (item.TryGetProperty("backgroundImage", out var backgroundImage) && backgroundImage.ValueKind == JsonValueKind.String)
                        account.BackgroundImage = (backgroundImage.GetString() ?? "").Trim();
                    if (item.TryGetProperty("proxy", out var proxy) && proxy.ValueKind == JsonValueKind.String)
                        account.Proxy = proxy.GetString() ?? "";
                    var hasHome = item.TryGetProperty("proxyHome", out var home) && home.ValueKind == JsonValueKind.String;
                    var hasOutside = item.TryGetProperty("proxyOutside", out var outside) && outside.ValueKind == JsonValueKind.String;
                    if (hasHome) account.ProxyHome = home.GetString() ?? "";
                    if (hasOutside) account.ProxyOutside = outside.GetString() ?? "";
                    if (item.TryGetProperty("proxyMode", out var mode) && mode.ValueKind == JsonValueKind.String)
                        account.ProxyMode = ParseMode(mode.GetString());
                    if (!hasHome && !hasOutside)
                    {
                        // 旧版本只有单代理字段：按 host 归类迁移到双地址槽位（私有地址→家里，其余→外面）。
                        var (migratedHome, migratedOutside) = ProxyResolver.ClassifyLegacy(account.Proxy);
                        account.ProxyHome = migratedHome;
                        account.ProxyOutside = migratedOutside;
                    }
                    if (item.TryGetProperty("forceProxy", out var force) && force.ValueKind == JsonValueKind.True)
                        account.ForceProxy = true;
                    if (item.TryGetProperty("syncId", out var syncId) && syncId.ValueKind == JsonValueKind.String)
                        account.SyncId = (syncId.GetString() ?? "").Trim();
                    if (item.TryGetProperty("updatedAt", out var updatedAt) && updatedAt.ValueKind == JsonValueKind.Number && updatedAt.TryGetInt64(out var updatedMs))
                        account.UpdatedAt = Math.Max(0, updatedMs);
                    if (item.TryGetProperty("ckUpdatedAt", out var ckUpdatedAt) && ckUpdatedAt.ValueKind == JsonValueKind.Number && ckUpdatedAt.TryGetInt64(out var ckMs))
                        account.CkUpdatedAt = Math.Max(0, ckMs);
                    if (item.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tag in tags.EnumerateArray())
                            if (tag.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(tag.GetString()))
                                account.Tags.Add(tag.GetString()!);
                    }
                    result.Add(account);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    skippedEntries = true;
                }
            }
            return result;
        }
    }
}
