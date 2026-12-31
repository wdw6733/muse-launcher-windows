using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>窗口管理展示状态；协调器统一拥有创建中和常驻会话，实际释放淘汰资源。</summary>
public partial class MainWindow : Window
{
    private static readonly SolidColorBrush ReviewAmberBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush ReviewPillBrush = CreateFrozenBrush(0xD9, 0x77, 0x06);
    private static readonly SolidColorBrush RunningPillBrush = CreateFrozenBrush(0x2F, 0x7C, 0xF6);
    private static readonly SolidColorBrush EvictedPillBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush DonePillBrush = CreateFrozenBrush(0x22, 0xA8, 0x49);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private const int MaxAliveWebviews = 6;
    private const int MinSplashMs = 150;
    private const int SplashTimeoutMs = 8000;
    private readonly AccountsStore store;
    private readonly SessionCoordinator<AccountWebHost, BrowserSessionConfiguration> sessions;
    private readonly SyncCoordinator sync;
    private readonly BrowserViewState viewState = new();
    private readonly TaskBoardStore taskBoard = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<long> changingAccounts = new();
    private readonly Dictionary<long, int> recoveryAttempts = new();
    /// <summary>每账号最近一次双地址解析结果（生效地址 + 来源），供列表徽标与更新检查复用。</summary>
    private readonly Dictionary<long, ResolvedProxy> effectiveProxies = new();
    private CancellationTokenSource? networkDebounce;
    /// <summary>每账号当前检测到的待确认请求（侧边栏徽标与浮层的数据源）。</summary>
    private readonly Dictionary<long, IReadOnlyList<PendingRequest>> pendingRequests = new();
    /// <summary>窄条头像上的待确认角标（RenderAccounts 重建时同步重建登记）。</summary>
    private readonly Dictionary<long, (Border Badge, TextBlock Text)> railPendingBadges = new();
    /// <summary>展开行上的待确认药丸按钮（RenderAccounts 重建时同步重建登记）。</summary>
    private readonly Dictionary<long, Button> drawerPendingBadges = new();
    /// <summary>每账号额度快照缓存（成功 30 分钟、失败 3 分钟节流，失败保留旧值）。</summary>
    private readonly UsageQuotaCache usageCache = new();
    /// <summary>展开行上的双额度进度条控件（RenderAccounts 重建时同步重建登记）。</summary>
    private readonly Dictionary<long, UsageBarRefs> usageBars = new();
    /// <summary>正在读取额度的账号（防同一账号并发开两个隐藏读取页）。</summary>
    private readonly HashSet<long> usageRefreshing = new();
    private readonly DispatcherTimer usageTimer;
    private bool usageSweepRunning;
    private static readonly SolidColorBrush UsageDangerBrush = CreateFrozenBrush(0xFF, 0x4D, 0x4F);

    /// <summary>一行账号的双额度条控件组：两条轨道网格 + 填充 + 百分比文本。</summary>
    private sealed class UsageBarRefs
    {
        public required StackPanel Panel;
        public required Grid WeeklyTrack;
        public required Border WeeklyFill;
        public required TextBlock WeeklyPct;
        public required Grid TopupTrack;
        public required Border TopupFill;
        public required TextBlock TopupPct;
    }

    private readonly DispatcherTimer pendingPollTimer;
    private bool pendingPollRunning;
    private readonly HashSet<string> strongReminderNotified = new();
    private long pendingPopupAccountId = -1;
    private readonly string profilesRoot;
    private readonly string avatarDirectory;
    private readonly string startUrl;
    private readonly DispatcherTimer toastTimer;
    private readonly DispatcherTimer idleSuspendTimer;
    private CancellationTokenSource? transition;
    private AppUpdateHelper.ReleaseInfo? latestRelease;
    private bool checkingUpdate;
    private bool isDarkTheme = true;
    private int autoApproveLevel;
    private bool taskBoardEnabled;
    private bool completionSoundEnabled;
    /// <summary>完成铃声播放器（持有引用防被 GC 中断播放）与同对话去重记录</summary>
    private System.Media.SoundPlayer? chimePlayer;
    private readonly Dictionary<string, long> lastChimeAt = new();
    /// <summary>自定义背景层：WebContainer 最底层（背景图 + 主题色遮罩），在所有 WebView 之下</summary>
    private Image? backgroundImage;
    private Border? backgroundScrim;
    private bool showingTaskTab;
    private bool taskListDirty = true;
    private ThemePalette palette = ThemePalette.Dark;
    private long splashShownAt;
    private long editId = -1;
    private long confirmDelId = -1;
    private bool fullscreen;
    private WindowState preFullscreenState = WindowState.Normal;
    private bool probingDisk;
    private bool probeDiskDirty;
    private bool closing;
    private bool closed;
    private bool drawerManuallyExpanded;
    private bool sidebarHidden;
    private bool drawerAutoCollapsed;
    private TextBox? renameInput;

    public MainWindow() : this(null, null, AccountWebHost.StartUrl) { }

