using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core.Orchestration;

public enum OrchestrationTaskState
{
    Queued = 0,
    Running = 1,
    Blocked = 2,
    Done = 3,
    Failed = 4,
    Cancelled = 5,
    Rejected = 6,
}

/// <summary>一条编排任务的运行时记录（Envelope 是不可变快照，状态字段可变）。</summary>
public sealed class TaskRecord
{
    public required TaskEnvelope Envelope { get; init; }
    public OrchestrationTaskState State { get; set; } = OrchestrationTaskState.Queued;
    public long? AccountId { get; set; }
    public int Attempts { get; set; }
    public long CreatedAtMs { get; set; }
    public long UpdatedAtMs { get; set; }
    public long StartedAtMs { get; set; }
    public long FinishedAtMs { get; set; }
    public string? Result { get; set; }
    public string? Error { get; set; }
    public string? BlockedReason { get; set; }

    /// <summary>阻塞时的页面审批详情（问题 + 选项 JSON），供 PMO 裁决时读。</summary>
    public string? ApprovalDetail { get; set; }

    public string TaskId => Envelope.TaskId;
    public bool IsTerminal => State is OrchestrationTaskState.Done or OrchestrationTaskState.Failed
        or OrchestrationTaskState.Cancelled or OrchestrationTaskState.Rejected;
}

public readonly record struct OrchestrationLedgerChange(TaskRecord Record, OrchestrationTaskState Previous);

/// <summary>
/// 编排任务账本：内存状态机 + 追加式 JSONL 落盘（重启后按最后一条快照恢复）。
/// 所有公开成员线程安全；落盘失败只记日志，不影响内存状态推进。
/// </summary>
public sealed class OrchestrationLedger
{
    public const int MaxQueued = 400;
    public const int MaxRecords = 4000;
    public const int MaxResultChars = 20000;
    private const int CompactThresholdLines = 6000;

    private readonly object gate = new();
    private readonly Dictionary<string, TaskRecord> records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> idempotency = new(StringComparer.Ordinal);
    private readonly string? path;
    private int appendedLines;

    public OrchestrationLedger(string? ledgerPath = null)
    {
        path = string.IsNullOrWhiteSpace(ledgerPath) ? null : ledgerPath;
        if (path != null) Replay();
    }

    public event Action<OrchestrationLedgerChange>? Changed;

    public int PendingCount { get { lock (gate) return records.Values.Count(r => !r.IsTerminal); } }

