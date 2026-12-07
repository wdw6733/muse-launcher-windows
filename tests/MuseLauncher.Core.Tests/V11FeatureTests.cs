using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class V11FeatureTests
{
    [Fact]
    public void ThemeHelper_PreservesExistingCookieFieldsAndUpdatesMode()
    {
        var existing = Uri.EscapeDataString("{\"mode\":\"light\",\"accent\":\"blue\",\"chatTheme\":\"ocean\"}");
        var updated = ThemeHelper.BuildUpdatedThemeCookieValue(existing, isDark: true);
        var decoded = Uri.UnescapeDataString(updated);

        Assert.Contains("\"mode\":\"dark\"", decoded);
        Assert.Contains("\"accent\":\"blue\"", decoded);
        Assert.Contains("\"chatTheme\":\"ocean\"", decoded);
    }

    [Fact]
    public void ThemeHelper_HandlesEmptyOrInvalidCookie()
    {
        var updated = ThemeHelper.BuildUpdatedThemeCookieValue("not-json", isDark: false);
        Assert.Equal("{\"mode\":\"light\"}", Uri.UnescapeDataString(updated));

        var script = ThemeHelper.BuildDomThemeSyncScript(true);
        Assert.Contains("classList.add(mode)", script);
        Assert.Contains("('dark')", script);
    }

    [Fact]
    public void MuseUrlHelper_ClassifiesMuseAndExternalPages()
    {
        Assert.True(MuseUrlHelper.IsMusePage("https://muse.ai/"));
        Assert.True(MuseUrlHelper.IsMusePage("https://app.muse.ai/chat/123"));
        Assert.False(MuseUrlHelper.IsMusePage("https://notmuse.ai/"));
        Assert.False(MuseUrlHelper.IsExternalPage("https://muse.ai/"));
        Assert.False(MuseUrlHelper.IsExternalPage("about:blank"));
        Assert.False(MuseUrlHelper.IsExternalPage("blob:https://muse.ai/1234"));
        Assert.True(MuseUrlHelper.IsExternalPage("https://example.com/article"));
        Assert.Equal("example.com", MuseUrlHelper.DisplayHost("https://example.com/article"));
    }

    [Fact]
    public void MuseUrlHelper_AllowsBlobDataAndTrustedPermissions()
    {
        Assert.True(MuseUrlHelper.IsAllowedNavigationUri("https://muse.ai/"));
        Assert.True(MuseUrlHelper.IsAllowedNavigationUri("about:blank"));
        Assert.True(MuseUrlHelper.IsAllowedNavigationUri("blob:https://muse.ai/abc"));
        Assert.True(MuseUrlHelper.IsAllowedNavigationUri("data:text/html,hello"));
        Assert.False(MuseUrlHelper.IsAllowedNavigationUri("file:///C:/Windows/System32"));

        Assert.True(MuseUrlHelper.IsTrustedWebPermissionOrigin("https://muse.ai/call"));
        Assert.True(MuseUrlHelper.IsTrustedWebPermissionOrigin("https://cdn.metaaiusercontent.com/x"));
        Assert.False(MuseUrlHelper.IsTrustedWebPermissionOrigin("https://evil.example/"));
        Assert.True(MuseUrlHelper.IsInAppAuthHost("https://accounts.google.com/o/oauth2"));
        Assert.False(MuseUrlHelper.IsInAppAuthHost("https://github.com/"));
    }

    [Fact]
    public void AppUpdateHelper_ComparesSemverAndPreReleaseCorrectly()
    {
        Assert.True(AppUpdateHelper.IsNewerVersion("v1.1.0", "1.0.4"));
        Assert.True(AppUpdateHelper.IsNewerVersion("1.1.0", "1.1.0-beta.1"));
        Assert.True(AppUpdateHelper.IsNewerVersion("1.1.0-beta.2", "1.1.0-beta.1"));
        Assert.True(AppUpdateHelper.IsNewerVersion("1.2.0-beta.1", "1.1.0"));
        Assert.False(AppUpdateHelper.IsNewerVersion("1.1.0-beta.1", "1.1.0"));
        Assert.False(AppUpdateHelper.IsNewerVersion("v1.0.4", "1.0.4"));
        Assert.False(AppUpdateHelper.IsNewerVersion("invalid", "1.0.4"));
    }

    [Fact]
    public void AppUpdateHelper_ParsesReleaseJsonAndSkipsSmokeZip()
    {
        const string json = """
        {
          "tag_name": "v1.1.0",
          "name": "Muse Launcher v1.1.0",
          "body": "## 更新内容\n- **日夜模式** 联动\n- `图片头像` 支持",
          "html_url": "https://github.com/seekstars306/muse-launcher-windows/releases/tag/v1.1.0",
          "assets": [
            {
              "name": "MuseLauncher-WindowsSmoke-v1.1.0.zip",
              "browser_download_url": "https://example.com/smoke.zip",
              "size": 1000
            },
            {
              "name": "MuseLauncher-win-x64-v1.1.0.zip",
              "browser_download_url": "https://example.com/main.zip",
              "size": 52428800
            }
          ]
        }
        """;

        var info = AppUpdateHelper.ParseReleaseJson(json);
        Assert.NotNull(info);
        Assert.Equal("1.1.0", info!.VersionName);
        Assert.Equal("MuseLauncher-win-x64-v1.1.0.zip", info.AssetName);
        Assert.Equal("https://example.com/main.zip", info.AssetUrl);
        Assert.Equal(52428800, info.AssetSizeBytes);
        Assert.Contains("• 日夜模式 联动", info.Notes);
        Assert.Contains("• 图片头像 支持", info.Notes);
    }

    [Fact]
    public void AppUpdateHelper_RespectsAutoCheckInterval()
    {
        Assert.True(AppUpdateHelper.ShouldAutoCheck(0, 1000));
        Assert.False(AppUpdateHelper.ShouldAutoCheck(1000, 1000 + AppUpdateHelper.AutoCheckIntervalMs - 1));
        Assert.True(AppUpdateHelper.ShouldAutoCheck(1000, 1000 + AppUpdateHelper.AutoCheckIntervalMs));
    }

    [Fact]
    public void IdleSuspendPolicy_SkipsCurrentSuspendedAndBusySessions()
    {
        const long now = 1_000_000;
        var list = new[]
        {
            new IdleSuspendPolicy.SessionActivity(1, IsCurrent: true, IsSuspended: false, IsBusy: false, now - 500_000),
            new IdleSuspendPolicy.SessionActivity(2, IsCurrent: false, IsSuspended: true, IsBusy: false, now - 500_000),
            new IdleSuspendPolicy.SessionActivity(3, IsCurrent: false, IsSuspended: false, IsBusy: true, now - 500_000),
            new IdleSuspendPolicy.SessionActivity(4, IsCurrent: false, IsSuspended: false, IsBusy: false, now - 60_000),
            new IdleSuspendPolicy.SessionActivity(5, IsCurrent: false, IsSuspended: false, IsBusy: false, now - 200_000),
        };

        var toSuspend = IdleSuspendPolicy.SelectAccountsToSuspend(list, now);
        Assert.Equal(new[] { 5L }, toSuspend);
    }

    [Fact]
    public void LaunchCommands_ParseSafeNavigation_OnlyAllowsAccountAndFullscreen()
    {
        var cmd = LaunchCommands.ParseSafeNavigation(new[]
        {
            "--account=3", "--fullscreen=true", "--del_account=3", "--add_account", "--dump_auth", "--show_drawer"
        });
        Assert.Equal(3, cmd.StartAccount);
        Assert.True(cmd.HasFullscreen);
        Assert.True(cmd.Fullscreen);
        Assert.False(cmd.HasDelAccount);
        Assert.False(cmd.AddAccount);
        Assert.False(cmd.DumpAuth);
        Assert.False(cmd.ShowDrawer);
    }

    [Fact]
    public void AccountJsonCodec_RoundTripsAvatarImageAndRemainsBackwardCompatible()
    {
        var acc = new Account(1, "测试号") { Avatar = "测", AvatarImage = "acct_1_123.png" };
        var json = AccountJsonCodec.ToJson(new[] { acc });
        Assert.NotNull(json);
        var parsed = AccountJsonCodec.FromJsonOrNull(json);
        Assert.NotNull(parsed);
        Assert.Single(parsed!);
        Assert.Equal("acct_1_123.png", parsed![0].AvatarImage);

        // 旧格式无 avatarImage 字段也能正常反序列化
        var legacy = AccountJsonCodec.FromJsonOrNull("[{\"id\":2,\"name\":\"旧账号\",\"avatar\":\"m\"}]");
        Assert.NotNull(legacy);
        Assert.Equal("", legacy![0].AvatarImage);
    }

    [Fact]
    public void AccountsStore_PersistsThemeDownloadDirAndUpdateCheck()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "muse-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "accounts.json");
            var store1 = new AccountsStore(new FileKeyValueStore(path));
            Assert.True(store1.IsDarkTheme());
            Assert.Equal("", store1.GetDownloadDirectory());
            Assert.Equal(0, store1.GetLastUpdateCheckAt());

            store1.SetDarkTheme(false);
            store1.SetDownloadDirectory(@"D:\MuseDownloads");
            store1.SetLastUpdateCheckAt(1730000000000L);

            var store2 = new AccountsStore(new FileKeyValueStore(path));
            Assert.False(store2.IsDarkTheme());
            Assert.Equal(@"D:\MuseDownloads", store2.GetDownloadDirectory());
            Assert.Equal(1730000000000L, store2.GetLastUpdateCheckAt());
            Assert.False(store2.IsAutoApproveEnabled());
            Assert.False(store2.IsTaskBoardEnabled());

            store2.SetAutoApproveLevel(AutoApproveHelper.LevelMultiAccount);
            store2.SetTaskBoardEnabled(true);
            var store3 = new AccountsStore(new FileKeyValueStore(path));
            Assert.True(store3.IsAutoApproveEnabled());
            Assert.Equal(AutoApproveHelper.LevelMultiAccount, store3.GetAutoApproveLevel());
            Assert.True(store3.IsTaskBoardEnabled());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AutoApproveHelper_GeneratesSafeIdempotentScriptWithoutWorkerOrReflow()
    {
        var stop = AutoApproveHelper.BuildSyncScript(AutoApproveHelper.LevelOff);
        var fg = AutoApproveHelper.BuildSyncScript(AutoApproveHelper.LevelForeground);
        var multi = AutoApproveHelper.BuildSyncScript(AutoApproveHelper.LevelMultiAccount);
        var bg = AutoApproveHelper.BuildSyncScript(AutoApproveHelper.LevelFullBackground);

        Assert.Contains("window.__museAutoApprove.stop()", stop);
        Assert.DoesNotContain("window.__museAutoApprove.start(", stop);

        Assert.Contains("window.__museAutoApprove.start(false);", fg);
        Assert.Contains("window.__museAutoApprove.start(true);", multi);
        Assert.Contains("window.__museAutoApprove.start(true);", bg);
        Assert.Contains("document.visibilityState === 'hidden'", fg);
        Assert.Contains("stateOf(surface)", fg);
        Assert.Contains("fallbackFirstSeen.get(surface)", fg);
        Assert.Contains("scanStyleCache", fg);
        Assert.Contains("onMutations", fg);
        Assert.Contains("RE_APPROVAL_ARIA", fg);
        Assert.Contains("RE_RECORD_ARIA", fg);
        Assert.DoesNotContain("new Worker", fg);
        Assert.DoesNotContain("innerText", fg);

        Assert.Equal(AutoApproveHelper.LevelOff, AutoApproveHelper.ClampLevel(-5));
        Assert.Equal(AutoApproveHelper.LevelStrongReminder, AutoApproveHelper.ClampLevel(99));
    }

    [Fact]
    public void TaskBoardStore_LifecycleMigrationOrderingAndCleanupWork()
    {
        var board = new TaskBoardStore();
        Assert.False(board.HasRunningTask(1));

        // 1. 账号 1 从首页 "/" 发起任务，随后跳转到 "/chat/c100"
        Assert.True(board.ReportEvent(1, "started", "https://muse.ai/", "帮我分析一下财报", "", 1_000));
        Assert.True(board.HasRunningTask(1));
        Assert.True(board.ReportEvent(1, "progress", "https://muse.ai/chat/c100?ref=1#top", "", "正在检索…", 2_500));

        var snap = board.Snapshot();
        Assert.Single(snap.Tasks);
        Assert.Equal("1:https://muse.ai/chat/c100", snap.Tasks[0].Key);
        Assert.Equal("帮我分析一下财报", snap.Tasks[0].Title);
        Assert.Equal(TaskBriefState.Running, snap.Tasks[0].State);

        // 2. 账号 2 发起任务后触发审批（NeedsReview 应排在最前）
        Assert.True(board.ReportEvent(2, "started", "https://muse.ai/chat/c200", "跑一下构建脚本", "", 3_000));
        Assert.True(board.ReportEvent(2, "review", "https://muse.ai/chat/c200", "", "等待审核确认", 3_500));

        // 3. 账号 1 完成（Completed 排在最后）
        Assert.True(board.ReportEvent(1, "completed", "https://muse.ai/chat/c100", "", "已完成财务摘要", 4_000));
        Assert.False(board.HasRunningTask(1));
        Assert.True(board.HasRunningTask(2));

        snap = board.Snapshot();
        Assert.Equal(2, snap.TotalCount);
        Assert.Equal(0, snap.RunningCount);
        Assert.Equal(1, snap.NeedsReviewCount);
        Assert.Equal(1, snap.CompletedCount);
        Assert.Equal(2, snap.Tasks[0].AccountId);
        Assert.Equal(TaskBriefState.NeedsReview, snap.Tasks[0].State);
        Assert.Equal(1, snap.Tasks[1].AccountId);
        Assert.Equal(TaskBriefState.Completed, snap.Tasks[1].State);

        // 4. MarkEvicted 使 HasRunningTask 返回 false（避免一直标为未休眠）
        board.MarkEvicted(2);
        Assert.False(board.HasRunningTask(2));
        Assert.True(board.Snapshot().Tasks[0].Evicted);

        // 5. 单独移除与全部清除
        Assert.True(board.Remove(snap.Tasks[1].Key));
        Assert.Equal(1, board.Snapshot().TotalCount);
        Assert.Equal(1, board.ClearAll());
        Assert.Equal(0, board.Snapshot().TotalCount);
    }

    [Fact]
    public void TaskBoardStore_ParseEventJson_ValidatesEnvelopeSafely()
    {
        var ok = TaskBoardStore.ParseEventJson("{\"__museTask\":true,\"type\":\"started\",\"url\":\"https://muse.ai/chat/1\",\"title\":\"hello\",\"summary\":\"run\"}");
        Assert.NotNull(ok);
        Assert.Equal("started", ok!.Type);
        Assert.Equal("https://muse.ai/chat/1", ok.Url);

        // 双重 JSON 字符串化（WebMessageAsJson 场景）也能解析
        var nested = TaskBoardStore.ParseEventJson("\"{\\\"__museTask\\\":true,\\\"type\\\":\\\"completed\\\",\\\"url\\\":\\\"https://muse.ai/chat/1\\\"}\"");
        Assert.NotNull(nested);
        Assert.Equal("completed", nested!.Type);

        // 非任务消息或非法 JSON 返回 null
        Assert.Null(TaskBoardStore.ParseEventJson("{\"hello\":\"world\"}"));
        Assert.Null(TaskBoardStore.ParseEventJson("{\"__museTask\":true,\"type\":\"unknown\"}"));
        Assert.Null(TaskBoardStore.ParseEventJson("not-json"));
    }

    [Fact]
    public void TaskProbeHelper_GeneratesSafeIdempotentScript()
    {
        var start = TaskProbeHelper.BuildSyncScript(true);
        var stop = TaskProbeHelper.BuildSyncScript(false);

        Assert.Contains("window.__museTaskProbe", start);
        Assert.Contains("window.__museTaskProbe.start();", start);
        Assert.Contains("getReader", start);
        Assert.Contains("STREAM_STALE_MS", start);
        Assert.Contains("更多允许选项", start);
        Assert.DoesNotContain("resp.clone", start);
        Assert.DoesNotContain("measureDomTextLen", start);
        Assert.DoesNotContain("new Worker", start);
        Assert.DoesNotContain("innerText", start);
        Assert.Contains("window.__museTaskProbe.stop()", stop);
        Assert.DoesNotContain("window.__museTaskProbe.start()", stop);
    }
}
