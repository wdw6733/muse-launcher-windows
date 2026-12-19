using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core.Orchestration;

/// <summary>任务预算：派单方给出的硬上限，Worker 侧按此熔断。</summary>
public sealed record TaskBudget(int MaxSeconds = 600, int MaxTokens = 60000, int MaxCalls = 40);

/// <summary>
/// PMO → Worker 的任务信封。字段名沿用外部协议（snake_case），
/// 但读写只走 <see cref="TaskEnvelopeCodec"/>：签名用同一份规范化 JSON，
/// 保证「校验过的字节」就是「解析出的字段」。
/// </summary>
public sealed record TaskEnvelope
{
    public int Version { get; init; } = 1;
    public string TaskId { get; init; } = "";
    public string? Parent { get; init; }
    public string From { get; init; } = "PMO";
    public string? To { get; init; }
    public IReadOnlyList<string> Capability { get; init; } = Array.Empty<string>();
    public string Intent { get; init; } = "";
    public IReadOnlyDictionary<string, string> Inputs { get; init; } = new Dictionary<string, string>();
    public TaskBudget Budget { get; init; } = new();
    public long DeadlineUnixMs { get; init; }
    public string IdempotencyKey { get; init; } = "";
    public string Signature { get; init; } = "";

    public bool IsExpired(long nowMs) => DeadlineUnixMs > 0 && nowMs > DeadlineUnixMs;

    /// <summary>该信封声明的能力主键（冒号前部分），用于白名单快速比对。</summary>
    public IEnumerable<string> CapabilityKinds()
    {
        foreach (var raw in Capability)
        {
            var cap = (raw ?? "").Trim();
            if (cap.Length == 0) continue;
            var index = cap.IndexOf(':');
            yield return (index <= 0 ? cap : cap[..index]).ToLowerInvariant();
        }
    }
}

