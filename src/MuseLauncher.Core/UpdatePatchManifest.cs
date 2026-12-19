using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>增量包里的单个文件条目。</summary>
public sealed record UpdatePatchEntry(string Path, long SizeBytes, string Sha256);

/// <summary>
/// 增量包清单（zip 根下的 patch-manifest.json），由发版脚本生成：
/// - target_version：这个增量包对应的版本，安装时必须与 Release tag 一致
/// - base_version：从哪个版本起跳（客户端只在同版本时选增量，否则回退全量包）
/// - deleted：本版相对上一版被删掉的文件（相对路径），覆盖后按清单清理
/// - full：true 表示这其实是全量包（首个版本没有可比对的上一版时）
/// 所有路径必须是相对路径且不含 ..，防止恶意包把文件写到安装目录外。
/// </summary>
public sealed record UpdatePatchManifest(
    string TargetVersion,
    string? BaseVersion,
    bool Full,
    IReadOnlyList<UpdatePatchEntry> Files,
    IReadOnlyList<string> Deleted)
{
    public const string FileName = "patch-manifest.json";
    public const int MaxEntries = 4000;
    public const int MaxDeletedEntries = 500;
    public const int MaxPathLength = 260;

    public static bool TryParse(string? json, out UpdatePatchManifest manifest)
    {
        manifest = new UpdatePatchManifest("", null, true, Array.Empty<UpdatePatchEntry>(), Array.Empty<string>());
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            var target = String(root, "target_version");
            if (string.IsNullOrWhiteSpace(target)) return false;
            var baseVersion = String(root, "base_version");
            var full = Bool(root, "full");

            var files = new List<UpdatePatchEntry>();
            if (root.TryGetProperty("files", out var filesNode) && filesNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in filesNode.EnumerateArray())
                {
                    if (files.Count >= MaxEntries) break;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var path = String(item, "path");
                    if (!IsSafeRelativePath(path) || files.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    files.Add(new UpdatePatchEntry(path, Long(item, "size"), String(item, "sha256")));
                }
            }

            var deleted = new List<string>();
            if (root.TryGetProperty("deleted", out var deletedNode) && deletedNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in deletedNode.EnumerateArray())
                {
                    if (deleted.Count >= MaxDeletedEntries) break;
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var path = item.GetString() ?? "";
                    if (!IsSafeRelativePath(path)) continue;
                    deleted.Add(path);
                }
            }

            manifest = new UpdatePatchManifest(
                AppUpdateHelper.NormalizeVersion(target), baseVersion, full, files, deleted);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>增量包是否适用于 <paramref name="currentVersion"/>：base 必须等于当前版本。</summary>
    public bool AppliesTo(string? currentVersion)
    {
        if (Full) return false;
        var current = AppUpdateHelper.NormalizeVersion(currentVersion);
        if (string.IsNullOrEmpty(current)) return false;
        if (string.IsNullOrEmpty(BaseVersion)) return true; // 旧脚本没写 base：按覆盖式全文件处理
        return AppUpdateHelper.VersionsEqual(BaseVersion, current);
    }

    private static string NormalizeBase(string raw)
    {
        var value = AppUpdateHelper.NormalizeVersion(raw);
        var dash = value.IndexOf('-');
        return dash < 0 ? value : value[..dash];
    }

    /// <summary>相对路径白名单：非空、非绝对、无盘符、无 . 和 .. 段、无控制字符。</summary>
    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Length > MaxPathLength) return false;
        if (path.StartsWith('/') || path.StartsWith('\\')) return false;
        if (path.Length >= 2 && path[1] == ':') return false;
        if (path.Any(ch => char.IsControl(ch))) return false;
        var normalized = path.Replace('\\', '/');
        foreach (var segment in normalized.Split('/'))
        {
            if (segment.Length == 0) return false;
            if (segment == "." || segment == "..") return false;
        }
        return true;
    }

    private static string String(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString() ?? "" : "";

    private static long Long(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Number
            && node.TryGetInt64(out var value) ? value : 0;

    private static bool Bool(JsonElement element, string name)
        => element.TryGetProperty(name, out var node) && node.ValueKind is JsonValueKind.True or JsonValueKind.False
            && node.GetBoolean();
}