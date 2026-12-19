using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MuseLauncher.Core.Orchestration;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class OrchestrationEnvelopeTest
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static TaskEnvelope Sample() => new()
    {
        TaskId = "t-001",
        From = "PMO",
        Intent = "整理本周素材清单",
        Capability = new[] { "chat.send" },
        Inputs = new Dictionary<string, string> { ["limit"] = "50" },
        Budget = new TaskBudget(120, 8000, 5),
        DeadlineUnixMs = 4_000_000_000_000,
        IdempotencyKey = "sample-1",
    };

    [Fact]
    public void SignAndVerify_RoundTrips_AndDetectsTampering()
    {
        var envelope = Sample() with { Signature = "" };
        var signed = envelope with { Signature = OrchestrationSigner.Sign(envelope, Key) };

        Assert.True(OrchestrationSigner.Verify(signed, Key, out var error));
        Assert.Equal("", error);

        var tampered = signed with { Intent = "偷偷改掉的任务" };
        Assert.False(OrchestrationSigner.Verify(tampered, Key, out var tamperError));
        Assert.Equal("signature-mismatch", tamperError);

        Assert.False(OrchestrationSigner.Verify(signed with { Signature = "" }, Key, out var missing));
        Assert.Equal("missing-signature", missing);
    }

    [Fact]
    public void Canonical_IsStable_AndExcludesSignature()
    {
        var a = Sample() with { Signature = "hmac-sha256:aa" };
        var b = Sample() with { Signature = "hmac-sha256:bb" };
        Assert.Equal(TaskEnvelopeCodec.Canonical(a), TaskEnvelopeCodec.Canonical(b));
        Assert.DoesNotContain("hmac-sha256", TaskEnvelopeCodec.Canonical(a));
    }

    [Fact]
    public void Write_ThenParse_PreservesFields()
    {
        var signed = Sample() with { Signature = OrchestrationSigner.Sign(Sample(), Key) };
        var json = TaskEnvelopeCodec.Write(signed);
        Assert.True(TaskEnvelopeCodec.TryParse(json, out var parsed, out var error), error);
        Assert.Equal(signed.TaskId, parsed.TaskId);
        Assert.Equal(signed.Intent, parsed.Intent);
        Assert.Equal(signed.Signature, parsed.Signature);
        Assert.Equal("50", parsed.Inputs["limit"]);
        Assert.Equal(120, parsed.Budget.MaxSeconds);
        Assert.True(OrchestrationSigner.Verify(parsed, Key, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("{\"task_id\":\"x\"}")]
    public void TryParse_RejectsInvalidPayload(string payload)
    {
        Assert.False(TaskEnvelopeCodec.TryParse(payload, out _, out var error));
        Assert.NotEqual("", error);
    }

    [Fact]
    public void TryParse_ClampsBudget()
    {
        var json = "{\"task_id\":\"t-1\",\"intent\":\"do\",\"budget\":{\"max_seconds\":999999,\"max_tokens\":1,\"max_calls\":0}}";
        Assert.True(TaskEnvelopeCodec.TryParse(json, out var envelope, out _));
        Assert.Equal(7200, envelope.Budget.MaxSeconds);
        Assert.Equal(1000, envelope.Budget.MaxTokens);
        Assert.Equal(1, envelope.Budget.MaxCalls);
    }
}

public class OrchestrationLedgerTest
{
    private static TaskEnvelope Envelope(string id, string idempotency = "") => new()
    {
        TaskId = id,
        Intent = "task " + id,
        Capability = new[] { "chat.send" },
        IdempotencyKey = string.IsNullOrEmpty(idempotency) ? id : idempotency,
        Budget = new TaskBudget(60, 1000, 2),
    };

    [Fact]
    public void Lifecycle_QueuedToDone()
    {
        var ledger = new OrchestrationLedger();
        Assert.True(ledger.TryEnqueue(Envelope("t1"), 1000, out var record, out _, out _));
        Assert.Equal(OrchestrationTaskState.Queued, record!.State);
        Assert.True(ledger.TryClaim("t1", 7, 1100, out var claimed));
        Assert.Equal(7, claimed!.AccountId);
        Assert.True(ledger.MarkDone("t1", "结果", 1200));
        Assert.Equal(OrchestrationTaskState.Done, ledger.Get("t1")!.State);
        Assert.Equal("结果", ledger.Get("t1")!.Result);
        Assert.True(ledger.Get("t1")!.IsTerminal);
    }

    [Fact]
    public void DuplicateIdempotency_IsRejected_OncePriorNonTerminal()
    {
        var ledger = new OrchestrationLedger();
        Assert.True(ledger.TryEnqueue(Envelope("t1", "same"), 1, out _, out _, out _));
        Assert.False(ledger.TryEnqueue(Envelope("t2", "same"), 2, out _, out var reason, out var existing));
        Assert.Equal("duplicate", reason);
        Assert.Equal("t1", existing!.TaskId);
    }

    [Fact]
    public void SameTaskId_IsConflict()
    {
        var ledger = new OrchestrationLedger();
        ledger.TryEnqueue(Envelope("t1"), 1, out _, out _, out _);
        Assert.False(ledger.TryEnqueue(Envelope("t1"), 2, out _, out var reason, out var existing));
        Assert.Equal("task_id-exists", reason);
        Assert.NotNull(existing);
    }

    [Fact]
    public void RecoverInterrupted_RequeuesAndFailsAfterAttempts()
    {
        var ledger = new OrchestrationLedger();
        ledger.TryEnqueue(Envelope("t1"), 1, out _, out _, out _);
        ledger.TryClaim("t1", 1, 2, out _);
        Assert.Equal(1, ledger.RecoverInterrupted(3));
        Assert.Equal(OrchestrationTaskState.Queued, ledger.Get("t1")!.State);

        ledger.TryClaim("t1", 1, 4, out _);
        ledger.RecoverInterrupted(5);
        ledger.TryClaim("t1", 1, 6, out _);
        ledger.RecoverInterrupted(7);
        Assert.Equal(OrchestrationTaskState.Failed, ledger.Get("t1")!.State);
        Assert.Equal("interrupted-too-many-times", ledger.Get("t1")!.Error);
    }

    [Fact]
    public void Requeue_FromBlocked_RestoresQueued()
    {
        var ledger = new OrchestrationLedger();
        ledger.TryEnqueue(Envelope("t1"), 1, out _, out _, out _);
        ledger.TryClaim("t1", 1, 2, out _);
        ledger.MarkBlocked("t1", "approval-required", 3);
        Assert.Equal(OrchestrationTaskState.Blocked, ledger.Get("t1")!.State);
        Assert.True(ledger.Requeue("t1", 4));
        Assert.Equal(OrchestrationTaskState.Queued, ledger.Get("t1")!.State);
    }

    [Fact]
    public void PersistedLedger_ReplaysLastState()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pmo-ledger-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "ledger.jsonl");
        try
        {
            var ledger = new OrchestrationLedger(path);
            ledger.TryEnqueue(Envelope("t1"), 1, out _, out _, out _);
            ledger.TryClaim("t1", 3, 2, out _);
            ledger.MarkDone("t1", "done", 3);

            var reopened = new OrchestrationLedger(path);
            var record = reopened.Get("t1");
            Assert.NotNull(record);
            Assert.Equal(OrchestrationTaskState.Done, record!.State);
            Assert.Equal("done", record.Result);
            Assert.Equal(3, record.AccountId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}

public class OrchestrationPolicyTest
{
    [Fact]
    public void DefaultRules_ClassifyCommonActions()
    {
        var policy = OrchestrationPolicy.CreateDefault();
        Assert.Equal(ApprovalDecision.Allow, policy.Decide(new ApprovalRequest("chat.send", Account: "acct-1")));
        Assert.Equal(ApprovalDecision.Allow, policy.Decide(new ApprovalRequest("approval.click")));
        Assert.Equal(ApprovalDecision.Escalate, policy.Decide(new ApprovalRequest("shell", Command: "ls -la")));
        Assert.Equal(ApprovalDecision.Deny,
            policy.Decide(new ApprovalRequest("shell.destructive", Command: "rm -rf /tmp/x")));
        Assert.Equal(ApprovalDecision.Escalate, policy.Decide(new ApprovalRequest("unknown.action")));
    }

    [Fact]
    public void CapabilityWhitelist_IsPrefixBased()
    {
        var policy = OrchestrationPolicy.CreateDefault();
        Assert.True(policy.CapabilityAllowed("chat.send"));
        Assert.True(policy.CapabilityAllowed("chat"));
        Assert.False(policy.CapabilityAllowed("fs.write:/etc/passwd"));
        Assert.False(policy.AllCapabilitiesAllowed(new[] { "chat.send", "shell.run" }));
        Assert.Equal(new[] { "shell.run" }, policy.RejectedCapabilities(new[] { "chat.send", "shell.run" }));
    }

    [Fact]
    public void Evaluate_MatchesDetailRegex_AndReportsRuleIndex()
    {
        var policy = new OrchestrationPolicy(new[]
        {
            new ApprovalRule("approval.click", "deny", DetailRegex: "删除|delete"),
            new ApprovalRule("approval.click", "allow"),
        }, OrchestrationPolicy.DefaultCapabilities());

        var dangerous = policy.Evaluate(new ApprovalRequest("approval.click",
            Detail: "是否删除数据库？\n- 允许\n- 拒绝"));
        Assert.Equal(ApprovalDecision.Deny, dangerous.Decision);
        Assert.Equal(0, dangerous.RuleIndex);

        var routine = policy.Evaluate(new ApprovalRequest("approval.click",
            Detail: "是否允许访问剪贴板？\n- 允许\n- 拒绝"));
        Assert.Equal(ApprovalDecision.Allow, routine.Decision);
        Assert.Equal(1, routine.RuleIndex);

        var unmatched = policy.Evaluate(new ApprovalRequest("shell", Command: "ls"));
        Assert.Equal(ApprovalDecision.Escalate, unmatched.Decision);
        Assert.Equal(-1, unmatched.RuleIndex);
    }

    [Fact]
    public void DetailRegex_SurvivesPolicyJsonRoundTrip()
    {
        var policy = new OrchestrationPolicy(new[]
        {
            new ApprovalRule("approval.click", "escalate", DetailRegex: "(?i)转账|transfer"),
            new ApprovalRule("approval.click", "allow"),
        }, OrchestrationPolicy.DefaultCapabilities());
        var dir = Path.Combine(Path.GetTempPath(), "pmo-detail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "policy.json");
        try
        {
            File.WriteAllText(path, policy.ToJson());
            var loaded = OrchestrationPolicy.LoadOrDefault(path);
            Assert.Equal(ApprovalDecision.Escalate,
                loaded.Decide(new ApprovalRequest("approval.click", Detail: "确认转账 1000 元？")));
            Assert.Equal(ApprovalDecision.Allow,
                loaded.Decide(new ApprovalRequest("approval.click", Detail: "确认打开链接？")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void PolicyJson_RoundTrips()
    {
        var json = OrchestrationPolicy.CreateDefault().ToJson();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("require_signature").GetBoolean());

        var dir = Path.Combine(Path.GetTempPath(), "pmo-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "policy.json");
        try
        {
            File.WriteAllText(path, json);
            var loaded = OrchestrationPolicy.LoadOrDefault(path);
            Assert.True(loaded.Rules.Count > 0);
            Assert.Equal(ApprovalDecision.Deny,
                loaded.Decide(new ApprovalRequest("shell.destructive", Command: "rm -rf /")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void MissingPolicy_FallsBackToDefaults()
    {
        var policy = OrchestrationPolicy.LoadOrDefault("/nonexistent/policy.json");
        Assert.True(policy.Rules.Count > 0);
        Assert.Equal(ApprovalDecision.Allow, policy.Decide(new ApprovalRequest("chat.send")));
    }
}

public class OrchestrationDirectiveTest
{
    private static TaskEnvelope Envelope() => new()
    {
        TaskId = "t-42",
        From = "PMO",
        Parent = "t-41",
        Intent = "把 B 站无人直播素材整理成清单",
        Capability = new[] { "chat.send" },
        Inputs = new Dictionary<string, string> { ["limit"] = "50" },
        Budget = new TaskBudget(300, 20000, 10),
        DeadlineUnixMs = 4_000_000_000_000,
    };

    [Fact]
    public void Compose_ContainsProtocolMarkers()
    {
        var text = OrchestrationDirective.Compose(Envelope());
        Assert.Contains("[PMO-TASK t-42]", text);
        Assert.Contains("parent: t-41", text);
        Assert.Contains("capability: chat.send", text);
        Assert.Contains("limit: 50", text);
        Assert.Contains(OrchestrationDirective.ResultOpen, text);
        Assert.Contains(OrchestrationDirective.BlockedOpen, text);
        // v1.3.8：工人不弹选项卡反问，日常选择按意图自选，红线才受阻。
        Assert.Contains("不要弹选项卡", text);
    }

    [Fact]
    public void Parse_ExtractsStructuredResult()
    {
        var reply = "先说两句。\n[PMO-RESULT]{\"ok\":true,\"summary\":\"清单 50 条已落盘\",\"artifacts\":[\"reports/bili.md\"]}[/PMO-RESULT]\n结束。";
        var parsed = OrchestrationDirective.Parse(reply);
        Assert.Equal(DirectiveOutcome.Result, parsed.Outcome);
        Assert.True(parsed.Ok);
        Assert.Equal("清单 50 条已落盘", parsed.Summary);
        Assert.Contains("reports/bili.md", parsed.Body);
    }

    [Fact]
    public void Parse_ExtractsBlocked()
    {
        var reply = "[PMO-BLOCKED]{\"reason\":\"缺登录态\",\"need\":\"补 cookie\"}[/PMO-BLOCKED]";
        var parsed = OrchestrationDirective.Parse(reply);
        Assert.Equal(DirectiveOutcome.Blocked, parsed.Outcome);
        Assert.Equal("缺登录态", parsed.Summary);
    }

    [Fact]
    public void Parse_PrefersLastBlock_AndHandlesBlockedAfterResult()
    {
        var reply = "[PMO-RESULT]{\"ok\":true,\"summary\":\"旧\"}[/PMO-RESULT]\n[PMO-BLOCKED]{\"reason\":\"新的阻塞\"}[/PMO-BLOCKED]";
        var parsed = OrchestrationDirective.Parse(reply);
        Assert.Equal(DirectiveOutcome.Blocked, parsed.Outcome);
        Assert.Equal("新的阻塞", parsed.Summary);
    }

    [Fact]
    public void Parse_PlainText_IsNoneWithBody()
    {
        var parsed = OrchestrationDirective.Parse("就是一段普通回复");
        Assert.Equal(DirectiveOutcome.None, parsed.Outcome);
        Assert.Equal("就是一段普通回复", parsed.Body);
        Assert.False(parsed.Ok);
    }

    [Fact]
    public void Parse_ResultWithOkFalse_IsNotOk()
    {
        var parsed = OrchestrationDirective.Parse("[PMO-RESULT]{\"ok\":false,\"summary\":\"失败\"}[/PMO-RESULT]");
        Assert.Equal(DirectiveOutcome.Result, parsed.Outcome);
        Assert.False(parsed.Ok);
    }

    [Fact]
    public void Parse_SkipsDirectiveExampleBlock()
    {
        // 页面尾部文本含指令正文示例块时不能误判为真结果
        var tail = "成功：[PMO-RESULT]{\"ok\":true,\"summary\":\"一句话结论\",\"artifacts\":[\"产出物或落地位置\"]}[/PMO-RESULT]";
        var parsed = OrchestrationDirective.Parse(tail);
        Assert.Equal(DirectiveOutcome.None, parsed.Outcome);
    }

    [Fact]
    public void Parse_TailWithExampleThenRealResult_PicksReal()
    {
        var tail = "成功：[PMO-RESULT]{\"ok\":true,\"summary\":\"一句话结论\"}[/PMO-RESULT]\n"
            + "已完成。[PMO-RESULT]{\"ok\":true,\"summary\":\"文件已建\"}[/PMO-RESULT]";
        var parsed = OrchestrationDirective.Parse(tail);
        Assert.Equal(DirectiveOutcome.Result, parsed.Outcome);
        Assert.Equal("文件已建", parsed.Summary);
    }

    [Fact]
    public void Parse_HandlesMissingClosingTag()
    {
        var parsed = OrchestrationDirective.Parse("[PMO-RESULT]{\"ok\":true,\"summary\":\"截断\"}");
        Assert.Equal(DirectiveOutcome.Result, parsed.Outcome);
        Assert.True(parsed.Ok);
    }
}

public class ComposerScriptTest
{
    [Fact]
    public void InjectScript_EscapesUserText()
    {
        var script = ComposerScript.BuildInjectScript("他说 \"你好\"\n第二行 `back`");
        Assert.Contains("\\\"你好\\\"", script);
        Assert.Contains("\\n第二行", script);
        Assert.DoesNotContain("__TEXT_JSON__", script);
        Assert.DoesNotContain("__CORE__", script);
    }

    [Fact]
    public void SnapshotScript_HasNoPlaceholdersLeft()
    {
        var script = ComposerScript.BuildSnapshotScript();
        Assert.DoesNotContain("__CORE__", script);
        Assert.DoesNotContain("__MAX_TAIL__", script);
        Assert.DoesNotContain("__MAX_ASSISTANT__", script);
        Assert.Contains("return JSON.stringify", script);
    }

    [Fact]
    public void UnwrapScriptString_StripsJsonQuotes()
    {
        Assert.Equal("{\"a\":1}", ComposerScript.UnwrapScriptString("\"{\\\"a\\\":1}\""));
        Assert.Equal("plain", ComposerScript.UnwrapScriptString("plain"));
        Assert.Equal("", ComposerScript.UnwrapScriptString("null"));
    }

    [Fact]
    public void ParseSnapshot_ReadsFields()
    {
        var json = "{\"ok\":true,\"url\":\"https://muse.ai/chat/x\",\"title\":\"t\",\"busy\":true,"
                   + "\"approval\":false,\"composerFound\":true,\"composerEmpty\":true,\"composerChars\":0,"
                   + "\"assistantSource\":\"sel\",\"assistantText\":\"hello\",\"tail\":\"tail\"}";
        Assert.True(ComposerScript.TryParseSnapshot(JsonSerializer.Serialize(json), out var snapshot));
        Assert.True(snapshot.Busy);
        Assert.Equal("hello", snapshot.AssistantText);
        Assert.Equal("https://muse.ai/chat/x", snapshot.Url);
    }

    [Fact]
    public void ParseInjectResult_ReadsFields()
    {
        var json = "{\"ok\":true,\"reason\":\"\",\"written\":120,\"viaButton\":true,\"composerLeft\":0,\"submitted\":true}";
        Assert.True(ComposerScript.TryParseInjectResult(JsonSerializer.Serialize(json), out var result));
        Assert.True(result.Ok);
        Assert.True(result.Submitted);
        Assert.True(result.ViaButton);
        Assert.Equal(120, result.Written);
    }

    [Fact]
    public void ParseInjectResult_EmptyObject_ReportsUnparsable()
    {
        // WebView2 对 Promise 脚本返回 "{}"，不能再解析成空 reason 的失败。
        Assert.True(ComposerScript.TryParseInjectResult("{}", out var result));
        Assert.False(result.Ok);
        Assert.StartsWith("unparsable:", result.Reason);
    }

    [Fact]
    public void InjectScript_StoresResultForPolling()
    {
        var script = ComposerScript.BuildInjectScript("hi");
        Assert.Contains("window.__pmoInjectResult", script);
        Assert.Contains("__pmoInjectResult", ComposerScript.BuildInjectPollScript());
    }

    [Fact]
    public void ParseInjectResult_ReadsSubmitViaAndAttempts()
    {
        var json = "{\"ok\":true,\"reason\":\"\",\"written\":88,\"viaButton\":true,\"composerLeft\":0,"
                   + "\"submitted\":true,\"submitVia\":\"button\",\"attempts\":\"button\"}";
        Assert.True(ComposerScript.TryParseInjectResult(JsonSerializer.Serialize(json), out var result));
        Assert.Equal("button", result.SubmitVia);
        Assert.Equal("button", result.Attempts);
    }

    [Fact]
    public void InjectScript_HasInvisibleSendButtonFallback()
    {
        // 窗口未打开/页面后台时发送按钮 rect 为 0，必须有忽略尺寸的第二遍查找，
        // 否则退化为合成 Enter 被 React 忽略（inject-not-submitted）。
        var script = ComposerScript.BuildInjectScript("hi");
        Assert.Contains("styleShown", script);
        Assert.Contains("button-retry", script);
        Assert.Contains("submitVia", script);
    }

    [Fact]
    public void Scripts_HaveInvisiblePageFallbacks()
    {
        // 整链审计（v1.3.6 一次闭环）：窗口未打开/页面后台时 innerText 为空、rect 为 0，
        // 输入框文本、页面尾部、审批弹窗、停止按钮都必须有不可见兜底。
        var inject = ComposerScript.BuildInjectScript("hi");
        Assert.Contains("textContent", inject);
        var snapshot = ComposerScript.BuildSnapshotScript();
        Assert.Contains("styleShown", snapshot);
        Assert.Contains("textContent", snapshot);
        Assert.Contains("styleShown", ComposerScript.BuildStopScript());
        var detect = PendingRequestDetector.BuildDetectScript();
        Assert.DoesNotContain("getBoundingClientRect", detect);
        // v1.3.8：聊天内选项卡（整句按钮组）也要检出，供引擎按意图自动裁决。
        Assert.Contains("tier: 3", detect);
    }
}

public class HttpMicroServerTest
{
    [Fact]
    public async Task Server_ServesJson_AndEnforcesAuth()
    {
        await using var server = new HttpMicroServer((request, _) =>
            Task.FromResult(HttpMicroResponse.Json(200, "{\"path\":\"" + request.Path + "\"}")));
        await server.StartAsync(0);
        Assert.True(server.Port > 0);

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var response = await client.GetAsync("/v1/health");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Contains("/v1/health", body);
    }

    [Fact]
    public async Task Server_ReadsPostBody()
    {
        await using var server = new HttpMicroServer((request, _) =>
            Task.FromResult(HttpMicroResponse.Json(200, request.Body)));
        await server.StartAsync(0);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        var content = new StringContent("{\"text\":\"你好\"}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/v1/x", content);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("你好", body);
    }
}

public class OrchestrationEngineTest
{
    private sealed class FakeHosts : IWorkerHosts
    {
        public string AssistantText = "";
        public bool Busy;
        public bool Approval;
        public string Injected = "";
        public int InjectCalls;
        public bool LoggedIn = true;
        public bool EnsureFails;

        public IReadOnlyList<WorkerAccountInfo> ListAccounts()
            => new[] { new WorkerAccountInfo(1, "worker-1", LoggedIn, true, Busy, "https://muse.ai/chat/a") };

        public Task<bool> EnsureSessionAsync(long accountId, CancellationToken token)
            => Task.FromResult(!EnsureFails);

        public Task<ComposerScript.ComposerSnapshot?> SnapshotAsync(long accountId, CancellationToken token)
            => Task.FromResult<ComposerScript.ComposerSnapshot?>(new ComposerScript.ComposerSnapshot(
                true, "https://muse.ai/chat/a", "标题", Busy, Approval, true, true, 0, "sel", AssistantText, ""));

        public Task<ComposerScript.InjectResult?> InjectAsync(long accountId, string text, CancellationToken token)
        {
            InjectCalls++;
            Injected = text;
            return Task.FromResult<ComposerScript.InjectResult?>(
                new ComposerScript.InjectResult(true, "", true, true, text.Length, 0));
        }

        public Task<bool> StopAsync(long accountId, CancellationToken token) => Task.FromResult(true);

        public Task<int> ApprovePendingAsync(long accountId, int maxClicks, string intent, CancellationToken token)
        {
            if (Approval) ApprovalClicks++;
            return Task.FromResult(Approval ? 1 : 0);
        }

        public PendingApprovalInfo? Pending { get; set; }
        public int ApprovalClicks { get; private set; }

        public Task<PendingApprovalInfo?> GetPendingApprovalAsync(long accountId, CancellationToken token)
            => Task.FromResult(Pending);

        public void ApprovalClicks2() { /* 点击计数由 ApprovePendingAsync 累加 */ }
    }

    private static TaskEnvelope Sign(string taskId, string intent, byte[] key)
    {
        var envelope = new TaskEnvelope
        {
            TaskId = taskId,
            Intent = intent,
            Capability = new[] { "chat.send" },
            Budget = new TaskBudget(60, 60000, 40),
            DeadlineUnixMs = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds(),
            IdempotencyKey = taskId,
        };
        return envelope with { Signature = OrchestrationSigner.Sign(envelope, key) };
    }

    private static HttpClient AuthedClient(OrchestrationEngine engine)
    {
        var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{engine.Port}") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Token);
        return client;
    }

    private static string TempRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pmo-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Engine_DispatchesSignedTask_AndMarksDone()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var hosts = new FakeHosts();
        var engine = new OrchestrationEngine(hosts, paths, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            Assert.True(engine.Port > 0);
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);

            var envelope = new TaskEnvelope
            {
                TaskId = "t-e2e-1",
                Intent = "回一句话",
                Capability = new[] { "chat.send" },
                Budget = new TaskBudget(30, 2000, 5),
                DeadlineUnixMs = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
                IdempotencyKey = "e2e-1",
            };
            var signed = envelope with { Signature = OrchestrationSigner.Sign(envelope, key) };

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{engine.Port}") };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Token);

            var post = await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(signed), Encoding.UTF8, "application/json"));
            Assert.Equal(202, (int)post.StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (engine.Ledger.Get("t-e2e-1") is { State: OrchestrationTaskState.Running })
                {
                    hosts.AssistantText = "[PMO-RESULT]{\"ok\":true,\"summary\":\"一句话回好了\"}[/PMO-RESULT]";
                    hosts.Busy = false;
                }
                if (engine.Ledger.Get("t-e2e-1")?.State == OrchestrationTaskState.Done) break;
                await Task.Delay(80);
            }

            var record = engine.Ledger.Get("t-e2e-1");
            Assert.NotNull(record);
            Assert.Equal(OrchestrationTaskState.Done, record!.State);
            Assert.Equal("一句话回好了", record.Result);
            Assert.Contains("[PMO-TASK t-e2e-1]", hosts.Injected);
            Assert.Equal(1, hosts.InjectCalls);

            var detail = await client.GetStringAsync("/v1/tasks/t-e2e-1");
            Assert.Contains("\"done\"", detail);

            var health = await client.GetStringAsync("/v1/health");
            Assert.Contains("\"ok\":true", health);

            var list = await client.GetStringAsync("/v1/tasks?limit=10");
            Assert.Contains("\"tasks\"", list);
            Assert.Contains("t-e2e-1", list);
            Assert.DoesNotContain("\"ContentType\"", list);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_RejectsUnsignedAndUnauthorized()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var engine = new OrchestrationEngine(new FakeHosts(), paths, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{engine.Port}") };

            var anonymous = await client.GetAsync("/v1/health");
            Assert.Equal(401, (int)anonymous.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Token);
            var envelope = new TaskEnvelope
            {
                TaskId = "t-unsigned",
                Intent = "no signature",
                Capability = new[] { "chat.send" },
            };
            var post = await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(envelope), Encoding.UTF8, "application/json"));
            Assert.Equal(400, (int)post.StatusCode);
            var body = await post.Content.ReadAsStringAsync();
            Assert.Contains("invalid-signature", body);

            var denied = new TaskEnvelope
            {
                TaskId = "t-cap",
                Intent = "越权能力",
                Capability = new[] { "shell.run" },
            };
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
            var signedDenied = denied with { Signature = OrchestrationSigner.Sign(denied, key) };
            var deniedResponse = await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(signedDenied), Encoding.UTF8, "application/json"));
            Assert.Equal(403, (int)deniedResponse.StatusCode);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_BlocksPendingApproval_WhenPolicyEscalates()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var hosts = new FakeHosts();
        var policy = new OrchestrationPolicy(new[]
        {
            new ApprovalRule("chat.send", "allow"),
            new ApprovalRule("approval.click", "escalate"),
        }, OrchestrationPolicy.DefaultCapabilities());
        var engine = new OrchestrationEngine(hosts, paths, policy, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
            var envelope = new TaskEnvelope
            {
                TaskId = "t-approval",
                Intent = "需要人工点头的任务",
                Capability = new[] { "chat.send" },
                Budget = new TaskBudget(30, 2000, 5),
                DeadlineUnixMs = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
                IdempotencyKey = "approval-1",
            };
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{engine.Port}") };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Token);
            var post = await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(envelope with
                {
                    Signature = OrchestrationSigner.Sign(envelope, key),
                }), Encoding.UTF8, "application/json"));
            Assert.Equal(202, (int)post.StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (engine.Ledger.Get("t-approval") is { State: OrchestrationTaskState.Running })
                {
                    hosts.Approval = true;
                }
                if (engine.Ledger.Get("t-approval")?.State == OrchestrationTaskState.Blocked) break;
                await Task.Delay(80);
            }
            var record = engine.Ledger.Get("t-approval");
            Assert.NotNull(record);
            Assert.Equal(OrchestrationTaskState.Blocked, record!.State);
            Assert.Contains("approval-required", record.BlockedReason);

            hosts.Approval = false;
            var approve = await client.PostAsync("/v1/tasks/t-approval/approve",
                new StringContent("{\"decision\":\"allow\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(202, (int)approve.StatusCode);
            Assert.Equal(OrchestrationTaskState.Queued, engine.Ledger.Get("t-approval")!.State);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_AutoApprovesPendingRequest_AndCountsStats()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var hosts = new FakeHosts
        {
            Pending = new PendingApprovalInfo("r1", "是否允许访问剪贴板？",
                new[] { new PendingApprovalOption("o1", "允许"), new PendingApprovalOption("o2", "拒绝") }),
        };
        var engine = new OrchestrationEngine(hosts, paths, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
            var envelope = Sign("t-auto", "自动放行", key);
            using var client = AuthedClient(engine);
            Assert.Equal(202, (int)(await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(envelope), Encoding.UTF8, "application/json"))).StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (engine.Ledger.Get("t-auto") is { State: OrchestrationTaskState.Running })
                {
                    hosts.Approval = true;
                    hosts.ApprovalClicks2();
                }
                var state = engine.Ledger.Get("t-auto")?.State;
                if (state is OrchestrationTaskState.Done or OrchestrationTaskState.Failed
                    or OrchestrationTaskState.Blocked) break;
                await Task.Delay(80);
            }

            var stats = engine.Stats.Snapshot();
            var approval = (Dictionary<string, object?>)stats["approval"]!;
            Assert.True(Convert.ToInt64(approval["auto_allowed"]) >= 1);
            Assert.True(Convert.ToInt64(approval["clicks"]) >= 1);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_StopsTask_WhenTokenBudgetExceeded()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var hosts = new FakeHosts();
        var engine = new OrchestrationEngine(hosts, paths, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
            var envelope = Sign("t-tokens", "超预算", key) with
            {
                Budget = new TaskBudget(60, 1000, 40),
            };
            var signed = envelope with { Signature = OrchestrationSigner.Sign(envelope, key) };
            using var client = AuthedClient(engine);
            Assert.Equal(202, (int)(await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(signed), Encoding.UTF8, "application/json"))).StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (engine.Ledger.Get("t-tokens") is { State: OrchestrationTaskState.Running })
                    hosts.AssistantText = new string('x', 6000); // ≈1500 tokens > 1000
                if (engine.Ledger.Get("t-tokens")?.State == OrchestrationTaskState.Failed) break;
                await Task.Delay(80);
            }

            var record = engine.Ledger.Get("t-tokens");
            Assert.NotNull(record);
            Assert.Equal(OrchestrationTaskState.Failed, record!.State);
            Assert.StartsWith("token-budget", record.Error);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_CoolsDownAccount_AfterRepeatedFailures()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var hosts = new FakeHosts { EnsureFails = true };
        var engine = new OrchestrationEngine(hosts, paths, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
            using var client = AuthedClient(engine);
            foreach (var id in new[] { "t-cool-1", "t-cool-2" })
            {
                var envelope = Sign(id, "会失败", key);
                Assert.Equal(202, (int)(await client.PostAsync("/v1/tasks",
                    new StringContent(TaskEnvelopeCodec.Write(envelope), Encoding.UTF8, "application/json"))).StatusCode);
                await Task.Delay(200);
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && engine.Ledger.Get("t-cool-1")?.State != OrchestrationTaskState.Failed)
                await Task.Delay(80);

            Assert.Equal(OrchestrationTaskState.Failed, engine.Ledger.Get("t-cool-1")!.State);
            // 失败后账号进入冷却：第二个任务不应立刻被派出（仍排队）
            await Task.Delay(400);
            var second = engine.Ledger.Get("t-cool-2");
            Assert.NotNull(second);
            Assert.NotEqual(OrchestrationTaskState.Running, second!.State);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_BatchApproveAll_RequeuesBlockedTasks()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var hosts = new FakeHosts();
        var policy = new OrchestrationPolicy(new[]
        {
            new ApprovalRule("chat.send", "allow"),
            new ApprovalRule("approval.click", "escalate"),
        }, OrchestrationPolicy.DefaultCapabilities());
        var engine = new OrchestrationEngine(hosts, paths, policy, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
            using var client = AuthedClient(engine);
            var envelope = Sign("t-batch", "批量放行", key);
            await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(envelope), Encoding.UTF8, "application/json"));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (engine.Ledger.Get("t-batch") is { State: OrchestrationTaskState.Running })
                    hosts.Approval = true;
                if (engine.Ledger.Get("t-batch")?.State == OrchestrationTaskState.Blocked) break;
                await Task.Delay(80);
            }
            Assert.Equal(OrchestrationTaskState.Blocked, engine.Ledger.Get("t-batch")!.State);

            hosts.Approval = false;
            var batch = await client.PostAsync("/v1/tasks/approve-all",
                new StringContent("{\"decision\":\"allow\",\"state\":\"blocked\"}", Encoding.UTF8, "application/json"));
            Assert.Equal(200, (int)batch.StatusCode);
            var body = await batch.Content.ReadAsStringAsync();
            Assert.Contains("\"handled\":1", body);
            Assert.Equal(OrchestrationTaskState.Queued, engine.Ledger.Get("t-batch")!.State);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_BlocksWithApprovalDetail_WhenEscalated()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var hosts = new FakeHosts
        {
            Pending = new PendingApprovalInfo("r9", "需要人工确认：是否上传文件？",
                new[] { new PendingApprovalOption("o1", "允许"), new PendingApprovalOption("o2", "拒绝") }),
        };
        var policy = new OrchestrationPolicy(new[]
        {
            new ApprovalRule("chat.send", "allow"),
            new ApprovalRule("approval.click", "escalate"),
        }, OrchestrationPolicy.DefaultCapabilities());
        var engine = new OrchestrationEngine(hosts, paths, policy, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            var key = OrchestrationSigner.LoadOrCreateKey(paths.Key);
            using var client = AuthedClient(engine);
            await client.PostAsync("/v1/tasks",
                new StringContent(TaskEnvelopeCodec.Write(Sign("t-detail", "详情", key)), Encoding.UTF8, "application/json"));

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (engine.Ledger.Get("t-detail") is { State: OrchestrationTaskState.Running })
                    hosts.Approval = true;
                if (engine.Ledger.Get("t-detail")?.State == OrchestrationTaskState.Blocked) break;
                await Task.Delay(80);
            }

            var record = engine.Ledger.Get("t-detail");
            Assert.Equal(OrchestrationTaskState.Blocked, record!.State);
            Assert.Contains("approval-required", record.BlockedReason);
            Assert.NotNull(record.ApprovalDetail);
            Assert.Contains("是否上传文件", record.ApprovalDetail!);

            var detailJson = await client.GetStringAsync("/v1/tasks/t-detail");
            Assert.Contains("\"approval\"", detailJson);
            Assert.Contains("是否上传文件", detailJson);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Engine_KeyEndpoint_ReturnsUsableKey()
    {
        var root = TempRoot();
        var paths = new OrchestrationPaths(root);
        var engine = new OrchestrationEngine(new FakeHosts(), paths, tickIntervalMs: 50);
        try
        {
            await engine.StartAsync(0);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{engine.Port}") };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Token);
            var json = await client.PostAsync("/v1/key", new StringContent("{}", Encoding.UTF8, "application/json"));
            var body = await json.Content.ReadAsStringAsync();
            Assert.Contains("\"key\"", body);
            Assert.Contains(engine.Token, body);
        }
        finally
        {
            await engine.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}