/// <summary>任务信封编解码 + 规范化字节串（签名唯一口径）。</summary>
public static class TaskEnvelopeCodec
{
    private static readonly JsonWriterOptions CanonicalOptions = new()
    {
        Indented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const int MaxIntentLength = 4000;
    public const int MaxCapabilityItems = 24;
    public const int MaxInputItems = 32;
    public const int MaxInputKeyLength = 64;
    public const int MaxInputValueLength = 8000;

    /// <summary>
    /// 规范化 JSON：字段顺序固定、不含 sig、缺省值也写出。签名与校验都只认这串字节。
    /// </summary>
    public static string Canonical(TaskEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        using var stream = new MemoryStream();
        // 规范化口径必须跨语言可复刻（Python/Node PMO 客户端要算出同一串字节）：
        // UnsafeRelaxedJsonEscaping 让中文原样输出，与 ensure_ascii=False 的序列化器一致。
        using (var writer = new Utf8JsonWriter(stream, CanonicalOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", envelope.Version);
            writer.WriteString("task_id", envelope.TaskId ?? "");
            writer.WriteString("parent", envelope.Parent);
            writer.WriteString("from", envelope.From ?? "");
            writer.WriteString("to", envelope.To);
            writer.WriteStartArray("capability");
            foreach (var cap in envelope.Capability ?? Array.Empty<string>())
                writer.WriteStringValue(cap ?? "");
            writer.WriteEndArray();
            writer.WriteString("intent", envelope.Intent ?? "");
            writer.WriteStartObject("inputs");
            foreach (var pair in (envelope.Inputs ?? new Dictionary<string, string>())
                         .OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                writer.WriteString(pair.Key, pair.Value ?? "");
            }
            writer.WriteEndObject();
            writer.WriteStartObject("budget");
            writer.WriteNumber("max_seconds", envelope.Budget?.MaxSeconds ?? 0);
            writer.WriteNumber("max_tokens", envelope.Budget?.MaxTokens ?? 0);
            writer.WriteNumber("max_calls", envelope.Budget?.MaxCalls ?? 0);
            writer.WriteEndObject();
            writer.WriteNumber("deadline", envelope.DeadlineUnixMs);
            writer.WriteString("idempotency_key",
                string.IsNullOrEmpty(envelope.IdempotencyKey) ? (envelope.TaskId ?? "") : envelope.IdempotencyKey);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>完整序列化（含 sig），用于落盘与回显。</summary>
    public static string Write(TaskEnvelope envelope)
    {
        var canonical = Canonical(envelope);
        var trimmed = canonical.TrimEnd('}');
        var sig = JsonSerializer.Serialize(envelope.Signature ?? "");
        return trimmed + ",\"sig\":" + sig + "}";
    }

    /// <summary>解析任务信封。字段超长/类型不符返回 false，不抛异常。</summary>
    public static bool TryParse(string? json, out TaskEnvelope envelope, out string error)
    {
        envelope = new TaskEnvelope();
        error = "";
        if (string.IsNullOrWhiteSpace(json)) { error = "empty-json"; return false; }
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { error = "invalid-json"; return false; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "not-object"; return false; }

            var taskId = ReadString(root, "task_id");
            if (string.IsNullOrWhiteSpace(taskId)) { error = "missing-task_id"; return false; }
            if (taskId.Length > 128) { error = "task_id-too-long"; return false; }

            var intent = ReadString(root, "intent");
            if (string.IsNullOrWhiteSpace(intent)) { error = "missing-intent"; return false; }
            if (intent.Length > MaxIntentLength) { error = "intent-too-long"; return false; }

            var capability = new List<string>();
            if (root.TryGetProperty("capability", out var caps) && caps.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in caps.EnumerateArray())
                {
                    if (capability.Count >= MaxCapabilityItems) break;
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var cap = (item.GetString() ?? "").Trim();
                    if (cap.Length == 0 || cap.Length > 128) continue;
                    capability.Add(cap);
                }
            }

            var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("inputs", out var inputNode) && inputNode.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in inputNode.EnumerateObject())
                {
                    if (inputs.Count >= MaxInputItems) break;
                    var key = property.Name;
                    if (key.Length == 0 || key.Length > MaxInputKeyLength) continue;
                    var value = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString() ?? "",
                        JsonValueKind.Null => "",
                        _ => property.Value.GetRawText(),
                    };
                    if (value.Length > MaxInputValueLength) value = value[..MaxInputValueLength];
                    inputs[key] = value;
                }
            }

            var budget = new TaskBudget();
            if (root.TryGetProperty("budget", out var budgetNode) && budgetNode.ValueKind == JsonValueKind.Object)
            {
                budget = new TaskBudget(
                    ClampInt(ReadLong(budgetNode, "max_seconds", 600), 30, 7200),
                    ClampInt(ReadLong(budgetNode, "max_tokens", 60000), 1000, 400000),
                    ClampInt(ReadLong(budgetNode, "max_calls", 40), 1, 400));
            }

            var version = (int)ClampInt(ReadLong(root, "v", 1), 1, 1);
            envelope = new TaskEnvelope
            {
                Version = version,
                TaskId = taskId.Trim(),
                Parent = TrimmedOrNull(ReadString(root, "parent"), 128),
                From = TrimmedOrNull(ReadString(root, "from"), 64) ?? "PMO",
                To = TrimmedOrNull(ReadString(root, "to"), 64),
                Capability = capability,
                Intent = intent.Trim(),
                Inputs = inputs,
                Budget = budget,
                DeadlineUnixMs = ReadLong(root, "deadline", 0),
                IdempotencyKey = TrimmedOrNull(ReadString(root, "idempotency_key"), 128) ?? taskId.Trim(),
                Signature = ReadString(root, "sig"),
            };
            return true;
        }
    }

    private static string ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString() ?? ""
            : "";

    private static long ReadLong(JsonElement root, string name, long fallback)
    {
        if (!root.TryGetProperty(name, out var node)) return fallback;
        return node.ValueKind switch
        {
            JsonValueKind.Number when node.TryGetInt64(out var value) => value,
            JsonValueKind.String when long.TryParse(node.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => fallback,
        };
    }

    private static int ClampInt(long value, int min, int max)
        => (int)Math.Clamp(value, min, max);

    private static string? TrimmedOrNull(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}