    internal MainWindow(string? dataDirectory, string? profilesDirectory, string initialUrl)
    {
        profilesRoot = Path.GetFullPath(profilesDirectory ?? AccountWebHost.ProfilesRoot);
        startUrl = initialUrl;
        InitializeComponent();
        var appDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher");
        avatarDirectory = Path.Combine(appDir, "Avatars");
        store = new AccountsStore(new FileKeyValueStore(Path.Combine(appDir, "accounts.json")),
            id => Directory.Exists(ProfilePath(id)));
        Strings.SetLanguage(store.GetLanguage());
        isDarkTheme = store.IsDarkTheme();
        autoApproveLevel = store.GetAutoApproveLevel();
        taskBoardEnabled = store.IsTaskBoardEnabled();
        completionSoundEnabled = store.IsCompletionSoundEnabled();
        SetupBackgroundLayer();
        palette = ThemePalette.For(isDarkTheme);
        ApplyLanguage();
        ApplyThemeVisuals();
        UpdateGlobalSettingsBadge();
        RenderTaskBoard();
        VersionBadgeText.Text = "v" + UpdateService.CurrentVersion;

        sessions = new SessionCoordinator<AccountWebHost, BrowserSessionConfiguration>(MaxAliveWebviews,
            CreateWebViewAsync, host =>
            {
                if (!closing && !changingAccounts.Contains(host.AccountId) && taskBoardEnabled)
                {
                    taskBoard.MarkEvicted(host.AccountId);
                    RenderTaskBoard();
                }
                return host.DisposeAsync().AsTask();
            });
        sync = new SyncCoordinator(store,
            () => sessions.Snapshot(),
            id => ProfilePath(id),
            id => sessions.InvalidateAsync(id),
            () => { RenderAccounts(); RefreshBackgroundLayer(); });
        toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ToastPopup.IsOpen = false; };
        idleSuspendTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        idleSuspendTimer.Tick += async (_, _) => await SuspendIdleBackgroundSessionsAsync();
        idleSuspendTimer.Start();
        pendingPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(PendingRequestDetector.PollIntervalSeconds) };
        pendingPollTimer.Tick += async (_, _) => await PollPendingRequestsAsync();
        pendingPollTimer.Start();
        usageTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        usageTimer.Tick += async (_, _) => await RefreshStaleUsageAsync();
        usageTimer.Start();

        Closing += OnClosing;
        // 网络变化（换 WiFi、插拔网线、VPN 开关）时重新解析当前账号的双地址代理。
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        Activated += (_, _) => ProbeNonAliveSoon();
        Deactivated += (_, _) => { toastTimer.Stop(); ToastPopup.IsOpen = false; };
        Loaded += async (_, _) =>
        {
            if (store.IsLoginEnabled() && !store.IsLoginRemembered(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                var login = new LoginWindow(store, palette) { Owner = this };
                if (login.ShowDialog() != true) { Close(); return; }
                store.MarkLoginPassed(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            CheckStoreNotice();
            RenderAccounts();
            if (store.IsFullscreen()) ApplyFullscreen(true);
            var current = store.GetCurrentId();
            if (current > 0 && viewState.AccountId == null) await SwitchTo(current, animate: true);
            ProbeNonAliveSoon();
            _ = RefreshStaleUsageAsync();
            if (store.IsSyncEnabled()) _ = sync.RunAsync();
            StartOrchestrationIfEnabled();
            _ = AutoCheckUpdateSoonAsync();
        };
    }

    internal AccountsStore Accounts => store;
    internal IReadOnlyDictionary<long, AccountWebHost> HostedSessions => sessions.Snapshot();
    // 背景层（图片 + 遮罩）也挂在 WebContainer 里，计数只算 WebView2 控件本身
    internal int HostedControlCount => WebContainer.Children.OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Count();
    internal BrowserViewState DisplayState => viewState;
    internal Task ActivateAccountAsync(long id) => SwitchTo(id, animate: true);

    private string ProfilePath(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        return Path.Combine(profilesRoot, "acct_" + id);
    }

    private void CheckStoreNotice()
    {
        var notice = store.TakeLoadNotice();
        if (notice == "recovered") Toast(Strings.ToastStoreRecoveredFull);
        else if (notice == "corrupt") Toast(Strings.ToastStoreCorruptFull);
    }

    public async void HandleLaunchCommands(string[] args)
    {
        if (closing || credentialTransferBusy || args == null || args.Length == 0) return;
        try
        {
#if DEBUG
            var command = LaunchCommands.Parse(args);
            if (command.StartAccount > 0) await SwitchTo(command.StartAccount, animate: true);
            if (command.HasFullscreen) SetFullscreen(command.Fullscreen);
            if (command.ShowDrawer) OpenDrawer();
            if (command.SearchQuery != null) { OpenDrawer(); SearchInput.Text = command.SearchQuery; }
            if (command.HasOpenConfig)
            {
                var id = command.OpenConfigId > 0 ? command.OpenConfigId : store.GetCurrentId();
                await OpenConfigAsync(id);
            }
            if (command.AddAccount) await AddAccountAsync();
            if (command.HasDelAccount && command.DelAccountId > 0) await DeleteAccountAsync(command.DelAccountId);
            if (command.DumpAuth) await DumpAuthStateAsync();
#else
            var command = LaunchCommands.ParseSafeNavigation(args);
            if (command.StartAccount > 0) await SwitchTo(command.StartAccount, animate: true);
            if (command.HasFullscreen) SetFullscreen(command.Fullscreen);
#endif
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastLaunchArgFailed, ex); }
    }

#if DEBUG
    private async Task DumpAuthStateAsync()
    {
        foreach (var account in store.All())
        {
            if (!sessions.Snapshot().TryGetValue(account.Id, out var host)) continue;
            try
            {
                var names = await host.GetMuseCookieNamesAsync();
                var keys = await host.EvalAuthStateAsync();
                Log.I("MuseAuth", $"acct={account.Id} cookieNames=[{string.Join(' ', names)}] keys={keys}");
            }
            catch (Exception ex) { Log.I("MuseAuth", $"acct={account.Id} unavailable={ex.GetType().Name}"); }
        }
        Toast(Strings.F(nameof(Strings.ToastCookieDumpFmt), Log.FilePath));
    }
#endif

    // ---------- 语言切换 ----------

    private string SetLanguage(string languagePref)
    {
        var normalized = LanguageHelper.Normalize(languagePref);
        if (closing) return store.GetLanguage();
        try { store.SetLanguage(normalized); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastLanguageSaveFailed, ex); return store.GetLanguage(); }

        Strings.SetLanguage(normalized);
        ApplyLanguage();
        UpdateGlobalSettingsBadge();
        RenderAccounts();
        RenderTaskBoard();
        Toast(Strings.ToastLanguageChanged);
        return normalized;
    }

    private void ApplyLanguage()
    {
        Title = Strings.AppName;
        SidebarEdgeTrigger.ToolTip = Strings.CdShowSidebar;
        BtnRailExpand.ToolTip = Strings.CdExpand;
        BtnRailTasks.ToolTip = Strings.CdOpenTaskBoard;
        BtnRailTheme.ToolTip = Strings.CdToggleTheme;
        BtnFullscreen.ToolTip = Strings.CdFullscreen;
        BtnRailAdd.ToolTip = Strings.CdAdd;

        DrawerTitleText.Text = Strings.DrawerTitle;
        BtnHideSidebar.ToolTip = Strings.CdHideSidebar;
        BtnCollapse.ToolTip = Strings.CdCollapse;
        BtnDrawerTheme.ToolTip = Strings.CdToggleTheme;
        BtnTabAccounts.Content = Strings.TabAccounts;

        BtnAddAccount.ToolTip = Strings.AddAccountSub;
        AddCardTitle.Text = Strings.AddAccount;
        BtnGlobalSettings.ToolTip = Strings.CdGlobalSettingsTooltip;
        GlobalSettingsLabel.Text = Strings.GsTitle;
        DrawerFootnoteText.Text = Strings.DrawerFootnoteShort;
        DrawerEmpty.Text = Strings.SearchEmpty;

        BtnClearAllTasks.Content = Strings.TaskBoardClearAll;
        TaskBoardEmpty.Text = Strings.TaskBoardEmpty;

        BtnReturnMuse.Content = Strings.NavReturnMuse;
        BtnNavBack.Content = Strings.NavBack;
        BtnOpenExternal.Content = Strings.NavOpenExternal;

        EmptyTitleText.Text = Strings.EmptyTitle;
        EmptySubText.Text = Strings.EmptySub;
        BtnEmptyAdd.Content = Strings.EmptyAdd;
        BtnEmptyImport.Content = Strings.EmptyImport;
        SplashSubText.Text = Strings.SplashSub;
        ErrorTitleText.Text = Strings.ErrorTitle;
        ErrorHintText.Text = Strings.ErrorHint;
        BtnRetry.Content = Strings.ErrorRetry;
    }

    // ---------- 主题切换 ----------

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        var next = !isDarkTheme;
        try { store.SetDarkTheme(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastThemeSaveFailed, ex); return; }

        isDarkTheme = next;
        palette = ThemePalette.For(isDarkTheme);
        ApplyThemeVisuals();
        RefreshBackgroundLayer();
        RenderAccounts();
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyThemeAsync(isDarkTheme, syncDom: true);
        Toast(isDarkTheme ? Strings.ToastThemeDark : Strings.ToastThemeLight);
    }

    private void ApplyThemeVisuals()
    {
        WindowChromeHelper.Apply(this, palette);
        Background = palette.WindowBg;
        SidebarBorder.Background = palette.RailBg;
        SidebarBorder.BorderBrush = palette.BorderBrush;
        DrawerContent.Background = palette.DrawerBg;
        MainAreaGrid.Background = palette.SurfaceBg;
        WebContainer.Background = palette.SurfaceBg;
        EmptyState.Background = palette.SurfaceBg;
        Splash.Background = palette.SplashOverlayBg;
        ErrorOverlay.Background = palette.SurfaceBg;

        // 夜间显示太阳(切日间)，日间显示月亮(切夜间)
        IconRailTheme.Text = isDarkTheme ? "\uE706" : "\uE708";
        IconDrawerTheme.Text = isDarkTheme ? "\uE706" : "\uE708";
        IconRailExpand.Foreground = palette.SecondaryText;
        IconRailTasks.Foreground = palette.SecondaryText;
        IconRailTheme.Foreground = palette.SecondaryText;
        IconFullscreen.Foreground = palette.SecondaryText;
        IconRailAdd.Foreground = palette.Accent;

        DrawerTitleText.Foreground = palette.Foreground;
        AccCount.Foreground = palette.MutedText;
        BtnHideSidebar.Background = palette.ButtonBg;
        IconHideSidebar.Foreground = palette.SecondaryText;
        BtnCollapse.Background = palette.ButtonBg;
        IconCollapse.Foreground = palette.SecondaryText;
        BtnDrawerTheme.Background = palette.ButtonBg;
        IconDrawerTheme.Foreground = palette.SecondaryText;

        SearchBorder.Background = palette.InputBg;
        SearchBorder.BorderBrush = palette.BorderBrush;
        IconSearch.Foreground = palette.MutedText;
        SearchInput.Foreground = palette.Foreground;
        SearchInput.CaretBrush = palette.Foreground;

        DrawerBottomDock.BorderBrush = palette.BorderBrush;
        BtnAddAccount.Background = palette.CardBg;
        AddCardIconBg.Background = palette.InputBg;
        AddCardPlus.Foreground = palette.Accent;
        AddCardTitle.Foreground = palette.Foreground;
        AddCardSub.Foreground = palette.MutedText;

        BtnEmptyImport.Background = palette.ButtonBg;
        BtnEmptyImport.Foreground = palette.Foreground;
        BtnGlobalSettings.Background = palette.CardBg;
        BtnGlobalSettings.Foreground = palette.Foreground;
        GlobalSettingsBadge.Foreground = palette.Accent;
        UpdateGlobalSettingsBadge();
        TaskBoardSummary.Foreground = palette.MutedText;
        TaskBoardEmpty.Foreground = palette.MutedText;
        BtnClearAllTasks.Background = palette.ButtonBg;
        BtnClearAllTasks.Foreground = palette.SecondaryText;
        RenderTaskBoard();

        IconLock.Foreground = palette.MutedText;
        DrawerFootnoteText.Foreground = palette.MutedText;
        VersionBadgeText.Foreground = palette.MutedText;
        DrawerEmpty.Foreground = palette.MutedText;

        ExternalNavBar.Background = palette.ExternalBarBg;
        ExternalNavBar.BorderBrush = palette.BorderBrush;
        BtnReturnMuse.Background = palette.Accent;
        BtnNavBack.Background = palette.ButtonBg;
        BtnNavBack.Foreground = palette.Foreground;
        BtnOpenExternal.Background = palette.ButtonBg;
        BtnOpenExternal.Foreground = palette.Foreground;
        ExternalHostText.Foreground = palette.MutedText;
        PageProgressBar.Foreground = palette.Accent;

        EmptyLogoBorder.Background = palette.TileBg;
        EmptyLogoText.Foreground = palette.Accent;
        EmptyTitleText.Foreground = palette.Foreground;
        EmptySubText.Foreground = palette.MutedText;

        SplashName.Foreground = palette.Foreground;
        SplashSubText.Foreground = palette.MutedText;
        SplashProgress.Foreground = palette.Accent;
        SplashProgress.Background = palette.BorderBrush;

        ErrorBadge.Background = palette.ErrorBadgeBg;
        ErrorBadgeText.Foreground = palette.ErrorBadgeFg;
        ErrorTitleText.Foreground = palette.Foreground;
        ErrorMsg.Foreground = palette.MutedText;
        ErrorHintText.Foreground = palette.MutedText;

        ToastBorder.Background = palette.ToastBg;
        ToastBorder.BorderBrush = palette.ToastBorder;
        PendingPopupBorder.Background = palette.ToastBg;
        PendingPopupBorder.BorderBrush = palette.ToastBorder;
        PendingPopupTitle.Foreground = palette.Foreground;
    }

    private void UpdateGlobalSettingsBadge()
    {
        if (GlobalSettingsBadge == null) return;
        var parts = new List<string>();
        if (autoApproveLevel > AutoApproveHelper.LevelOff) parts.Add(Strings.F(nameof(Strings.GsBadgeApproveFmt), autoApproveLevel));
        if (taskBoardEnabled) parts.Add(Strings.GsBadgeTask);
        if (orchestrator?.IsRunning == true)
            parts.Add(Strings.F(nameof(Strings.GsBadgeOrchestrationFmt), orchestrator.Port));
        if (parts.Count > 0)
        {
            GlobalSettingsBadge.Text = string.Join(" · ", parts);
            GlobalSettingsBadge.Visibility = Visibility.Visible;
        }
        else
        {
            GlobalSettingsBadge.Visibility = Visibility.Collapsed;
        }
    }

    private bool ToggleTaskBoard()
    {
        if (closing) return taskBoardEnabled;
        var next = !taskBoardEnabled;
        try { store.SetTaskBoardEnabled(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastTaskBoardSaveFailed, ex); return taskBoardEnabled; }

        taskBoardEnabled = next;
        if (!next)
        {
            showingTaskTab = false;
            taskBoard.ClearAll();
        }
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyTaskBoardAsync(taskBoardEnabled);

        UpdateGlobalSettingsBadge();
        RenderTaskBoard();
        Toast(taskBoardEnabled ? Strings.ToastTaskBoardOn : Strings.ToastTaskBoardOff);
        return taskBoardEnabled;
    }

    private bool ToggleSyncEnabled()
    {
        if (closing) return store.IsSyncEnabled();
        var next = !store.IsSyncEnabled();
        try
        {
            store.SetSyncEnabled(next);
            if (next)
            {
                // 首次启用：存量账号盖时间戳并分配同步身份，随后立即同步一轮。
                sync.EnsureInitialized();
                sync.TriggerBackground();
            }
        }
        catch (Exception ex)
        {
            Toast(Strings.F(nameof(Strings.ToastSyncFailedFmt), ex.Message));
            return store.IsSyncEnabled();
        }
        return next;
    }

    private string SyncStatusText()
    {
        var error = store.GetSyncLastError();
        if (error.Length > 0) return Strings.F(nameof(Strings.GsSyncStatusFailFmt), error);
        var last = store.GetSyncLastAt();
        if (last <= 0) return Strings.GsSyncStatusNever;
        return Strings.F(nameof(Strings.GsSyncStatusOkFmt),
            DateTimeOffset.FromUnixTimeMilliseconds(last).LocalDateTime.ToString("MM-dd HH:mm"));
    }

    private async Task<string> SyncNowAsync()
    {
        sync.EnsureInitialized();
        var result = await sync.RunAsync();
        Toast(result.Success ? Strings.ToastSyncDone : Strings.F(nameof(Strings.ToastSyncFailedFmt), result.Message));
        return SyncStatusText();
    }

    private bool ToggleCompletionSound()
    {
        if (closing) return completionSoundEnabled;
        var next = !completionSoundEnabled;
        try { store.SetCompletionSoundEnabled(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastSoundSaveFailed, ex); return completionSoundEnabled; }

        completionSoundEnabled = next;
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyCompletionSoundAsync(completionSoundEnabled);

        Toast(completionSoundEnabled ? Strings.ToastSoundOn : Strings.ToastSoundOff);
        return completionSoundEnabled;
    }

    /// <summary>
    /// 任务完成铃声：与任务面板是否开启无关，后台账号完成同样响（事件来自该账号自己的 host）；
    /// 同一账号同一对话 15 秒内只响一次；音高按账号派生，多号并行时可分辨是哪个账号完成。
    /// </summary>
    private void PlayCompletionChime(long accountId, string chatUrl)
    {
        if (!completionSoundEnabled || closing) return;
        var key = accountId + "|" + (chatUrl ?? "");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (lastChimeAt.TryGetValue(key, out var last) && now - last < 15_000) return;
        lastChimeAt[key] = now;
        try
        {
            var wav = CompletionChime.BuildWav(CompletionChime.SemitoneOffsetForAccount(accountId));
            chimePlayer?.Stop();
            chimePlayer?.Dispose();
            chimePlayer = new System.Media.SoundPlayer(new MemoryStream(wav));
            chimePlayer.Play();
        }
        catch (Exception ex)
        {
            Log.I("MuseSound", "chime failed: " + ex.GetType().Name);
        }
    }

    /// <summary>在 WebContainer 最底层铺背景图层（图 + 主题色遮罩），WebView 后续添加都在其上。</summary>
    private void SetupBackgroundLayer()
    {
        backgroundImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed,
        };
        RenderOptions.SetBitmapScalingMode(backgroundImage, BitmapScalingMode.HighQuality);
        backgroundScrim = new Border
        {
            Visibility = Visibility.Collapsed,
            Opacity = BackgroundHelper.ScrimOpacity,
        };
        WebContainer.Children.Insert(0, backgroundImage);
        WebContainer.Children.Insert(1, backgroundScrim);
    }

    /// <summary>
    /// 按当前账号刷新背景层：有自定义背景时显示图片 + 主题色遮罩，
    /// 并把当前 host 的控件底色设透明（页面侧透明样式由 host 在导航完成时注入）；
    /// 无背景时隐藏图层并恢复控件底色。切换账号 / 主题 / 配置保存后调用。
    /// </summary>
    private void RefreshBackgroundLayer()
    {
        if (backgroundImage == null || backgroundScrim == null || sessions == null) return;
        var current = sessions.Current;
        Account? account = null;
        if (current != null && viewState.AccountId == current.AccountId)
            account = store.FindById(current.AccountId);
        var bitmap = account != null ? BackgroundStore.LoadImage(account.BackgroundImage) : null;
        if (bitmap != null && current != null && account != null)
        {
            backgroundImage.Source = bitmap;
            backgroundImage.Visibility = Visibility.Visible;
            backgroundScrim.Background = palette.SurfaceBg;
            backgroundScrim.Visibility = Visibility.Visible;
            current.SetBackgroundVisual(true);
        }
        else
        {
            backgroundImage.Visibility = Visibility.Collapsed;
            backgroundImage.Source = null;
            backgroundScrim.Visibility = Visibility.Collapsed;
            if (current != null) current.SetBackgroundVisual(false);
        }
    }

    private void OnRailTasksClick(object sender, RoutedEventArgs e)
    {
        if (!taskBoardEnabled) return;
        showingTaskTab = true;
        OpenDrawer();
        RenderTaskBoard();
    }

    private void OnTabAccountsClick(object sender, RoutedEventArgs e)
    {
        showingTaskTab = false;
        RenderTaskBoard();
    }

    private void OnTabTasksClick(object sender, RoutedEventArgs e)
    {
        if (!taskBoardEnabled) return;
        showingTaskTab = true;
        RenderTaskBoard();
    }

    private void OnClearAllTasksClick(object sender, RoutedEventArgs e)
    {
        taskBoard.ClearAll();
        RenderTaskBoard();
    }

    private void OnTaskEventReceived(AccountWebHost host, string rawJson)
    {
        if (closing) return;
        if (!taskBoardEnabled && !completionSoundEnabled) return;
        var parsed = TaskBoardStore.ParseEventJson(rawJson);
        if (parsed == null) return;
        // 完成铃声独立于任务面板：后台账号完成同样响
        if (completionSoundEnabled && parsed.Type == "completed")
            PlayCompletionChime(host.AccountId, parsed.Url);
        if (!taskBoardEnabled) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (taskBoard.ReportEvent(host.AccountId, parsed.Type, parsed.Url, parsed.Title, parsed.Summary, nowMs))
            RenderTaskBoard();
    }

    private void RenderTaskBoard()
    {
        if (RailTaskGrid == null || DrawerTabBar == null) return;
        if (!taskBoardEnabled)
        {
            RailTaskGrid.Visibility = Visibility.Collapsed;
            DrawerTabBar.Visibility = Visibility.Collapsed;
            AccountListArea.Visibility = Visibility.Visible;
            TaskBoardPanel.Visibility = Visibility.Collapsed;
            if (TaskList.Children.Count > 0) TaskList.Children.Clear();
            taskListDirty = false;
            return;
        }

        var snap = taskBoard.Snapshot();
        RailTaskGrid.Visibility = Visibility.Visible;
        DrawerTabBar.Visibility = Visibility.Visible;

        if (snap.TotalCount > 0)
        {
            RailTaskCount.Text = snap.TotalCount > 99 ? "99+" : snap.TotalCount.ToString(CultureInfo.InvariantCulture);
            RailTaskBadge.Background = snap.NeedsReviewCount > 0
                ? ReviewAmberBrush
                : snap.ActiveCount > 0
                    ? palette.Accent
                    : palette.StatusLogged;
            RailTaskBadge.Visibility = Visibility.Visible;
        }
        else
        {
            RailTaskBadge.Visibility = Visibility.Collapsed;
        }

        BtnTabTasks.Content = snap.TotalCount > 0 ? Strings.F(nameof(Strings.TabTasksCountFmt), snap.TotalCount) : Strings.TabTasks;
        BtnTabAccounts.Background = !showingTaskTab ? palette.Accent : palette.ButtonBg;
        BtnTabAccounts.Foreground = !showingTaskTab ? Brushes.White : palette.SecondaryText;
        BtnTabTasks.Background = showingTaskTab ? palette.Accent : palette.ButtonBg;
        BtnTabTasks.Foreground = showingTaskTab ? Brushes.White : palette.SecondaryText;

        AccountListArea.Visibility = showingTaskTab ? Visibility.Collapsed : Visibility.Visible;
        TaskBoardPanel.Visibility = showingTaskTab ? Visibility.Visible : Visibility.Collapsed;

        TaskBoardSummary.Text = Strings.F(nameof(Strings.TaskBoardSummaryFmt), snap.ActiveCount, snap.CompletedCount);
        BtnClearAllTasks.IsEnabled = snap.TotalCount > 0;
        TaskBoardEmpty.Visibility = snap.TotalCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        var listVisible = DrawerContent.Visibility == Visibility.Visible && showingTaskTab;
        if (!listVisible)
        {
            taskListDirty = true;
            return;
        }
        taskListDirty = false;

        TaskList.Children.Clear();
        if (snap.TotalCount == 0) return;

        var activeGroup = snap.Tasks.Where(t => t.State != TaskBriefState.Completed).ToList();
        var doneGroup = snap.Tasks.Where(t => t.State == TaskBriefState.Completed).ToList();

        if (activeGroup.Count > 0)
        {
            TaskList.Children.Add(MakeTaskSectionHeader(Strings.F(nameof(Strings.TaskSectionInProgressFmt), activeGroup.Count)));
            foreach (var item in activeGroup) TaskList.Children.Add(MakeTaskCard(item));
        }
        if (doneGroup.Count > 0)
        {
            TaskList.Children.Add(MakeTaskSectionHeader(Strings.F(nameof(Strings.TaskSectionCompletedFmt), doneGroup.Count)));
            foreach (var item in doneGroup) TaskList.Children.Add(MakeTaskCard(item));
        }
    }

    private TextBlock MakeTaskSectionHeader(string title) => new()
    {
        Text = title,
        Foreground = palette.MutedText,
        FontSize = 11,
        FontWeight = FontWeights.Bold,
        Margin = new Thickness(4, 6, 4, 4),
    };

    private FrameworkElement MakeTaskCard(TaskBrief brief)
    {
        var account = store.FindById(brief.AccountId);
        var accountName = account?.Name ?? Strings.F(nameof(Strings.TaskAccountFallbackFmt), brief.AccountId);

        var card = new Border
        {
            Background = palette.RowBg,
            BorderBrush = brief.State == TaskBriefState.NeedsReview
                ? ReviewAmberBrush
                : brief.State == TaskBriefState.Running ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 8, 9, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
            ToolTip = Strings.TaskCardTooltip,
        };

        var root = new StackPanel();
        var header = new DockPanel { LastChildFill = true };

        var removeBtn = new Button
        {
            Content = "×",
            Width = 22,
            Height = 22,
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = palette.MutedText,
            Background = palette.ButtonBg,
            Template = (ControlTemplate)Resources["PillTemplate"],
            ToolTip = Strings.TaskRemoveTooltip,
            Margin = new Thickness(4, 0, 0, 0),
        };
        DockPanel.SetDock(removeBtn, Dock.Right);
        removeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            taskBoard.Remove(brief.Key);
            RenderTaskBoard();
        };
        header.Children.Add(removeBtn);

        var (pillText, pillBrush) = brief.State switch
        {
            TaskBriefState.NeedsReview => (Strings.TaskStatusReview, ReviewPillBrush),
            TaskBriefState.Running => (brief.Evicted ? Strings.TaskStatusEvicted : Strings.TaskStatusRunning, brief.Evicted ? EvictedPillBrush : RunningPillBrush),
            _ => (Strings.TaskStatusCompleted, DonePillBrush),
        };
        var pill = new Border
        {
            Background = pillBrush,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Child = new TextBlock { Text = pillText, Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.Bold },
        };
        DockPanel.SetDock(pill, Dock.Right);
        header.Children.Add(pill);

        var tile = AvatarStore.MakeAvatarTile(22, account?.Avatar, account?.AvatarImage, palette);
        DockPanel.SetDock(tile, Dock.Left);
        header.Children.Add(tile);

        header.Children.Add(new TextBlock
        {
            Text = accountName,
            Foreground = palette.SecondaryText,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        root.Children.Add(header);
        root.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(brief.Title) ? Strings.TaskDefaultTitleNew : Strings.LocalizeTaskText(brief.Title),
            Foreground = palette.Foreground,
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrEmpty(brief.Summary))
        {
            root.Children.Add(new TextBlock
            {
                Text = Strings.LocalizeTaskText(brief.Summary),
                Foreground = palette.MutedText,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        card.Child = root;
        card.MouseLeftButtonUp += async (_, e) =>
        {
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            await OpenTaskBriefAsync(brief);
        };
        return card;
    }

    private async Task OpenTaskBriefAsync(TaskBrief brief)
    {
        taskBoard.Remove(brief.Key);
        RenderTaskBoard();
        if (store.FindById(brief.AccountId) == null) return;

        await SwitchTo(brief.AccountId, animate: true);
        if (closing || string.IsNullOrEmpty(brief.ChatUrl) || !MuseUrlHelper.IsMusePage(brief.ChatUrl)) return;
        if (sessions.Current is { IsDisposed: false } host && host.AccountId == brief.AccountId)
        {
            var currentNorm = TaskBoardStore.NormalizeChatUrl(host.CurrentUrl);
            var targetNorm = TaskBoardStore.NormalizeChatUrl(brief.ChatUrl);
            if (!string.IsNullOrEmpty(targetNorm) && !string.Equals(currentNorm, targetNorm, StringComparison.Ordinal))
                host.Navigate(brief.ChatUrl);
        }
    }

    private int SetAutoApproveLevel(int nextLevel)
    {
        nextLevel = AutoApproveHelper.ClampLevel(nextLevel);
        if (nextLevel == autoApproveLevel || closing) return autoApproveLevel;
        if (autoApproveLevel == AutoApproveHelper.LevelOff && nextLevel > AutoApproveHelper.LevelOff)
        {
            var confirm = MessageBox.Show(
                Strings.F(nameof(Strings.GsAutoApproveConfirmMsgFmt), nextLevel, Strings.AutoApproveLevelShortName(nextLevel)),
                Strings.GsAutoApproveConfirmTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return autoApproveLevel;
        }
        try { store.SetAutoApproveLevel(nextLevel); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastAutoApproveSaveFailed, ex); return autoApproveLevel; }

        autoApproveLevel = nextLevel;
        UpdateGlobalSettingsBadge();
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyAutoApproveLevelAsync(autoApproveLevel);
        Toast(autoApproveLevel == AutoApproveHelper.LevelOff
            ? Strings.ToastAutoApproveOff
            : Strings.F(nameof(Strings.ToastAutoApproveSetFmt), autoApproveLevel, Strings.AutoApproveLevelShortName(autoApproveLevel)));
        return autoApproveLevel;
    }

    private void OnOpenGlobalSettingsClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        var hasUpdate = latestRelease != null
            && AppUpdateHelper.IsNewerVersion(latestRelease.VersionName, UpdateService.CurrentVersion);
        var dialog = new GlobalSettingsWindow(
            isDarkTheme,
            store.GetLanguage(),
            autoApproveLevel,
            taskBoardEnabled,
            completionSoundEnabled,
            store.GetDownloadDirectory(),
            UpdateService.CurrentVersion,
            hasUpdate,
            toggleTheme: () => { OnToggleThemeClick(this, new RoutedEventArgs()); return isDarkTheme; },
            setLanguage: SetLanguage,
            setAutoApproveLevel: SetAutoApproveLevel,
            toggleTaskBoard: ToggleTaskBoard,
            toggleCompletionSound: ToggleCompletionSound,
            orchestrationEnabled: store.IsOrchestrationEnabled(),
            orchestrationPort: store.GetOrchestrationPort(),
            orchestrationStatus: OrchestrationStatusSummary(),
            toggleOrchestration: ToggleOrchestration,
            setOrchestrationPort: SetOrchestrationPort,
            copyOrchestrationToken: CopyOrchestrationToken,
            pickDownloadDir: PickDownloadDirectory,
            resetDownloadDir: ResetDownloadDirectory,
            openCredentials: () => OnCredentialsClick(this, new RoutedEventArgs()),
            checkUpdate: () => OnCheckUpdateClick(this, new RoutedEventArgs()),
            installLocalUpdate: InstallLocalUpdate,
            syncEnabled: store.IsSyncEnabled(),
            syncKey: store.GetSyncKey(),
            syncUsername: store.GetSyncUsername(),
            syncAddresses: store.GetSyncAddresses(),
            syncStatus: SyncStatusText(),
            toggleSync: ToggleSyncEnabled,
            setSyncKey: key => store.SetSyncKey(key),
            setSyncUsername: username => store.SetSyncUsername(username),
            setSyncAddresses: addresses => store.SetSyncAddresses(addresses),
            syncNow: SyncNowAsync,
            getAccounts: () => store.All(),
            loginEnabled: store.IsLoginEnabled(),
            loginUsername: store.GetLoginUsername(),
            toggleLogin: () => { var next = !store.IsLoginEnabled(); store.SetLoginEnabled(next); return next; },
            saveLoginCredentials: (user, pass) => store.SetLoginCredentials(user, pass),
            ceoPlatformUrl: store.GetCeoPlatformUrl(),
            setCeoPlatformUrl: url => store.SetCeoPlatformUrl(url))
        { Owner = this };
        dialog.ShowDialog();
    }

    // ---------- 下载目录 & 在线更新 ----------

    private string PickDownloadDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Strings.DialogPickDownloadTitle,
        };
        var current = store.GetDownloadDirectory();
        if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return current;
        try
        {
            store.SetDownloadDirectory(dialog.FolderName);
            foreach (var host in sessions.Snapshot().Values)
                host.ApplyDownloadDirectory(dialog.FolderName);
            Toast(Strings.F(nameof(Strings.ToastDownloadDirSetFmt), dialog.FolderName));
            return dialog.FolderName;
        }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.ToastDownloadDirSaveFailed, ex);
            return current;
        }
    }

    private string ResetDownloadDirectory()
    {
        if (string.IsNullOrEmpty(store.GetDownloadDirectory())) return "";
        try
        {
            store.SetDownloadDirectory("");
            Toast(Strings.ToastDownloadDirReset);
            return "";
        }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.ToastDownloadDirResetFailed, ex);
            return store.GetDownloadDirectory();
        }
    }

    private string? GetActiveAccountProxy()
    {
        var current = store.FindById(store.GetCurrentId());
        if (current != null)
        {
            // 优先用最近一次真实解析结果；尚无解析记录时用静态选择（Auto 按家里优先猜测）。
            if (effectiveProxies.TryGetValue(current.Id, out var resolved) && resolved.Address.Length > 0)
                return resolved.Address;
            var picked = ProxyResolver.ResolveStatic(current);
            if (picked.Address.Length > 0) return picked.Address;
        }
        foreach (var account in store.All())
        {
            var picked = ProxyResolver.ResolveStatic(account);
            if (picked.Address.Length > 0) return picked.Address;
        }
        return null;
    }

    // ---------- 网络变化时重新解析双地址代理 ----------

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (closing) return;
        // 该事件会连发多次，防抖 1 秒后只重新解析一次。
        networkDebounce?.Cancel();
        networkDebounce?.Dispose();
        var debounce = networkDebounce = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _ = ReResolveAfterNetworkChangeAsync(debounce.Token);
    }

    private async Task ReResolveAfterNetworkChangeAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            await Dispatcher.InvokeAsync(async () =>
            {
                if (closing || credentialTransferBusy) return;
                var id = store.GetCurrentId();
                if (id <= 0) return;
                var account = store.FindById(id);
                if (account == null) return;
                if (!effectiveProxies.TryGetValue(id, out var previous)) return;
                var resolved = await ProxyResolver.ResolveAsync(account, token);
                if (closing) return;
                effectiveProxies[id] = resolved;
                RenderAccounts();
                // 生效地址变了才重建会话，避免网络抖动时无谓重启浏览器。
                if (resolved.Address != previous.Address)
                    await ApplySavedConfigurationAsync(id);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.I("MuseProxy", "network re-resolve failed: " + ex.GetType().Name); }
    }

    private async Task AutoCheckUpdateSoonAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), lifetime.Token);
            if (closing) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!AppUpdateHelper.ShouldAutoCheck(store.GetLastUpdateCheckAt(), nowMs)) return;

            var release = await UpdateService.FetchLatestReleaseAsync(GetActiveAccountProxy(), lifetime.Token);
            if (closing) return;
            try { store.SetLastUpdateCheckAt(nowMs); } catch { }
            if (release != null && AppUpdateHelper.IsNewerVersion(release.VersionName, UpdateService.CurrentVersion))
            {
                latestRelease = release;
                RailUpdateDot.Visibility = Visibility.Visible;
                DrawerUpdateDot.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.I("Update", "auto check skipped: " + ex.GetType().Name); }
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (closing || checkingUpdate) return;
        if (latestRelease != null && AppUpdateHelper.IsNewerVersion(latestRelease.VersionName, UpdateService.CurrentVersion))
        {
            ShowUpdateDialog(latestRelease);
            return;
        }
        checkingUpdate = true;
        Toast(Strings.ToastUpdateChecking);
        try
        {
            var release = await UpdateService.FetchLatestReleaseAsync(GetActiveAccountProxy(), lifetime.Token);
            if (closing) return;
            try { store.SetLastUpdateCheckAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); } catch { }
            if (release == null)
            {
                Toast(Strings.ToastUpdateFetchFailed);
                return;
            }
            if (AppUpdateHelper.IsNewerVersion(release.VersionName, UpdateService.CurrentVersion))
            {
                latestRelease = release;
                RailUpdateDot.Visibility = Visibility.Visible;
                DrawerUpdateDot.Visibility = Visibility.Visible;
                ShowUpdateDialog(release);
            }
            else
            {
                RailUpdateDot.Visibility = Visibility.Collapsed;
                DrawerUpdateDot.Visibility = Visibility.Collapsed;
                Toast(Strings.F(nameof(Strings.ToastUpdateLatestFmt), UpdateService.CurrentVersion));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.I("Update", "manual check failed: " + ex.GetType().Name);
            Toast(Strings.ToastUpdateCheckFailed);
        }
        finally { checkingUpdate = false; }
    }

    private void ShowUpdateDialog(AppUpdateHelper.ReleaseInfo release)
    {
        // 更新包下载到暂存目录（%TEMP%），一键更新流程在那里解压部署，不占用用户的下载目录。
        Directory.CreateDirectory(UpdateApplier.StagingDirectory);
        var dialog = new UpdateDialogWindow(
            release, UpdateService.CurrentVersion, GetActiveAccountProxy(), UpdateApplier.StagingDirectory, palette)
        { Owner = this };
        dialog.ShowDialog();
    }

    // ---------- 后台闲置挂起省内存 ----------

    private async Task SuspendIdleBackgroundSessionsAsync()
    {
        if (closing) return;
        // L3 全后台保活永不挂起；L2 在窗口非最小化时不挂起其他已加载账号
        if (autoApproveLevel >= AutoApproveHelper.LevelFullBackground) return;
        if (autoApproveLevel >= AutoApproveHelper.LevelMultiAccount && WindowState != WindowState.Minimized) return;
        var current = sessions.Current;
        var snapshot = sessions.Snapshot();
        var now = Environment.TickCount64;
        var activities = snapshot.Select(kv => new IdleSuspendPolicy.SessionActivity(
            kv.Key,
            ReferenceEquals(current, kv.Value),
            kv.Value.IsSuspended,
            kv.Value.IsBusyInBackground || (taskBoardEnabled && taskBoard.HasRunningTask(kv.Key)),
            kv.Value.LastActiveAt));

        foreach (var id in IdleSuspendPolicy.SelectAccountsToSuspend(activities, now))
        {
            if (closing) return;
            if (snapshot.TryGetValue(id, out var host) && !sessions.IsCurrent(id, host))
                await host.TrySuspendAsync();
        }
    }

    // ---------- 全屏 ----------

    private void SetFullscreen(bool value)
    {
        if (fullscreen == value || closing) return;
        try { store.SetFullscreen(value); ApplyFullscreen(value); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastFullscreenSaveFailed, ex); }
    }

    private void ApplyFullscreen(bool value)
    {
        fullscreen = value;
        if (value)
        {
            preFullscreenState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = preFullscreenState;
        }
        UpdateSidebarLayout();
    }

    private void UpdateSidebarLayout()
    {
        if (fullscreen)
        {
            SidebarCol.Width = new GridLength(0);
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        else if (sidebarHidden)
        {
            SidebarCol.Width = new GridLength(4);
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Visible;
        }
        else if (drawerManuallyExpanded && !drawerAutoCollapsed)
        {
            SidebarCol.Width = new GridLength(300);
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Visible;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarCol.Width = new GridLength(56);
            Rail.Visibility = Visibility.Visible;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        if (DrawerContent.Visibility == Visibility.Visible && taskBoardEnabled && showingTaskTab && taskListDirty)
        {
            RenderTaskBoard();
        }
    }

    // ---------- WebView2 生命周期与外链栏 ----------

    private async Task<AccountWebHost> CreateWebViewAsync(
        long id, BrowserSessionConfiguration configuration, CancellationToken cancellationToken)
    {
        var host = await AccountWebHost.CreateAsync(id, configuration,
            control => WebContainer.Children.Add(control), cancellationToken,
            isDarkTheme: isDarkTheme, downloadDirectory: store.GetDownloadDirectory(),
            autoApproveLevel: autoApproveLevel, taskBoardEnabled: taskBoardEnabled,
            completionSoundEnabled: completionSoundEnabled,
            hasBackground: !string.IsNullOrWhiteSpace(store.FindById(id)?.BackgroundImage));
        try
        {
            if (PendingCredentials.Exists(configuration.ProfileDirectory!))
            {
                try
                {
                    var imported = PendingCredentials.Read(configuration.ProfileDirectory!);
                    var restored = await host.RestoreMuseCookiesAsync(imported.Cookies);
                    if (!restored) Toast(Strings.ToastImportedCookieExpired);
                }
                catch (Exception)
                {
                    Toast(Strings.ToastImportedCookieFailed);
                }
            }
            // 被取消的 host 会销毁；保留 pending，供下次激活恢复 session Cookie。
            cancellationToken.ThrowIfCancellationRequested();
            host.NavigationStarting += OnNavigationStarting;
            host.NavigationCompleted += OnNavigationCompleted;
            host.RendererFailed += OnRendererFailed;
            host.CurrentUrlChanged += OnCurrentUrlChanged;
            host.TaskEventReceived += OnTaskEventReceived;
            host.DownloadFinished += OnDownloadFinished;
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private void RefreshVisibleState()
    {
        var current = sessions.Current;
        foreach (var entry in sessions.Snapshot())
        {
            var isCurrent = viewState.CanShowWebView && viewState.AccountId == entry.Key
                && ReferenceEquals(current, entry.Value) && sessions.IsCurrent(entry.Key, entry.Value);
            // v1.3.8 不抢屏：编排任务账号在当前账号下层后台渲染（真实尺寸、被遮住），
            // 用户看到的页签不变，注入/审批/回收在下层页面照常工作。
            var background = backgroundRenderAccounts.Contains(entry.Key);
            if (isCurrent && !double.IsNaN(entry.Value.Control.Width))
            {
                entry.Value.Control.Width = double.NaN;
                entry.Value.Control.Height = double.NaN;
            }
            entry.Value.SetVisible(!credentialTransferBusy && (isCurrent || background));
            Panel.SetZIndex(entry.Value.Control, isCurrent ? 10 : 0);
        }
        Splash.Visibility = viewState.SplashVisible ? Visibility.Visible : Visibility.Collapsed;
        ErrorOverlay.Visibility = viewState.Error != null ? Visibility.Visible : Visibility.Collapsed;
        ErrorMsg.Text = viewState.Error ?? "";
        RefreshNavigationChrome();
        RefreshBackgroundLayer();
    }

    private void RefreshNavigationChrome()
    {
        var current = sessions.Current;
        var canShow = viewState.CanShowWebView && current != null && !current.IsDisposed;
        PageProgressBar.Visibility = canShow && current!.IsNavigating && !viewState.SplashVisible
            ? Visibility.Visible : Visibility.Collapsed;

        if (canShow && MuseUrlHelper.IsExternalPage(current!.CurrentUrl))
        {
            ExternalNavBar.Visibility = Visibility.Visible;
            ExternalHostText.Text = MuseUrlHelper.DisplayHost(current.CurrentUrl);
            BtnNavBack.IsEnabled = current.CanGoBack;
        }
        else
        {
            ExternalNavBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCurrentUrlChanged(AccountWebHost host, string url)
    {
        if (!sessions.IsCurrent(host.AccountId, host) || closing) return;
        RefreshNavigationChrome();
    }

    private void OnReturnMuseClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is not { IsDisposed: false } host) return;
        try { host.Navigate(startUrl); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastReturnMuseFailed, ex); }
    }

    private void OnNavBackClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is not { CanGoBack: true } host) return;
        try { host.GoBack(); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastNavBackFailed, ex); }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is { IsDisposed: false } host && !string.IsNullOrEmpty(host.CurrentUrl))
            App.TryOpenUrl(host.CurrentUrl);
    }

    private void OnNavigationStarting(AccountWebHost host)
    {
        if (!sessions.IsCurrent(host.AccountId, host) || closing) return;
        viewState.SetError(host.AccountId, viewState.Version, null);
        RefreshVisibleState();
    }

    private void OnNavigationCompleted(AccountWebHost host, bool success, string? error)
    {
        if (!sessions.IsRegistered(host.AccountId, host) || closing || credentialTransferBusy) return;
        if (success) recoveryAttempts.Remove(host.AccountId);
        if (sessions.IsCurrent(host.AccountId, host))
        {
            var version = viewState.Version;
            viewState.SetError(host.AccountId, version, success ? null : error ?? Strings.ErrorGeneric);
            if (success) _ = HideSplashAfterDelayAsync(host.AccountId, version,
                Math.Max(0, MinSplashMs - (Environment.TickCount64 - splashShownAt)));
            RefreshVisibleState();
        }
        _ = ProbeAliveAsync(host);
        if (success) _ = RefreshStaleUsageAsync();
    }

    private async void OnRendererFailed(AccountWebHost host)
    {
        if (closing || !sessions.IsRegistered(host.AccountId, host)) return;
        if (credentialTransferBusy)
        {
            credentialTransferFailures.Add(host);
            return;
        }
        var wasCurrent = sessions.IsCurrent(host.AccountId, host);
        var version = viewState.Version;
        try
        {
            if (!await sessions.InvalidateAsync(host.AccountId, host)) return;
            if (!wasCurrent || !viewState.Matches(host.AccountId, version) || closing) return;
            var attempts = recoveryAttempts.GetValueOrDefault(host.AccountId) + 1;
            recoveryAttempts[host.AccountId] = attempts;
            if (attempts > 2)
            {
                viewState.SetError(host.AccountId, version, Strings.ToastBrowserExitLoop);
                RefreshVisibleState();
                return;
            }
            Toast(Strings.ToastBrowserRebuilding);
            await SwitchTo(host.AccountId, animate: true);
        }
        catch (Exception ex)
        {
            if (viewState.Matches(host.AccountId, version))
            {
                viewState.SetError(host.AccountId, version, Strings.ToastBrowserReleaseFailed);
                RefreshVisibleState();
            }
            ReportOperationFailure(Strings.ToastBrowserRecoverFailed, ex);
        }
    }

    private async Task SwitchTo(long id, bool animate, bool reload = false)
    {
        if (closing || credentialTransferBusy || changingAccounts.Contains(id)) return;
        var account = store.FindById(id);
        if (account == null) return;
        try { store.SetCurrent(id); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastCurrentSaveFailed, ex); return; }

        transition?.Cancel();
        transition?.Dispose();
        transition = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var version = viewState.Begin(id, showSplash: true);
        splashShownAt = Environment.TickCount64;
        SplashName.Text = account.Name;
        SplashTileHost.Child = AvatarStore.MakeAvatarTile(54, account.Avatar, account.AvatarImage, palette);
        RenderAccounts();
        RefreshVisibleState();
        _ = HideSplashAfterDelayAsync(id, version, SplashTimeoutMs);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(transition.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            // 打开账号时重新解析双地址代理（Auto 会探测家里是否可达）。
            var resolved = await ProxyResolver.ResolveAsync(account, timeout.Token);
            effectiveProxies[id] = resolved;
            var host = await sessions.ActivateAsync(id,
                new BrowserSessionConfiguration(resolved.Address, account.ForceProxy, ProfilePath(id), resolved.Source), timeout.Token);
            if (!viewState.Matches(id, version) || closing || credentialTransferBusy) return;
            if (host == null)
            {
                viewState.SetError(id, version, Strings.ToastHostCreateTimeout);
                RefreshVisibleState();
                return;
            }
            // 只有协调器确认激活成功后才消费 pending；删除失败时禁止导航，避免重放旧凭证。
            try { PendingCredentials.Delete(ProfilePath(id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                viewState.SetError(id, version, Strings.ToastPendingCredCleanupFailed);
                RefreshVisibleState();
                return;
            }
            host.ResumeIfSuspended();
            host.TouchActivity();
            _ = host.ApplyAutoApproveLevelAsync(autoApproveLevel);
            _ = host.ApplyTaskBoardAsync(taskBoardEnabled);
            viewState.BindHost(id, version);
            RenderAccounts(); // 刷新列表上的生效代理来源徽标（家里/外面）
            viewState.SetError(id, version, null);
            RefreshVisibleState();
            if (!host.HasNavigated) host.Navigate(startUrl);
            else if (host.Errored || reload) host.Reload();
            else _ = HideSplashAfterDelayAsync(id, version,
                animate ? Math.Max(0, MinSplashMs - (Environment.TickCount64 - splashShownAt)) : 0);
            _ = ProbeAliveAsync(host);
            _ = RefreshStaleUsageAsync();
        }
        catch (Exception ex)
        {
            if (viewState.Matches(id, version))
            {
                viewState.SetError(id, version, ex is FormatException ? ex.Message
                    : Strings.ToastHostCreateFailed);
                RefreshVisibleState();
            }
            Log.I("MuseWebview", $"creation failed id={id} type={ex.GetType().Name}");
        }
    }

    private async Task HideSplashAfterDelayAsync(long id, long version, long milliseconds)
    {
        var token = transition?.Token ?? lifetime.Token;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), token);
            if (!viewState.Matches(id, version)) return;
            if (!viewState.HasHost)
                viewState.SetError(id, version, Strings.ToastHostInitWaiting);
            else viewState.HideSplash(id, version);
            RefreshVisibleState();
        }
        catch (OperationCanceledException) { }
    }

    private async Task AddAccountAsync()
    {
        if (closing || credentialTransferBusy) return;
        try
        {
            var previous = store.FindById(store.GetCurrentId());
            var account = store.AddInheriting(previous);
            editId = confirmDelId = -1;
            await SwitchTo(account.Id, animate: true);
            Toast(string.Format(Strings.ToastCreatedFmt, account.Name));
            sync.TriggerBackground();
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastAccountCreateFailed, ex); }
    }

    private void CommitRename(long id, TextBox input)
    {
        if (credentialTransferBusy) return;
        var name = input.Text.Trim();
        editId = -1;
        if (string.IsNullOrEmpty(name)) { RenderAccounts(); return; }
        try { store.Rename(id, LimitText(name, 16)); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastRenameFailed, ex); }
        sync.TriggerBackground();
        RenderAccounts();
    }

    private static string LimitText(string value, int count)
    {
        var elements = StringInfo.GetTextElementEnumerator(value);
        var text = new System.Text.StringBuilder();
        for (var index = 0; index < count && elements.MoveNext(); index++) text.Append(elements.GetTextElement());
        return text.ToString();
    }

    private async Task DeleteAccountAsync(long id)
    {
        var existing = store.FindById(id);
        if (closing || credentialTransferBusy || existing == null || !changingAccounts.Add(id)) return;
        try
        {
            if (viewState.AccountId == id)
            {
                transition?.Cancel();
                viewState.Clear();
                RefreshVisibleState();
            }
            await sessions.InvalidateAsync(id);
            // 落盘成功后才删目录，保存失败不会留下“账号仍在、登录数据已删”的状态。
            store.Remove(id);
            sync.TriggerBackground();
            effectiveProxies.Remove(id);
            pendingRequests.Remove(id);
            usageCache.Remove(id);
            if (pendingPopupAccountId == id) PendingPopup.IsOpen = false;
            AvatarStore.DeleteImage(existing.AvatarImage);
            BackgroundStore.DeleteImage(existing.BackgroundImage);
            taskBoard.RemoveByAccount(id);
            recoveryAttempts.Remove(id);
            editId = confirmDelId = -1;
            RenderAccounts();
            RenderTaskBoard();
            var removed = await DeleteProfileDirectoryAsync(ProfilePath(id));
            Toast(removed ? Strings.ToastDeleted : Strings.ToastDeleteDirBusy);
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastDeleteIncomplete, ex); }
        finally { changingAccounts.Remove(id); }
        if (!closing && store.GetCurrentId() > 0) await SwitchTo(store.GetCurrentId(), animate: true);
        else if (!closing) { viewState.Clear(); RefreshVisibleState(); }
    }

    private static async Task<bool> DeleteProfileDirectoryAsync(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); });
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4) return false;
                await Task.Delay(300);
            }
        }
        return false;
    }

    private async Task ProbeAliveAsync(AccountWebHost host)
    {
        try
        {
            var names = await host.GetMuseCookieNamesAsync();
            if (!closing && sessions.IsRegistered(host.AccountId, host)) UpdateLogged(host.AccountId, CookieProbe.IsLogged(names));
        }
        catch (Exception ex) { Log.I("MuseAuth", $"probe unavailable id={host.AccountId} type={ex.GetType().Name}"); }
    }

    private void UpdateLogged(long id, bool? logged)
    {
        if (logged == null || closing) return;
        var account = store.FindById(id);
        if (account == null || account.Logged == logged) return;
        store.SetLogged(id, logged.Value);
        if (editId < 0 && confirmDelId < 0) RenderAccounts();
        if (logged.Value) _ = RefreshStaleUsageAsync();
    }

    // ---------- 侧边栏待确认请求（轮询检测 + 徽标 + 浮层确认） ----------

    private void ApplyPendingBadge(long id)
    {
        var count = pendingRequests.TryGetValue(id, out var list) ? list.Count : 0;
        if (railPendingBadges.TryGetValue(id, out var rail))
        {
            rail.Text.Text = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
            rail.Badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (drawerPendingBadges.TryGetValue(id, out var pill))
        {
            pill.Content = Strings.F(nameof(Strings.PendingBadgeFmt), count);
            pill.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async Task PollPendingRequestsAsync()
    {
        if (closing || credentialTransferBusy || pendingPollRunning) return;
        pendingPollRunning = true;
        try
        {
            var snapshot = sessions.Snapshot();
            // 会话已被淘汰/删除的账号：清掉残留状态与徽标。
            foreach (var staleId in pendingRequests.Keys.Where(k => !snapshot.ContainsKey(k)).ToList())
            {
                pendingRequests.Remove(staleId);
                ApplyPendingBadge(staleId);
            }
            foreach (var (id, host) in snapshot)
            {
                if (closing) return;
                // 未登录的账号页面上没有待确认请求，且登录页按钮容易误报，直接跳过。
                if (store.FindById(id) is not { Logged: true }) continue;
                var found = await host.DetectPendingRequestsAsync();
                if (found == null) continue; // 本轮无法判定（挂起/非 muse 页/脚本异常）：保留旧状态
                var previous = pendingRequests.GetValueOrDefault(id);
                var changed = !PendingRequestDetector.SetsEqual(previous, found);
                if (found.Count == 0) pendingRequests.Remove(id);
                else pendingRequests[id] = found;
                if (changed)
                {
                    ApplyPendingBadge(id);
                    if (pendingPopupAccountId == id && PendingPopup.IsOpen) PopulatePendingPopup(id);
                    if (autoApproveLevel >= AutoApproveHelper.LevelStrongReminder && found.Count > 0)
                    {
                        var oldKeys = new HashSet<string>((previous ?? Array.Empty<PendingRequest>()).Select(r => r.StableKey));
                        var fresh = found.Where(r => !oldKeys.Contains(r.StableKey)).ToList();
                        if (fresh.Count > 0 && fresh.Any(r => strongReminderNotified.Add(id + "|" + r.StableKey)))
                            StrongPendingReminder(id, found.Count);
                    }
                }
            }
        }
        catch (Exception ex) { Log.I("MusePending", "poll failed: " + ex.GetType().Name); }
        finally { pendingPollRunning = false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWInfo
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashWInfo info);

    /// <summary>L4 安全版强提醒：响铃 + 闪任务栏 + Toast，确认仍由用户在待确认浮层一键人工完成。</summary>
    private void StrongPendingReminder(long accountId, int count)
    {
        try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && !IsActive)
            {
                var info = new FlashWInfo
                {
                    cbSize = (uint)Marshal.SizeOf<FlashWInfo>(),
                    hwnd = hwnd,
                    dwFlags = 0x00000003 | 0x0000000C, // FLASHW_ALL | FLASHW_TIMERNOFG
                    uCount = 0,
                    dwTimeout = 0,
                };
                _ = FlashWindowEx(ref info);
            }
        }
        catch { }
        var name = store.FindById(accountId)?.Name ?? accountId.ToString();
        Toast(Strings.F(nameof(Strings.PendingStrongReminderFmt), name, count));
    }

    private void OpenPendingPopup(long accountId, FrameworkElement anchor)
    {
        if (closing) return;
        if (!pendingRequests.TryGetValue(accountId, out var list) || list.Count == 0) return;
        pendingPopupAccountId = accountId;
        PendingPopup.PlacementTarget = anchor;
        PopulatePendingPopup(accountId);
        PendingPopup.IsOpen = true;
    }

    private void PopulatePendingPopup(long accountId)
    {
        PendingPopupList.Children.Clear();
        var account = store.FindById(accountId);
        PendingPopupTitle.Text = (account?.Name ?? "") + " · " + Strings.PendingPopupTitle;
        if (!pendingRequests.TryGetValue(accountId, out var list) || list.Count == 0)
        {
            PendingPopupList.Children.Add(new TextBlock
            {
                Text = Strings.PendingEmpty,
                Foreground = palette.MutedText,
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 2),
            });
            return;
        }
        var first = true;
        foreach (var request in list)
        {
            var question = string.IsNullOrEmpty(request.Question) ? Strings.PendingQuestionFallback : request.Question;
            PendingPopupList.Children.Add(new TextBlock
            {
                Text = question,
                Foreground = palette.Foreground,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, first ? 0 : 10, 0, 6),
            });
            first = false;
            foreach (var option in request.Options)
            {
                var capturedRequest = request;
                var capturedOption = option;
                var button = new Button
                {
                    Content = option.Text,
                    FontSize = 12.5,
                    Foreground = palette.Foreground,
                    Background = palette.ButtonBg,
                    Padding = new Thickness(12, 7, 12, 7),
                    Margin = new Thickness(0, 0, 0, 5),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Template = (ControlTemplate)Resources["PillTemplate"],
                    Cursor = Cursors.Hand,
                };
                button.Click += async (_, e) =>
                {
                    e.Handled = true;
                    await ConfirmPendingOptionAsync(accountId, capturedRequest, capturedOption);
                };
                PendingPopupList.Children.Add(button);
            }
        }
    }

    private async Task ConfirmPendingOptionAsync(long accountId, PendingRequest request, PendingRequestOption option)
    {
        PendingPopup.IsOpen = false;
        if (closing) return;
        if (!sessions.Snapshot().TryGetValue(accountId, out var host)) return;
        var ok = await host.ClickPendingOptionAsync(request, option);
        Toast(ok ? Strings.PendingConfirmed : Strings.PendingConfirmFailed);
        // 给页面一点时间处理点击并重渲染，再复检该账号刷新徽标（点没点中都以复检结果为准）。
        try { await Task.Delay(600, lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (closing) return;
        var found = await host.DetectPendingRequestsAsync();
        if (found == null) return;
        if (found.Count == 0) pendingRequests.Remove(accountId);
        else pendingRequests[accountId] = found;
        ApplyPendingBadge(accountId);
    }

    private async void ProbeNonAliveSoon()
    {
        if (closing || credentialTransferBusy || sessions == null) return;
        if (probingDisk) { probeDiskDirty = true; return; }
        probingDisk = true;
        try
        {
            do
            {
                probeDiskDirty = false;
                var hosts = sessions.Snapshot();
                foreach (var account in store.All())
                {
                    if (closing || credentialTransferBusy) return;
                    if (hosts.TryGetValue(account.Id, out var host)) { await ProbeAliveAsync(host); continue; }
                    var names = await Task.Run(() => CookieProbe.ProbeCookieNamesOnDisk(ProfilePath(account.Id)));
                    if (!sessions.Snapshot().ContainsKey(account.Id))
                        UpdateLogged(account.Id, names == null ? null : CookieProbe.IsLogged(names));
                }
            } while (probeDiskDirty && !closing);
        }
        catch (Exception ex) { Log.I("MuseAuth", "disk probe failed: " + ex.GetType().Name); }
        finally { probingDisk = false; }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (credentialTransferBusy) return;
        if (closing) return;
        closing = true;
        StopOrchestrator();
        idleSuspendTimer.Stop();
        pendingPollTimer.Stop();
        PendingPopup.IsOpen = false;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        networkDebounce?.Cancel();
        lifetime.Cancel();
        transition?.Cancel();
        viewState.Close();
        toastTimer.Stop();
        ToastPopup.IsOpen = false;
        RefreshVisibleState();
        try { await sessions.CloseAsync(); }
        catch (Exception ex)
        {
            Log.I("MuseWebview", "close failed: " + ex.GetType().Name);
            MessageBox.Show(Strings.ToastShutdownDirBusy, Strings.AppName);
        }
        finally
        {
            closed = true;
            // 空会话可能同步完成清理；等当前 Closing 事件返回后再关闭。
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void ReportOperationFailure(string operation, Exception exception)
    {
        Log.I("App", operation + ": " + exception.GetType().Name);
        if (!closing) Toast(operation + Strings.ToastDiskHintSuffix);
    }

    // ---------- 账号列表 ----------

    private void RenderAccounts()
    {
        if (store == null || closing || draggingAccountId != null) return;
        railPendingBadges.Clear();
        drawerPendingBadges.Clear();
        usageBars.Clear();
        RailAvatars.Children.Clear();
        AccountList.Children.Clear();
        var query = SearchInput.Text.Trim();
        var accounts = store.All();
        var shown = 0;
        foreach (var account in accounts)
        {
            if (!Matches(account, query)) continue;
            shown++;
            RailAvatars.Children.Add(MakeRailAvatar(account));
            AccountList.Children.Add(MakeDrawerRow(account));
        }
        AccCount.Text = string.Format(Strings.AccountsCountFmt, accounts.Count);
        EmptyState.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DrawerEmpty.Visibility = query.Length > 0 && shown == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool Matches(Account account, string query)
        => query.Length == 0 || account.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || account.Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase));

    private FrameworkElement MakeRailAvatar(Account account)
    {
        var active = account.Id == store.GetCurrentId();
        var container = new Grid { Width = 56, Height = 46, Margin = new Thickness(0, 2, 0, 2), Cursor = Cursors.Hand, ToolTip = account.Name };

        // 左侧当前会话高亮指示条（日夜模式均清晰可见）
        if (active)
        {
            container.Children.Add(new Border
            {
                Width = 3.5,
                Height = 24,
                CornerRadius = new CornerRadius(2),
                Background = palette.Accent,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1.5, 0, 0, 0),
            });
        }

        var avatarHost = new Grid { Width = 42, Height = 42, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        avatarHost.Children.Add(new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(13),
            BorderBrush = active ? palette.Accent : Brushes.Transparent,
            BorderThickness = new Thickness(active ? 2 : 0),
            Padding = new Thickness(active ? 1.5 : 2),
            Background = active ? palette.RowActiveBg : Brushes.Transparent,
            Child = AvatarStore.MakeAvatarTile(36, account.Avatar, account.AvatarImage, palette),
        });
        avatarHost.Children.Add(new Border
        {
            Width = 11,
            Height = 11,
            CornerRadius = new CornerRadius(5.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = account.Logged ? palette.StatusLogged : palette.StatusOffline,
            BorderBrush = palette.RailBg,
            BorderThickness = new Thickness(1.8),
        });
        // 待确认角标：头像右上角琥珀色计数，有待确认请求时才出现（轮询结果驱动）。
        var pendingText = new TextBlock
        {
            Text = "0",
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var pendingBadge = new Border
        {
            Background = ReviewAmberBrush,
            CornerRadius = new CornerRadius(8),
            MinWidth = 16,
            Height = 16,
            Padding = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -2, -2, 0),
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand,
            ToolTip = Strings.CdPendingRequests,
            Child = pendingText,
        };
        pendingBadge.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenPendingPopup(account.Id, pendingBadge); };
        avatarHost.Children.Add(pendingBadge);
        railPendingBadges[account.Id] = (pendingBadge, pendingText);
        ApplyPendingBadge(account.Id);
        container.Children.Add(avatarHost);
        container.MouseLeftButtonUp += async (_, e) => { e.Handled = true; await SwitchTo(account.Id, animate: true); };
        container.ContextMenu = MakeAccountContextMenu(account);
        return container;
    }

    private FrameworkElement MakeDrawerRow(Account account)
    {
        var active = account.Id == store.GetCurrentId();
        var row = new Border
        {
            Background = active ? palette.RowActiveBg : palette.RowBg,
            BorderBrush = active ? palette.Accent : Brushes.Transparent,
            BorderThickness = new Thickness(active ? 1.5 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.Hand,
        };
        row.ContextMenu = MakeAccountContextMenu(account, drawer: true);
        var dock = new DockPanel { LastChildFill = true };
        row.Child = dock;
        if (confirmDelId == account.Id)
        {
            dock.Children.Add(MakeTextBtn(Strings.BtnCancel, false, () => { confirmDelId = -1; RenderAccounts(); }));
            dock.Children.Add(MakeTextBtn(Strings.BtnDelete, true, () => _ = DeleteAccountAsync(account.Id)));
            dock.Children.Add(new TextBlock
            {
                Text = string.Format(Strings.ConfirmDeleteFmt, account.Name),
                Foreground = palette.Foreground,
                FontSize = 12.5,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            return row;
        }
        if (editId == account.Id)
        {
            dock.Children.Add(MakeIconBtn("\uE711", Strings.BtnCancel, () => { editId = -1; RenderAccounts(); }));
            dock.Children.Add(MakeIconBtn("\uE73E", Strings.CdRename, () =>
            {
                if (renameInput != null) CommitRename(account.Id, renameInput);
            }));
            dock.Children.Add(AvatarStore.MakeAvatarTile(40, account.Avatar, account.AvatarImage, palette));
            var input = new TextBox
            {
                Text = account.Name,
                Foreground = palette.Foreground,
                CaretBrush = palette.Foreground,
                FontSize = 13.5,
                Background = palette.InputBg,
                BorderBrush = palette.Accent,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            renameInput = input;
            dock.Children.Add(input);
            input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; CommitRename(account.Id, input); }
                else if (e.Key == Key.Escape) { e.Handled = true; editId = -1; RenderAccounts(); }
            };
            input.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
            return row;
        }
        // 正常行重构：顶部只留头像/名字/状态 + 待确认药丸 + 一个更多按钮；
        // 配置/改名/删除收进更多菜单与右键菜单，不再常驻三按钮挤占名字宽度。
        // 双额度条移到卡片底部全宽显示。
        var card = new Grid();
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.Child = card;

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition());
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetRow(top, 0);
        card.Children.Add(top);

        var avatar = AvatarStore.MakeAvatarTile(38, account.Avatar, account.AvatarImage, palette);
        avatar.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(avatar, 0);
        top.Children.Add(avatar);

        var info = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 6, 0),
        };
        info.Children.Add(new TextBlock
        {
            Text = account.Name,
            Foreground = palette.Foreground,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = account.Name,
        });
        var status = new TextBlock
        {
            Foreground = palette.MutedText,
            FontSize = 11,
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        status.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = account.Logged ? palette.StatusLogged : palette.StatusOffline });
        status.Inlines.Add(account.Logged ? Strings.StatusLogged : Strings.StatusNotLogged);
        // 生效代理来源徽标：已打开/已预载的账号用真实解析结果，未打开的仅在模式固定时可确定。
        var proxySource = ProxySource.None;
        if (effectiveProxies.TryGetValue(account.Id, out var effective)) proxySource = effective.Source;
        else if (account.ProxyMode != ProxyMode.Auto) proxySource = ProxyResolver.ResolveStatic(account).Source;
        if (proxySource != ProxySource.None)
            status.Inlines.Add(" · " + (proxySource == ProxySource.Home ? Strings.ProxyBadgeHome : Strings.ProxyBadgeOutside));
        info.Children.Add(status);
        Grid.SetColumn(info, 1);
        top.Children.Add(info);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // 待确认药丸：有待确认请求时才出现，点开浮层直接确认，不用切进该账号。
        var pendingPill = new Button
        {
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ReviewPillBrush,
            Template = (ControlTemplate)Resources["PillTemplate"],
            ToolTip = Strings.CdPendingRequests,
            Visibility = Visibility.Collapsed,
        };
        pendingPill.Click += (_, e) => { e.Handled = true; OpenPendingPopup(account.Id, pendingPill); };
        actions.Children.Add(pendingPill);
        drawerPendingBadges[account.Id] = pendingPill;
        ApplyPendingBadge(account.Id);

        Button? moreButton = null;
        moreButton = MakeIconBtn("\uE712", Strings.CdMoreActions, () =>
        {
            var menu = MakeAccountContextMenu(account, drawer: true);
            moreButton!.ContextMenu = menu;
            menu.PlacementTarget = moreButton;
            menu.IsOpen = true;
        });
        moreButton.Width = 28;
        moreButton.Height = 28;
        moreButton.Margin = new Thickness(0);
        actions.Children.Add(moreButton);
        Grid.SetColumn(actions, 2);
        top.Children.Add(actions);

        var usageBarsPanel = BuildUsageBars(account.Id);
        Grid.SetRow(usageBarsPanel, 1);
        card.Children.Add(usageBarsPanel);

        AttachAccountOrderHandlers(row, account);
        row.MouseLeftButtonUp += async (_, e) =>
        {
            accountDragStart = null;
            if (suppressAccountClick)
            {
                suppressAccountClick = false;
                e.Handled = true;
                return;
            }
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            await SwitchTo(account.Id, animate: true);
        };
        return row;
    }

    // ---------- 账号行双额度细进度条（周额度 / 永久额度） ----------

    /// <summary>构建账号行底部的双额度条并登记控件引用，随后按缓存快照刷新一次显示。</summary>
    private FrameworkElement BuildUsageBars(long accountId)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
        var weeklyRow = MakeUsageBarRow(Strings.UsageWeeklyShort, out var weeklyTrack, out var weeklyFill, out var weeklyPct);
        var topupRow = MakeUsageBarRow(Strings.UsageTopupShort, out var topupTrack, out var topupFill, out var topupPct);
        panel.Children.Add(weeklyRow);
        panel.Children.Add(topupRow);
        usageBars[accountId] = new UsageBarRefs
        {
            Panel = panel,
            WeeklyTrack = weeklyTrack,
            WeeklyFill = weeklyFill,
            WeeklyPct = weeklyPct,
            TopupTrack = topupTrack,
            TopupFill = topupFill,
            TopupPct = topupPct,
        };
        ApplyUsageBars(accountId);
        return panel;
    }

    /// <summary>一条细额度行：短标签 + 3px 轨道（星形列宽按百分比分配） + 右侧小字百分比。</summary>
    private Grid MakeUsageBarRow(string label, out Grid track, out Border fill, out TextBlock pct)
    {
        var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var labelBlock = new TextBlock
        {
            Text = label,
            FontSize = 9.5,
            MinWidth = 28,
            Foreground = palette.MutedText,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(labelBlock, 0);
        row.Children.Add(labelBlock);

        track = new Grid();
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Star) });
        fill = new Border { CornerRadius = new CornerRadius(1.5), Background = palette.BorderBrush };
        Grid.SetColumn(fill, 0);
        track.Children.Add(fill);
        var trackBorder = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(1.5),
            Background = palette.BorderBrush,
            Margin = new Thickness(5, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = track,
        };
        Grid.SetColumn(trackBorder, 1);
        row.Children.Add(trackBorder);

        pct = new TextBlock
        {
            Text = "—",
            FontSize = 10,
            Foreground = palette.MutedText,
            MinWidth = 34,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(pct, 2);
        row.Children.Add(pct);
        return row;
    }

    /// <summary>按缓存快照刷新某账号的双条（无数据 = 空条 + 「—」占位，不弹窗不报错）。</summary>
    private void ApplyUsageBars(long accountId)
    {
        if (!usageBars.TryGetValue(accountId, out var refs)) return;
        var snapshot = usageCache.Get(accountId);
        ApplyUsageBar(refs.WeeklyTrack, refs.WeeklyFill, refs.WeeklyPct, snapshot?.WeeklyUsedPct);
        ApplyUsageBar(refs.TopupTrack, refs.TopupFill, refs.TopupPct, snapshot?.TopupUsedPct);
        refs.Panel.ToolTip = BuildUsageToolTip(snapshot);
    }

    private void ApplyUsageBar(Grid track, Border fill, TextBlock pct, double? usedPct)
    {
        var value = usedPct ?? 0;
        track.ColumnDefinitions[0].Width = new GridLength(value, GridUnitType.Star);
        track.ColumnDefinitions[1].Width = new GridLength(100 - value, GridUnitType.Star);
        var band = UsageQuota.BandOf(usedPct);
        fill.Background = band switch
        {
            UsageBand.Warn => ReviewAmberBrush,
            UsageBand.Danger => UsageDangerBrush,
            UsageBand.Normal => palette.Accent,
            _ => palette.BorderBrush,
        };
        pct.Text = usedPct is { } p ? $"{Math.Round(p)}%" : "—";
        pct.Foreground = band is UsageBand.Warn or UsageBand.Danger ? fill.Background : palette.MutedText;
    }

    private static string BuildUsageToolTip(UsageQuotaSnapshot? snapshot)
    {
        if (snapshot == null) return Strings.UsageTipUnknown;
        var weekly = snapshot.WeeklyUsedPct is { } w ? $"{Math.Round(w)}%" : "—";
        var topup = snapshot.TopupUsedPct is { } t ? $"{Math.Round(t)}%" : "—";
        var text = Strings.F(nameof(Strings.UsageWeeklyTipFmt), weekly)
            + " · " + Strings.F(nameof(Strings.UsageTopupTipFmt), topup);
        if (!string.IsNullOrWhiteSpace(snapshot.TopupLeftLabel)) text += " · " + snapshot.TopupLeftLabel;
        if (!string.IsNullOrWhiteSpace(snapshot.Plan))
            text += "\n" + Strings.F(nameof(Strings.UsagePlanTipFmt), snapshot.Plan);
        return text;
    }

    /// <summary>
    /// 额度刷新总入口（启动/切号/打开抽屉/导航完成/登录态变化/每分钟定时器共用）：
    /// 覆盖所有已登录账号。已有 host 的直接在该 host 的隐藏页读取；未打开过的账号经
    /// SessionCoordinator.EnsureAsync 后台预载到 sessions（不切当前页、同 profile/代理隔离、
    /// 同一容量/LRU 规则；超过 4 个常驻时最旧非当前 host 会被淘汰，但额度快照保留）。
    /// 成功 30 分钟、失败 3 分钟节流（UsageQuotaCache）。挂起 host 先恢复再读。
    /// </summary>
    private async Task RefreshStaleUsageAsync()
    {
        if (closing || credentialTransferBusy || usageSweepRunning || sessions == null) return;
        usageSweepRunning = true;
        var effectiveChanged = false;
        try
        {
            var currentId = store.GetCurrentId();
            var accounts = store.All()
                .OrderByDescending(account => account.Id == currentId)
                .ToList();
            foreach (var account in accounts)
            {
                if (closing || credentialTransferBusy) return;
                if (!account.Logged || changingAccounts.Contains(account.Id)) continue;
                if (!usageCache.ShouldRefresh(account.Id, DateTimeOffset.Now)) continue;

                AccountWebHost? host = null;
                try
                {
                    var latest = store.FindById(account.Id);
                    if (latest is not { Logged: true } || changingAccounts.Contains(account.Id)) continue;
                    if (!sessions.Snapshot().TryGetValue(account.Id, out host))
                    {
                        // 当前账号尚无 host 说明正在激活/创建失败，交给切号与导航完成触发补读；
                        // 后台预载不接管当前选择。
                        if (account.Id == currentId) continue;
                        if (sessions.HasPendingActivations)
                        {
                            Log.I("MuseUsage", $"preload skipped id={account.Id} reason=activation-pending");
                            continue;
                        }
                        var snapshot = sessions.Snapshot();
                        if (snapshot.Count >= MaxAliveWebviews
                            && snapshot.Any(entry => entry.Key != currentId
                                && (entry.Value.IsBusyInBackground
                                    || (taskBoardEnabled && taskBoard.HasRunningTask(entry.Key)))))
                        {
                            Log.I("MuseUsage", $"preload skipped id={account.Id} reason=capacity-busy");
                            continue;
                        }
                        var resolved = await ProxyResolver.ResolveAsync(latest, lifetime.Token);
                        if (closing || credentialTransferBusy || changingAccounts.Contains(account.Id)) continue;
                        if (!effectiveProxies.TryGetValue(account.Id, out var previous)
                            || previous != resolved)
                        {
                            effectiveProxies[account.Id] = resolved;
                            effectiveChanged = true;
                        }
                        host = await sessions.EnsureAsync(account.Id,
                            new BrowserSessionConfiguration(resolved.Address, latest.ForceProxy,
                                ProfilePath(account.Id), resolved.Source),
                            lifetime.Token);
                        RefreshVisibleState();
                        if (host == null)
                        {
                            Log.I("MuseUsage", $"preload skipped id={account.Id} reason=ensure-null");
                            continue;
                        }
                    }

                    if (host.IsDisposed || changingAccounts.Contains(account.Id)
                        || store.FindById(account.Id) is not { Logged: true }) continue;
                    if (host.IsSuspended) host.ResumeIfSuspended();
                    await RefreshUsageAsync(account.Id, host);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.I("MuseUsage", $"refresh failed id={account.Id} type={ex.GetType().Name}");
                    usageCache.RecordFailure(account.Id, DateTimeOffset.Now);
                }
            }
        }
        catch (Exception ex) { Log.I("MuseUsage", "sweep failed: " + ex.GetType().Name); }
        finally
        {
            usageSweepRunning = false;
            if (effectiveChanged && !closing && !credentialTransferBusy && editId < 0 && confirmDelId < 0) RenderAccounts();
        }
    }

    private async Task RefreshUsageAsync(long accountId, AccountWebHost host)
    {
        if (!usageRefreshing.Add(accountId)) return;
        try
        {
            var result = await host.FetchUsageAsync(lifetime.Token);
            var now = DateTimeOffset.Now;
            if (result.Text != null && UsageQuota.TryParsePageText(result.Text, now, out var snapshot))
            {
                usageCache.RecordSuccess(accountId, snapshot);
                ApplyUsageBars(accountId);
            }
            else if (result.Text != null)
            {
                Log.I("MuseUsage",
                    $"parse failed id={accountId} textLength={result.Text.Length} status={result.Status} last={result.LastProbeState ?? "-"} detail={result.Detail ?? "-"}");
                usageCache.RecordFailure(accountId, now);
            }
            else
            {
                Log.I("MuseUsage",
                    $"fetch null id={accountId} status={result.Status} last={result.LastProbeState ?? "-"} detail={result.Detail ?? "-"}");
                usageCache.RecordFailure(accountId, now);
            }
        }
        catch (Exception ex)
        {
            Log.I("MuseUsage", $"refresh failed id={accountId} type={ex.GetType().Name}");
            usageCache.RecordFailure(accountId, DateTimeOffset.Now);
        }
        finally { usageRefreshing.Remove(accountId); }
    }

    private ContextMenu MakeAccountContextMenu(Account account, bool drawer = false)
    {
        var menu = new ContextMenu();
        var config = new MenuItem { Header = Strings.CdConfig };
        config.Click += (_, _) => _ = OpenConfigAsync(account.Id);
        menu.Items.Add(config);

        var copyCk = new MenuItem { Header = Strings.CdCopyCk };
        copyCk.Click += (_, _) => _ = CopyCkAsync(account);
        menu.Items.Add(copyCk);

        var rename = new MenuItem { Header = Strings.CdRename };
        rename.Click += (_, _) =>
        {
            editId = account.Id;
            confirmDelId = -1;
            if (!drawer) OpenDrawer();
            RenderAccounts();
        };
        menu.Items.Add(rename);
        menu.Items.Add(new Separator());

        var delete = new MenuItem
        {
            Header = drawer ? Strings.CdDelete : string.Format(Strings.ContextDeleteFmt, account.Name),
        };
        delete.Click += async (_, _) =>
        {
            if (drawer)
            {
                // 展开列表里沿用行内确认态，避免误触直接删除。
                confirmDelId = account.Id;
                editId = -1;
                RenderAccounts();
                return;
            }
            var result = MessageBox.Show(
                string.Format(Strings.ConfirmDeleteFmt, account.Name), Strings.ConfirmDeleteTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (result == MessageBoxResult.Yes) await DeleteAccountAsync(account.Id);
        };
        menu.Items.Add(delete);
        return menu;
    }

    private async Task CopyCkAsync(Account account)
    {
        if (!sessions.Snapshot().TryGetValue(account.Id, out var host) || host.IsDisposed)
        {
            Toast(string.Format(Strings.ToastCkNeedOpenFmt, account.Name));
            return;
        }
        try
        {
            var cookies = await host.Core.CookieManager.GetCookiesAsync("https://muse.ai/")
                .WaitAsync(TimeSpan.FromSeconds(5));
            var museCookies = cookies
                .Where(cookie => (cookie.Domain ?? "").EndsWith("muse.ai", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (!museCookies.Any(cookie => cookie.Name == AccountWebHost.AuthCookieName))
            {
                Toast(string.Format(Strings.ToastCkNotLoggedInFmt, account.Name));
                return;
            }
            Clipboard.SetText(string.Join("; ", museCookies.Select(cookie => cookie.Name + "=" + cookie.Value)));
            Toast(string.Format(Strings.ToastCkCopiedFmt, account.Name));
        }
        catch (Exception ex)
        {
            Log.I("CopyCk", "failed: " + ex.GetType().Name);
            Toast(Strings.ToastCkFailed);
        }
    }

    private static bool IsButtonSource(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ButtonBase) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private Brush AccentBrush => palette.Accent;
    private Button MakeIconBtn(string glyph, string tooltip, Action onClick)
    {
        var button = new Button
        {
            Style = (Style)Resources["IconButtonSm"],
            Background = palette.ButtonBg,
            ToolTip = tooltip,
            Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, Foreground = palette.SecondaryText },
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(button, Dock.Right);
        button.Click += (_, e) => { e.Handled = true; onClick(); };
        return button;
    }

    private Button MakeTextBtn(string text, bool danger, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 12,
            Foreground = danger ? Brushes.White : palette.Foreground,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = danger ? Brushes.IndianRed : palette.ButtonBg,
            Template = (ControlTemplate)Resources["PillTemplate"],
        };
        DockPanel.SetDock(button, Dock.Right);
        button.Click += (_, e) => { e.Handled = true; onClick(); };
        return button;
    }

    private async Task OpenConfigAsync(long id)
    {
        if (closing || credentialTransferBusy || changingAccounts.Contains(id)) return;
        var account = store.FindById(id);
        if (account == null) return;
        try
        {
            var window = new AccountConfigWindow(account, updated => { store.Update(updated); sync.TriggerBackground(); }, avatarDirectory, palette,
                ProfilePath(id)) { Owner = this };
            window.ShowDialog();
            RenderAccounts();
            if (window.Saved)
            {
                // 背景图可能已更换/清除：同步到存活 host 并刷新背景层（代理变了走重建路径时新 host 会自带）
                var updatedAccount = store.FindById(id);
                if (sessions.Snapshot().TryGetValue(id, out var liveHost))
                    liveHost.SetBackgroundEnabled(!string.IsNullOrWhiteSpace(updatedAccount?.BackgroundImage));
                RefreshBackgroundLayer();
            }
            if (window.CookiesImported)
            {
                // 粘贴的 CK 已写入待恢复文件：重建会话让 CreateWebViewAsync 立即消费并校验，
                // 再打开该账号验证登录态（恢复失败/过期时已有 Toast 提示重新登录）。
                var wasCurrent = store.GetCurrentId() == id;
                await ApplySavedConfigurationAsync(id);
                if (!wasCurrent && !closing) await SwitchTo(id, animate: true);
                return;
            }
            if (!window.Saved || !window.ProxyChanged) return;
            await ApplySavedConfigurationAsync(id);
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastConfigRebuildFailed, ex); }
    }

    internal async Task ApplySavedConfigurationAsync(long id)
    {
        if (credentialTransferBusy || !changingAccounts.Add(id)) return;
        var wasCurrent = store.GetCurrentId() == id;
        if (wasCurrent) { transition?.Cancel(); viewState.Clear(); RefreshVisibleState(); }
        try { await sessions.InvalidateAsync(id); }
        finally { changingAccounts.Remove(id); }
        if (wasCurrent && !closing && store.GetCurrentId() == id) await SwitchTo(id, animate: true);
    }

    private void OpenDrawer(bool manual = true)
    {
        if (fullscreen || closing) return;
        sidebarHidden = false;
        drawerAutoCollapsed = false;
        if (manual) drawerManuallyExpanded = true;
        UpdateSidebarLayout();
        if (sessions != null) _ = RefreshStaleUsageAsync();
    }

    private void CloseDrawer(bool manual = true)
    {
        if (fullscreen || sidebarHidden) return;
        if (manual) drawerManuallyExpanded = false;
        drawerAutoCollapsed = !manual;
        UpdateSidebarLayout();
    }

    private void HideSidebar()
    {
        if (fullscreen || closing) return;
        sidebarHidden = true;
        drawerManuallyExpanded = false;
        UpdateSidebarLayout();
    }

    private void OnSidebarEdgeMouseEnter(object sender, MouseEventArgs e) => OpenDrawer();

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || fullscreen || closing || sidebarHidden) return;
        if (ActualWidth < 980 && drawerManuallyExpanded)
            drawerAutoCollapsed = true;
        else if (ActualWidth >= 1120)
            drawerAutoCollapsed = false;
        UpdateSidebarLayout();
    }

    private void OnDownloadFinished(AccountWebHost host, bool ok, string path)
    {
        Dispatcher.BeginInvoke(new Action(() =>
            Toast(ok ? $"下载完成：{path}" : $"下载失败：{System.IO.Path.GetFileName(path)}")));
    }

    private void Toast(string message)
    {
        if (closing) return;
        ToastText.Text = message;
        ToastPopup.IsOpen = true;
        toastTimer.Stop();
        toastTimer.Start();
    }

    private void OnRailExpandClick(object sender, RoutedEventArgs e) => OpenDrawer();
    private void OnCollapseClick(object sender, RoutedEventArgs e) => CloseDrawer();
    private void OnHideSidebarClick(object sender, RoutedEventArgs e) => HideSidebar();
    private async void OnAddAccountClick(object sender, RoutedEventArgs e) => await AddAccountAsync();
    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!fullscreen);
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RenderAccounts();
    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        var id = store.GetCurrentId();
        recoveryAttempts.Remove(id);
        if (id > 0) await SwitchTo(id, animate: true, reload: true);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.B && e.KeyboardDevice.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && !fullscreen)
        {
            if (sidebarHidden) OpenDrawer();
            else HideSidebar();
            e.Handled = true;
        }
        else if (key == Key.F11) { SetFullscreen(!fullscreen); e.Handled = true; }
        else if (key == Key.Escape)
        {
            if (editId > 0) { editId = -1; RenderAccounts(); e.Handled = true; }
            else if (fullscreen) { SetFullscreen(false); e.Handled = true; }
            else if (DrawerContent.Visibility == Visibility.Visible) { CloseDrawer(); e.Handled = true; }
        }
        else if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && key == Key.Left
            && sessions.Current is { CanGoBack: true } host)
        {
            try { host.GoBack(); e.Handled = true; }
            catch (Exception ex) { ReportOperationFailure(Strings.ToastNavBackFailed, ex); }
        }
    }
}
