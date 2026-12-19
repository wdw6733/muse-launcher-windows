using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core.Orchestration;

/// <summary>
/// HTTP 协议层：/v1/* 全部要求 Bearer 令牌（本机 pmo.token）。
/// 设计成「外部编排器只需要一个 base_url + token」就能全量操作：
/// 派单、查单、裁决、取消、直投、读策略、取签名密钥。
/// </summary>
public sealed partial class OrchestrationEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private async Task<HttpMicroResponse> HandleRequestAsync(HttpMicroRequest request, CancellationToken token)
    {
        if (!Authorize(request)) return Json(401, new Dictionary<string, object?> { ["error"] = "unauthorized" });

        var segments = request.Path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || !string.Equals(segments[0], "v1", StringComparison.OrdinalIgnoreCase))
            return Json(404, new Dictionary<string, object?> { ["error"] = "not_found" });

        var head = segments[1].ToLowerInvariant();
        var method = request.Method;

        switch (head)
        {
            case "health" when method == "GET":
                return Json(200, BuildHealth());

            case "accounts" when method == "GET" && segments.Length == 2:
                return Json(200, new Dictionary<string, object?>
                {
                    ["accounts"] = hosts.ListAccounts().Select(AccountDto).ToArray(),
                });

            case "accounts" when method == "POST" && segments.Length == 4
                                 && string.Equals(segments[3], "inject", StringComparison.OrdinalIgnoreCase):
                return await InjectDirectAsync(ParseAccountId(segments[2]), request, token);

            case "tasks" when method == "GET" && segments.Length == 2:
                return BuildTaskList(request.Query);

            case "tasks" when method == "POST" && segments.Length == 2:
                return EnqueueTask(request.Body);

            case "tasks" when segments.Length == 3 && method == "GET":
                return BuildTaskDetail(segments[2]);

            case "tasks" when segments.Length == 3 && method == "POST"
                                 && string.Equals(segments[2], "approve-all", StringComparison.OrdinalIgnoreCase):
                return BatchDecision(request);

            case "tasks" when segments.Length == 4 && method == "POST":
                return await TaskActionAsync(segments[2], segments[3].ToLowerInvariant(), request, token);

            case "stats" when method == "GET":
                return Json(200, Stats.Snapshot());

            case "policy" when method == "GET":
                return new HttpMicroResponse(200, "application/json; charset=utf-8", Policy.ToJson());

            case "policy" when method == "POST" && segments.Length == 3
                                 && string.Equals(segments[2], "reload", StringComparison.OrdinalIgnoreCase):
                ReloadPolicy();
                return Json(200, new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["rules"] = Policy.Rules.Count,
                    ["capabilities"] = Policy.AllowedCapabilities.ToArray(),
                });

            case "key" when method == "POST":
                return Json(200, new Dictionary<string, object?>
                {
                    ["key"] = KeyBase64,
                    ["token"] = Token,
                    ["port"] = Port,
                    ["paths"] = new Dictionary<string, object?>
                    {
                        ["root"] = paths.Root,
                        ["policy"] = paths.Policy,
                        ["ledger"] = paths.Ledger,
                    },
                });

            default:
                return Json(404, new Dictionary<string, object?> { ["error"] = "not_found" });
        }
    }

    private bool Authorize(HttpMicroRequest request)
    {
        var header = request.Header("Authorization") ?? "";
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        return OrchestrationSigner.TokenEquals(header[prefix.Length..].Trim(), token);
    }

    private static HttpMicroResponse Json(int status, object payload)
        => HttpMicroResponse.Json(status, JsonSerializer.Serialize(payload, JsonOptions));

    private Dictionary<string, object?> BuildHealth()
    {
        var tasks = Ledger.Snapshot();
        int Count(OrchestrationTaskState state) => tasks.Count(t => t.State == state);
        int active;
        lock (runsGate) active = runs.Count;
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["engine"] = EngineVersion,
            ["port"] = Port,
            ["uptime_ms"] = NowMs() - startedAtMs,
            ["policy"] = new Dictionary<string, object?>
            {
                ["require_signature"] = Policy.RequireSignature,
                ["capabilities"] = Policy.AllowedCapabilities.ToArray(),
                ["rules"] = Policy.Rules.Count,
            },
            ["tasks"] = new Dictionary<string, object?>
            {
                ["queued"] = Count(OrchestrationTaskState.Queued),
                ["running"] = Count(OrchestrationTaskState.Running),
                ["blocked"] = Count(OrchestrationTaskState.Blocked),
                ["done"] = Count(OrchestrationTaskState.Done),
                ["failed"] = Count(OrchestrationTaskState.Failed),
                ["cancelled"] = Count(OrchestrationTaskState.Cancelled),
                ["rejected"] = Count(OrchestrationTaskState.Rejected),
                ["active_in_memory"] = active,
            },
            ["accounts"] = hosts.ListAccounts().Select(AccountDto).ToArray(),
            ["cooling_accounts"] = CoolingAccounts()
                .ToDictionary(p => p.Key.ToString(), p => p.Value - NowMs()),
        };
    }

    private static Dictionary<string, object?> AccountDto(WorkerAccountInfo account) => new()
    {
        ["id"] = account.Id,
        ["name"] = account.Name,
        ["logged_in"] = account.LoggedIn,
        ["session_alive"] = account.SessionAlive,
        ["busy"] = account.Busy,
        ["current_url"] = account.CurrentUrl,
    };

    private HttpMicroResponse BuildTaskList(string query)
    {
        var stateFilter = QueryValue(query, "state");
        var limit = 50;
        if (int.TryParse(QueryValue(query, "limit"), out var parsed)) limit = Math.Clamp(parsed, 1, 500);
        OrchestrationTaskState? wanted = null;
        if (!string.IsNullOrWhiteSpace(stateFilter)
            && Enum.TryParse<OrchestrationTaskState>(stateFilter, ignoreCase: true, out var state))
            wanted = state;

        var tasks = Ledger.Snapshot()
            .Where(t => wanted == null || t.State == wanted)
            .Reverse()
            .Take(limit)
            .Select(TaskDto)
            .ToArray();
        return Json(200, new Dictionary<string, object?>
        {
            ["count"] = tasks.Length,
            ["tasks"] = tasks,
        });
    }

    private HttpMicroResponse BuildTaskDetail(string taskId)
    {
        var record = Ledger.Get(taskId);
        if (record == null) return Json(404, new Dictionary<string, object?> { ["error"] = "not_found" });
        return Json(200, TaskDto(record));
    }

    private static Dictionary<string, object?> TaskDto(TaskRecord record) => new()
    {
        ["task_id"] = record.TaskId,
        ["state"] = record.State.ToString().ToLowerInvariant(),
        ["account"] = record.AccountId,
        ["attempts"] = record.Attempts,
        ["created_at"] = record.CreatedAtMs,
        ["updated_at"] = record.UpdatedAtMs,
        ["started_at"] = record.StartedAtMs,
        ["finished_at"] = record.FinishedAtMs,
        ["error"] = record.Error,
        ["blocked"] = record.BlockedReason,
        ["approval"] = string.IsNullOrWhiteSpace(record.ApprovalDetail)
            ? null
            : SafeElement(record.ApprovalDetail),
        ["result"] = record.Result,
        ["envelope"] = JsonSerializer.Deserialize<JsonElement>(TaskEnvelopeCodec.Write(record.Envelope)),
    };

    private HttpMicroResponse EnqueueTask(string body)
    {
        if (!TaskEnvelopeCodec.TryParse(body, out var envelope, out var parseError))
            return Json(400, new Dictionary<string, object?> { ["error"] = "invalid-envelope", ["detail"] = parseError });

        if (Policy.RequireSignature && !OrchestrationSigner.Verify(envelope, key, out var signatureError))
            return Json(400, new Dictionary<string, object?>
            {
                ["error"] = "invalid-signature",
                ["detail"] = signatureError,
            });

        var rejectedCaps = Policy.RejectedCapabilities(envelope.Capability).ToArray();
        if (rejectedCaps.Length > 0)
            return Json(403, new Dictionary<string, object?>
            {
                ["error"] = "capability-denied",
                ["detail"] = rejectedCaps,
            });

        var now = NowMs();
        if (!Ledger.TryEnqueue(envelope, now, out var record, out var reason, out var existing))
        {
            if (existing != null)
                return Json(409, new Dictionary<string, object?>
                {
                    ["error"] = reason,
                    ["task_id"] = existing.TaskId,
                    ["state"] = existing.State.ToString().ToLowerInvariant(),
                    ["task"] = TaskDto(existing),
                });
            return Json(429, new Dictionary<string, object?> { ["error"] = reason });
        }
        RaiseStateChanged();
        LogLine($"enqueue task={record!.TaskId} from={envelope.From} caps={envelope.Capability.Count}");
        return Json(202, TaskDto(record));
    }

    private async Task<HttpMicroResponse> TaskActionAsync(string taskId, string action,
        HttpMicroRequest request, CancellationToken token)
    {
        var record = Ledger.Get(taskId);
        if (record == null) return Json(404, new Dictionary<string, object?> { ["error"] = "not_found" });
        var now = NowMs();

        switch (action)
        {
            case "approve":
            case "reject":
            {
                var payload = SafeParse(request.Body);
                var decision = payload.TryGetValue("decision", out var value) ? value : (action == "approve" ? "allow" : "deny");
                if (string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase))
                {
                    if (record.State is not (OrchestrationTaskState.Blocked or OrchestrationTaskState.Failed))
                        return Json(409, new Dictionary<string, object?>
                        {
                            ["error"] = "not-approvable",
                            ["state"] = record.State.ToString().ToLowerInvariant(),
                        });
                    if (record.Attempts >= 5)
                    {
                        Ledger.MarkFailed(taskId, "retry-exhausted", now);
                        return Json(409, new Dictionary<string, object?> { ["error"] = "retry-exhausted" });
                    }
                    Ledger.Requeue(taskId, now);
                    LogLine($"approve task={taskId} attempts={record.Attempts}");
                    return Json(202, TaskDto(Ledger.Get(taskId)!));
                }
                Ledger.Reject(taskId, "rejected-by-pmo", now);
                LogLine($"reject task={taskId}");
                return Json(202, TaskDto(Ledger.Get(taskId)!));
            }

            case "cancel":
            {
                if (record.AccountId is long accountId)
                {
                    await SafeStopAsync(accountId, token);
                    lock (runsGate) runs.RemoveAll(r => r.TaskId == taskId);
                }
                Ledger.Cancel(taskId, now);
                LogLine($"cancel task={taskId}");
                return Json(202, TaskDto(Ledger.Get(taskId)!));
            }

            case "retry":
            {
                if (record.State is not (OrchestrationTaskState.Failed or OrchestrationTaskState.Blocked))
                    return Json(409, new Dictionary<string, object?>
                    {
                        ["error"] = "not-retryable",
                        ["state"] = record.State.ToString().ToLowerInvariant(),
                    });
                Ledger.Requeue(taskId, now);
                return Json(202, TaskDto(Ledger.Get(taskId)!));
            }

            default:
                return Json(404, new Dictionary<string, object?> { ["error"] = "unknown-action" });
        }
    }

    private async Task<HttpMicroResponse> InjectDirectAsync(long accountId, HttpMicroRequest request,
        CancellationToken token)
    {
        if (accountId <= 0) return Json(400, new Dictionary<string, object?> { ["error"] = "bad-account" });
        var payload = SafeParse(request.Body);
        if (!payload.TryGetValue("text", out var text) || string.IsNullOrWhiteSpace(text))
            return Json(400, new Dictionary<string, object?> { ["error"] = "missing-text" });
        if (text.Length > OrchestrationDirective.MaxRenderedChars)
            return Json(413, new Dictionary<string, object?> { ["error"] = "text-too-long" });

        if (!await hosts.EnsureSessionAsync(accountId, token))
            return Json(409, new Dictionary<string, object?> { ["error"] = "session-unavailable" });

        var before = await hosts.SnapshotAsync(accountId, token);
        var injected = await hosts.InjectAsync(accountId, text, token);
        if (injected == null) return Json(500, new Dictionary<string, object?> { ["error"] = "inject-null" });
        return Json(injected.Ok ? 200 : 409, new Dictionary<string, object?>
        {
            ["ok"] = injected.Ok,
            ["reason"] = injected.Reason,
            ["submitted"] = injected.Submitted,
            ["via_button"] = injected.ViaButton,
            ["written"] = injected.Written,
            ["composer_left"] = injected.ComposerLeft,
            ["page_busy"] = before?.Busy ?? false,
            ["page_url"] = before?.Url ?? "",
        });
    }

    /// <summary>对当前升级队列批量裁决：一次 allow/deny 处理所有 blocked（或指定状态）任务。</summary>
    private HttpMicroResponse BatchDecision(HttpMicroRequest request)
    {
        var payload = SafeParse(request.Body);
        var decision = payload.TryGetValue("decision", out var value) ? value.Trim().ToLowerInvariant() : "allow";
        var stateText = payload.TryGetValue("state", out var stateValue) ? stateValue.Trim() : "blocked";
        var allow = decision != "deny";
        var limit = payload.TryGetValue("limit", out var limitValue)
            && int.TryParse(limitValue, out var parsed) ? Math.Clamp(parsed, 1, 200) : 50;

        var targets = Ledger.Snapshot()
            .Where(r => string.Equals(r.State.ToString(), stateText, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.UpdatedAtMs)
            .Take(limit)
            .ToArray();

        var now = NowMs();
        var handled = new List<string>();
        var skipped = new List<string>();
        foreach (var record in targets)
        {
            if (allow)
            {
                if (record.Attempts >= 5) { skipped.Add(record.TaskId); continue; }
                Ledger.Requeue(record.TaskId, now);
            }
            else
            {
                Ledger.Reject(record.TaskId, "rejected-by-pmo-batch", now);
                Stats.RecordRejected();
            }
            handled.Add(record.TaskId);
        }
        LogLine($"batch {(allow ? "approve" : "reject")} state={stateText} handled={handled.Count} skipped={skipped.Count}");
        return Json(200, new Dictionary<string, object?>
        {
            ["decision"] = allow ? "allow" : "deny",
            ["state"] = stateText,
            ["handled"] = handled.Count,
            ["skipped"] = skipped.Count,
            ["task_ids"] = handled.ToArray(),
        });
    }

    private static JsonElement? SafeElement(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return null; }
    }

    private static Dictionary<string, string> SafeParse(string? body)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(body)) return map;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return map;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                map[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString() ?? "",
                    JsonValueKind.Null => "",
                    _ => property.Value.GetRawText(),
                };
            }
        }
        catch (JsonException) { }
        return map;
    }

    private static long ParseAccountId(string segment)
    {
        var text = segment.Trim();
        if (text.StartsWith("acct-", StringComparison.OrdinalIgnoreCase)) text = text[5..];
        return long.TryParse(text, out var id) ? id : -1;
    }

    private static string QueryValue(string? query, string name)
    {
        if (string.IsNullOrEmpty(query)) return "";
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            if (!string.Equals(pair[..eq], name, StringComparison.OrdinalIgnoreCase)) continue;
            return Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return "";
    }

    private static string DecodeBody(string? body) => body ?? "";
}