    public IReadOnlyList<TaskRecord> Snapshot()
    {
        lock (gate)
        {
            return records.Values
                .OrderBy(r => r.CreatedAtMs)
                .ThenBy(r => r.TaskId, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public TaskRecord? Get(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return null;
        lock (gate) return records.GetValueOrDefault(taskId);
    }

    /// <summary>
    /// 入队。返回 false 时 reason 说明拒绝原因（容量满 / 任务 ID 冲突）。
    /// 幂等键重复且已有未失败记录时返回 false 且 reason = "duplicate"，out existing 给出原记录。
    /// </summary>
    public bool TryEnqueue(TaskEnvelope envelope, long nowMs, out TaskRecord? record,
        out string reason, out TaskRecord? existing)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        record = null;
        existing = null;
        reason = "";
        lock (gate)
        {
            if (records.TryGetValue(envelope.TaskId, out var sameId))
            {
                existing = sameId;
                reason = "task_id-exists";
                return false;
            }
            var key = envelope.IdempotencyKey;
            if (!string.IsNullOrEmpty(key) && idempotency.TryGetValue(key, out var knownId)
                && records.TryGetValue(knownId, out var known) && !known.IsTerminal && known.State != OrchestrationTaskState.Failed)
            {
                existing = known;
                reason = "duplicate";
                return false;
            }
            if (records.Values.Count(r => r.State == OrchestrationTaskState.Queued) >= MaxQueued)
            {
                reason = "queue-full";
                return false;
            }

            record = new TaskRecord
            {
                Envelope = envelope,
                State = OrchestrationTaskState.Queued,
                CreatedAtMs = nowMs,
                UpdatedAtMs = nowMs,
            };
            records[envelope.TaskId] = record;
            if (!string.IsNullOrEmpty(key)) idempotency[key] = envelope.TaskId;
            TrimIfNeededNoLock();
            Persist(record, null);
        }
        Notify(record, OrchestrationTaskState.Queued);
        return true;
    }

    public bool TryClaim(string taskId, long accountId, long nowMs, out TaskRecord? record)
    {
        record = null;
        lock (gate)
        {
            if (!records.TryGetValue(taskId, out var found)) return false;
            if (found.State != OrchestrationTaskState.Queued) return false;
            var previous = found.State;
            found.State = OrchestrationTaskState.Running;
            found.AccountId = accountId;
            found.Attempts++;
            found.StartedAtMs = nowMs;
            found.UpdatedAtMs = nowMs;
            found.BlockedReason = null;
            Persist(found, previous);
            record = found;
        }
        Notify(record, OrchestrationTaskState.Queued);
        return true;
    }

    public bool MarkBlocked(string taskId, string reason, long nowMs, string? approvalDetail = null)
        => Transition(taskId, OrchestrationTaskState.Blocked, nowMs, r =>
        {
            r.BlockedReason = Truncate(reason, 500);
            r.ApprovalDetail = Truncate(approvalDetail, 4000);
        });

    public bool MarkDone(string taskId, string? result, long nowMs)
        => Transition(taskId, OrchestrationTaskState.Done, nowMs, r =>
        {
            r.Result = Truncate(result, MaxResultChars);
            r.FinishedAtMs = nowMs;
        });

    public bool MarkFailed(string taskId, string error, long nowMs)
        => Transition(taskId, OrchestrationTaskState.Failed, nowMs, r =>
        {
            r.Error = Truncate(error, 1000);
            r.FinishedAtMs = nowMs;
        });

    public bool Reject(string taskId, string reason, long nowMs)
        => Transition(taskId, OrchestrationTaskState.Rejected, nowMs, r =>
        {
            r.Error = Truncate(reason, 1000);
            r.FinishedAtMs = nowMs;
        });

    public bool Cancel(string taskId, long nowMs)
        => Transition(taskId, OrchestrationTaskState.Cancelled, nowMs, r => r.FinishedAtMs = nowMs);

    /// <summary>重新入队（审批通过后继续、或失败重试）。仅对 Blocked / Failed 生效。</summary>
    public bool Requeue(string taskId, long nowMs)
        => Transition(taskId, OrchestrationTaskState.Queued, nowMs, r =>
        {
            r.BlockedReason = null;
            r.ApprovalDetail = null;
        });

    /// <summary>进程重启后把中断的 Running / Blocked 任务放回队列；次数超限判失败。</summary>
    public int RecoverInterrupted(long nowMs, int maxAttempts = 3)
    {
        var recovered = 0;
        List<TaskRecord> changed;
        lock (gate)
        {
            changed = records.Values
                .Where(r => r.State is OrchestrationTaskState.Running or OrchestrationTaskState.Blocked)
                .ToList();
            foreach (var record in changed)
            {
                var previous = record.State;
                if (record.Attempts >= maxAttempts)
                {
                    record.State = OrchestrationTaskState.Failed;
                    record.Error = "interrupted-too-many-times";
                    record.FinishedAtMs = nowMs;
                }
                else
                {
                    record.State = OrchestrationTaskState.Queued;
                    record.BlockedReason = null;
                }
                record.UpdatedAtMs = nowMs;
                Persist(record, previous);
                recovered++;
            }
        }
        foreach (var record in changed) Notify(record, record.State);
        return recovered;
    }

    public void ClearTerminal()
    {
        List<TaskRecord> removed;
        lock (gate)
        {
            removed = records.Values.Where(r => r.IsTerminal).ToList();
            foreach (var record in removed) records.Remove(record.TaskId);
            CompactNoLock();
        }
        foreach (var record in removed) Notify(record, record.State);
    }

    private bool Transition(string taskId, OrchestrationTaskState next, long nowMs, Action<TaskRecord> mutate)
    {
        TaskRecord? record;
        OrchestrationTaskState previous;
        lock (gate)
        {
            if (!records.TryGetValue(taskId, out record)) return false;
            previous = record.State;
            if (previous == next && next is OrchestrationTaskState.Done or OrchestrationTaskState.Failed) return false;
            mutate(record);
            record.State = next;
            record.UpdatedAtMs = nowMs;
            Persist(record, previous);
        }
        Notify(record, previous);
        return true;
    }

    private void Notify(TaskRecord? record, OrchestrationTaskState previous)
    {
        if (record == null) return;
        try { Changed?.Invoke(new OrchestrationLedgerChange(record, previous)); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException) { }
    }

    private void TrimIfNeededNoLock()
    {
        while (records.Count > MaxRecords)
        {
            var oldestTerminal = records.Values
                .Where(r => r.IsTerminal)
                .OrderBy(r => r.FinishedAtMs)
                .FirstOrDefault();
            if (oldestTerminal == null) break;
            records.Remove(oldestTerminal.TaskId);
        }
    }

    private void Persist(TaskRecord record, OrchestrationTaskState? previous)
    {
        if (path == null) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var line = BuildLine(record, previous);
            File.AppendAllText(path, line + "\n", Encoding.UTF8);
            appendedLines++;
            if (appendedLines > CompactThresholdLines) Compact();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 落盘失败不阻断内存状态；下次成功写入会补齐后续状态。
        }
    }

    private static string BuildLine(TaskRecord record, OrchestrationTaskState? previous)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("ts", record.UpdatedAtMs);
            writer.WriteString("task_id", record.TaskId);
            writer.WriteString("state", record.State.ToString());
            writer.WriteString("prev", previous?.ToString());
            if (record.AccountId is long accountId) writer.WriteNumber("account", accountId);
            writer.WriteNumber("attempts", record.Attempts);
            writer.WriteString("error", record.Error);
            writer.WriteString("blocked", record.BlockedReason);
            writer.WriteString("approval", record.ApprovalDetail);
            writer.WriteString("result", record.Result);
            writer.WriteStartObject("envelope");
            using (var doc = JsonDocument.Parse(TaskEnvelopeCodec.Write(record.Envelope)))
            {
                foreach (var property in doc.RootElement.EnumerateObject())
                    property.WriteTo(writer);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private void Replay()
    {
        if (path == null || !File.Exists(path)) return;
        string[] lines;
        try { lines = File.ReadAllLines(path, Encoding.UTF8); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        appendedLines = lines.Length;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("envelope", out var envelopeNode)) continue;
                if (!TaskEnvelopeCodec.TryParse(envelopeNode.GetRawText(), out var envelope, out _)) continue;
                var stateText = root.TryGetProperty("state", out var stateNode) && stateNode.ValueKind == JsonValueKind.String
                    ? stateNode.GetString() ?? "Queued"
                    : "Queued";
                if (!Enum.TryParse<OrchestrationTaskState>(stateText, out var state)) state = OrchestrationTaskState.Queued;

                var record = new TaskRecord
                {
                    Envelope = envelope,
                    State = state,
                    CreatedAtMs = ReadLong(root, "ts"),
                    UpdatedAtMs = ReadLong(root, "ts"),
                    StartedAtMs = ReadLong(root, "ts"),
                    FinishedAtMs = state is OrchestrationTaskState.Done or OrchestrationTaskState.Failed
                        or OrchestrationTaskState.Cancelled or OrchestrationTaskState.Rejected ? ReadLong(root, "ts") : 0,
                    Attempts = (int)ReadLong(root, "attempts"),
                    AccountId = root.TryGetProperty("account", out var accountNode) && accountNode.ValueKind == JsonValueKind.Number
                        ? accountNode.GetInt64() : null,
                    Error = ReadString(root, "error"),
                    BlockedReason = ReadString(root, "blocked"),
                    ApprovalDetail = ReadString(root, "approval"),
                    Result = ReadString(root, "result"),
                };
                if (record.CreatedAtMs == 0) record.CreatedAtMs = record.UpdatedAtMs;
                records[record.TaskId] = record;
                if (!string.IsNullOrEmpty(record.Envelope.IdempotencyKey))
                    idempotency[record.Envelope.IdempotencyKey] = record.TaskId;
            }
            catch (JsonException) { }
        }
        TrimIfNeededNoLock();
    }

    private void Compact()
    {
        lock (gate) CompactNoLock();
    }

    private void CompactNoLock()
    {
        if (path == null) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            foreach (var record in records.Values) sb.Append(BuildLine(record, null)).Append('\n');
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            appendedLines = records.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static long ReadLong(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Number
            && node.TryGetInt64(out var value) ? value : 0;

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString() : null;

    private static string? Truncate(string? raw, int max)
        => string.IsNullOrEmpty(raw) ? raw : raw.Length <= max ? raw : raw[..max];
}