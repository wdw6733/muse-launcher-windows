using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>全局设置弹窗：统一收敛外观主题、界面语言、自动审批分级、主任务面板开关、下载目录、凭证迁移与在线更新。</summary>
public partial class GlobalSettingsWindow : Window
{
    private readonly Func<bool> toggleTheme;
    private readonly Func<string, string> setLanguage;
    private readonly Func<int, int> setAutoApproveLevel;
    private readonly Func<bool> toggleTaskBoard;
    private readonly Func<bool> toggleCompletionSound;
    private readonly Func<bool> toggleOrchestration;
    private readonly Func<int, int> setOrchestrationPort;
    private readonly Func<string> copyOrchestrationToken;
    private bool orchestrationEnabled;
    private int orchestrationPort;
    private string orchestrationStatus;
    private readonly Func<string> pickDownloadDir;
    private readonly Func<string> resetDownloadDir;
    private readonly Action openCredentials;
    private readonly Action checkUpdate;
    private readonly Action installLocalUpdate;
    private readonly Func<bool> toggleSync;
    private readonly Action<string> setSyncKey;
    private readonly Action<string> setSyncUsername;
    private readonly Action<string> setSyncAddresses;
    private readonly Action<string> setCeoPlatformUrl;
    private readonly Func<Task<string>> syncNow;
    private readonly Func<IReadOnlyList<Account>> getAccounts;
    private readonly Func<bool> toggleLogin;
    private readonly Action<string, string> saveLoginCredentials;
    private bool loginEnabled;
    private readonly CancellationTokenSource lifetime = new();
    private bool proxyChecking;
    private List<ProxyCheckRowData>? activeProxyRows;
    private int proxyCheckDone;
    private int proxyCheckTotal;
    private readonly bool hasUpdate;
    private readonly string currentVersion;
    private bool isDarkTheme;
    private string currentLanguagePref;
    private bool taskBoardEnabled;
    private bool completionSoundEnabled;
    private bool syncEnabled;
    private string currentDownloadDir;
    private bool suppressLevelEvents = true;
    private ThemePalette palette;

    public GlobalSettingsWindow(
        bool isDarkTheme,
        string languagePref,
        int autoApproveLevel,
        bool taskBoardEnabled,
        bool completionSoundEnabled,
        string downloadDir,
        string currentVersion,
        bool hasUpdate,
        Func<bool> toggleTheme,
        Func<string, string> setLanguage,
        Func<int, int> setAutoApproveLevel,
        Func<bool> toggleTaskBoard,
        Func<bool> toggleCompletionSound,
        bool orchestrationEnabled,
        int orchestrationPort,
        string orchestrationStatus,
        Func<bool> toggleOrchestration,
        Func<int, int> setOrchestrationPort,
        Func<string> copyOrchestrationToken,
        Func<string> pickDownloadDir,
        Func<string> resetDownloadDir,
        Action openCredentials,
        Action checkUpdate,
        Action installLocalUpdate,
        bool syncEnabled,
        string syncKey,
        string syncUsername,
        string syncAddresses,
        string syncStatus,
        Func<bool> toggleSync,
        Action<string> setSyncKey,
        Action<string> setSyncUsername,
        Action<string> setSyncAddresses,
        Func<Task<string>> syncNow,
        Func<IReadOnlyList<Account>> getAccounts,
        bool loginEnabled,
        string loginUsername,
        Func<bool> toggleLogin,
        Action<string, string> saveLoginCredentials,
        string ceoPlatformUrl,
        Action<string> setCeoPlatformUrl)
    {
        this.getAccounts = getAccounts;
        this.loginEnabled = loginEnabled;
        this.toggleLogin = toggleLogin;
        this.saveLoginCredentials = saveLoginCredentials;
        this.isDarkTheme = isDarkTheme;
        currentLanguagePref = LanguageHelper.Normalize(languagePref);
        this.taskBoardEnabled = taskBoardEnabled;
        this.completionSoundEnabled = completionSoundEnabled;
        this.syncEnabled = syncEnabled;
        this.toggleSync = toggleSync;
        this.setSyncKey = setSyncKey;
        this.setSyncUsername = setSyncUsername;
        this.setSyncAddresses = setSyncAddresses;
        this.setCeoPlatformUrl = setCeoPlatformUrl;
        this.syncNow = syncNow;
        currentDownloadDir = downloadDir ?? "";
        this.toggleTheme = toggleTheme;
        this.setLanguage = setLanguage;
        this.setAutoApproveLevel = setAutoApproveLevel;
        this.toggleTaskBoard = toggleTaskBoard;
        this.toggleCompletionSound = toggleCompletionSound;
        this.orchestrationEnabled = orchestrationEnabled;
        this.orchestrationPort = orchestrationPort;
        this.orchestrationStatus = orchestrationStatus ?? "";
        this.toggleOrchestration = toggleOrchestration;
        this.setOrchestrationPort = setOrchestrationPort;
        this.copyOrchestrationToken = copyOrchestrationToken;
        this.pickDownloadDir = pickDownloadDir;
        this.resetDownloadDir = resetDownloadDir;
        this.openCredentials = openCredentials;
        this.checkUpdate = checkUpdate;
        this.installLocalUpdate = installLocalUpdate;
        this.hasUpdate = hasUpdate;
        this.currentVersion = currentVersion;
        palette = ThemePalette.For(isDarkTheme);

        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;
        Closed += (_, _) => lifetime.Cancel();
        LoginUserBox.Text = loginUsername ?? "admin";
        SyncKeyBox.Password = syncKey ?? "";
        SyncUserBox.Text = syncUsername ?? "";
        SyncAddrBox.Text = syncAddresses ?? "";
        SyncStatusText.Text = syncStatus ?? "";
        CeoUrlBox.Text = CeoPlatformHelper.Normalize(ceoPlatformUrl);
        OrchestrationPortBox.Text = this.orchestrationPort.ToString();
        RefreshOrchestrationVisual();
        SelectLevelRadio(autoApproveLevel);
        suppressLevelEvents = false;
        ApplyLanguage();
        RefreshDynamicText(autoApproveLevel);
        ApplyTheme();
    }

    private void SelectLevelRadio(int level)
    {
        var clamped = AutoApproveHelper.ClampLevel(level);
        RbLevel0.IsChecked = clamped == AutoApproveHelper.LevelOff;
        RbLevel1.IsChecked = clamped == AutoApproveHelper.LevelForeground;
        RbLevel2.IsChecked = clamped == AutoApproveHelper.LevelMultiAccount;
        RbLevel3.IsChecked = clamped == AutoApproveHelper.LevelFullBackground;
        RbLevel4.IsChecked = clamped == AutoApproveHelper.LevelStrongReminder;
    }

    private void ApplyLanguage()
    {
        Title = Strings.GsTitle;
        LblTheme.Text = Strings.GsThemeTitle;
        LblLanguage.Text = Strings.GsLangTitle;
        BtnLangSystem.Content = Strings.GsLangSystem;
        BtnLangZh.Content = Strings.GsLangZh;
        BtnLangEn.Content = Strings.GsLangEn;

        LblAutoApprove.Text = Strings.GsAutoApproveTitle;
        SubAutoApprove.Text = Strings.GsAutoApproveHint;
        TxtL0Title.Text = Strings.GsAutoApproveL0Title;
        TxtL0Desc.Text = Strings.GsAutoApproveL0Desc;
        TxtL1Title.Text = Strings.GsAutoApproveL1Title;
        TxtL1Desc.Text = Strings.GsAutoApproveL1Desc;
        TxtL2Title.Text = Strings.GsAutoApproveL2Title;
        TxtL2Desc.Text = Strings.GsAutoApproveL2Desc;
        TxtL3Title.Text = Strings.GsAutoApproveL3Title;
        TxtL3Desc.Text = Strings.GsAutoApproveL3Desc;
        TxtL4Title.Text = Strings.GsAutoApproveL4Title;
        TxtL4Desc.Text = Strings.GsAutoApproveL4Desc;

        LblTaskBoard.Text = Strings.GsTaskBoardTitle;
        SubTaskBoard.Text = Strings.GsTaskBoardSub;

        LblOrchestration.Text = Strings.GsOrchTitle;
        SubOrchestration.Text = Strings.GsOrchSub;
        LblOrchestrationPort.Text = Strings.GsOrchPort;
        BtnOrchestrationPort.Content = Strings.GsOrchSavePort;
        BtnOrchestrationToken.Content = Strings.GsOrchCopyToken;
        LblOrchestrationStatusTitle.Text = Strings.GsOrchStatus;

        LblSound.Text = Strings.GsSoundTitle;
        SubSound.Text = Strings.GsSoundSub;

        LblSync.Text = Strings.GsSyncTitle;
        SubSync.Text = Strings.GsSyncSub;
        LblSyncKey.Text = Strings.GsSyncKey;
        LblSyncUser.Text = Strings.GsSyncUser;
        LblSyncAddr.Text = Strings.GsSyncAddr;
        BtnSyncNow.Content = Strings.GsSyncNow;

        LblCeo.Text = Strings.GsCeoTitle;
        SubCeo.Text = Strings.GsCeoSub;
        LblCeoAddr.Text = Strings.GsCeoAddr;
        BtnOpenCeo.Content = Strings.GsCeoOpen;
        BtnLocalUpdate.Content = Strings.GsLocalUpdate;

        LblProxyCheck.Text = Strings.GsProxyCheckTitle;
        SubProxyCheck.Text = Strings.GsProxyCheckSub;
        BtnProxyCheck.Content = Strings.GsProxyCheckStart;

        LblDownload.Text = Strings.GsDownloadTitle;
        BtnResetDir.Content = Strings.GsDownloadReset;
        BtnPickDir.Content = Strings.GsDownloadPick;

        LblCredentials.Text = Strings.GsCredentialsTitle;
        SubCredentials.Text = Strings.GsCredentialsSub;
        BtnCredentials.Content = Strings.GsCredentialsBtn;

        LblUpdate.Text = Strings.GsUpdateTitle;
        BtnClose.Content = Strings.GsDone;
    }

    private void RefreshDynamicText(int level)
    {
        SubTheme.Text = isDarkTheme ? Strings.GsThemeSubDark : Strings.GsThemeSubLight;
        BtnThemeToggle.Content = isDarkTheme ? Strings.GsThemeBtnToLight : Strings.GsThemeBtnToDark;

        SubLanguage.Text = currentLanguagePref switch
        {
            LanguageHelper.Zh => Strings.GsLangSubZh,
            LanguageHelper.En => Strings.GsLangSubEn,
            _ => Strings.GsLangSubSystem,
        };
        RefreshLanguageButtonsVisual();

        AutoApproveBadge.Text = level == AutoApproveHelper.LevelOff
            ? Strings.GsAutoApproveOff
            : $"L{level} · {Strings.AutoApproveLevelShortName(level)}";
        AutoApproveBadge.Foreground = level > AutoApproveHelper.LevelOff ? palette.Accent : palette.MutedText;

        RefreshTaskBoardToggleVisual();
        RefreshSoundToggleVisual();
        RefreshOrchestrationVisual();
        RefreshLoginToggleVisual();
        RefreshSyncToggleVisual();

        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;

        SubUpdate.Text = hasUpdate
            ? Strings.F(nameof(Strings.GsUpdateSubHasUpdateFmt), currentVersion)
            : Strings.F(nameof(Strings.GsUpdateSubCurrentFmt), currentVersion);
        BtnCheckUpdate.Content = hasUpdate ? Strings.GsUpdateBtnView : Strings.GsUpdateBtnCheck;

        RenderProxyResults();
        RefreshProxySummary();
    }

    private void RefreshLanguageButtonsVisual()
    {
        StyleLangButton(BtnLangSystem, currentLanguagePref == LanguageHelper.System);
        StyleLangButton(BtnLangZh, currentLanguagePref == LanguageHelper.Zh);
        StyleLangButton(BtnLangEn, currentLanguagePref == LanguageHelper.En);
    }

    private void StyleLangButton(Button btn, bool selected)
    {
        btn.Background = selected ? palette.Accent : palette.ButtonBg;
        btn.Foreground = selected ? Brushes.White : palette.Foreground;
    }

    private void RefreshTaskBoardToggleVisual()
    {
        BtnTaskBoardToggle.Content = taskBoardEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnTaskBoardToggle.Background = taskBoardEnabled ? palette.Accent : palette.ButtonBg;
        BtnTaskBoardToggle.Foreground = taskBoardEnabled ? Brushes.White : palette.Foreground;
    }

    private void RefreshSoundToggleVisual()
    {
        BtnSoundToggle.Content = completionSoundEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnSoundToggle.Background = completionSoundEnabled ? palette.Accent : palette.ButtonBg;
        BtnSoundToggle.Foreground = completionSoundEnabled ? Brushes.White : palette.Foreground;
    }

    private void RefreshSyncToggleVisual()
    {
        BtnSyncToggle.Content = syncEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnSyncToggle.Background = syncEnabled ? palette.Accent : palette.ButtonBg;
        BtnSyncToggle.Foreground = syncEnabled ? Brushes.White : palette.Foreground;
    }

    private void RefreshLoginToggleVisual()
    {
        BtnLoginToggle.Content = loginEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnLoginToggle.Background = loginEnabled ? palette.Accent : palette.ButtonBg;
        BtnLoginToggle.Foreground = loginEnabled ? Brushes.White : palette.Foreground;
    }

    private void OnLoginToggleClick(object sender, RoutedEventArgs e)
    {
        loginEnabled = toggleLogin();
        RefreshLoginToggleVisual();
    }

    private void OnSaveLoginClick(object sender, RoutedEventArgs e)
    {
        saveLoginCredentials(LoginUserBox.Text.Trim(), LoginPasswordBox.Password);
        LoginPasswordBox.Clear();
        BtnSaveLogin.Content = "已保存";
    }

    private void OnSyncToggleClick(object sender, RoutedEventArgs e)
    {
        syncEnabled = toggleSync();
        RefreshSyncToggleVisual();
    }

    private void OnSyncKeyChanged(object sender, RoutedEventArgs e) => setSyncKey(SyncKeyBox.Password);

    private void OnSyncUserChanged(object sender, TextChangedEventArgs e) => setSyncUsername(SyncUserBox.Text);

    private void OnSyncAddrChanged(object sender, TextChangedEventArgs e) => setSyncAddresses(SyncAddrBox.Text);

    // CEO 平台地址：输入即保存（与同步字段同口径），打开时再校验 scheme
    private void OnCeoUrlChanged(object sender, TextChangedEventArgs e) => setCeoPlatformUrl(CeoUrlBox.Text);

    private void OnOpenCeoClick(object sender, RoutedEventArgs e)
    {
        var url = CeoPlatformHelper.Normalize(CeoUrlBox.Text);
        if (!CeoPlatformHelper.IsValidHttpUrl(url))
        {
            MessageBox.Show(Strings.GsCeoInvalid, Strings.GsCeoTitle,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        setCeoPlatformUrl(url);
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception)
        {
            MessageBox.Show(Strings.GsCeoOpenFailed, Strings.GsCeoTitle,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnSyncNowClick(object sender, RoutedEventArgs e)
    {
        BtnSyncNow.IsEnabled = false;
        try { SyncStatusText.Text = await syncNow(); }
        finally { BtnSyncNow.IsEnabled = true; }
    }

    private void ApplyTheme()
    {
        WindowChromeHelper.Apply(this, palette);
        Background = palette.DrawerBg;
        foreach (var card in new[] { CardTheme, CardLanguage, CardAutoApprove, CardTaskBoard, CardSound, CardLogin, CardSync, CardProxyCheck, CardDownload, CardCredentials, CardCeo, CardUpdate })
            card.Background = palette.CardBg;
        foreach (var title in new[] { LblTheme, LblLanguage, LblAutoApprove, LblTaskBoard, LblSound, LblLogin, LblSync, LblSyncKey, LblSyncUser, LblSyncAddr, LblProxyCheck, LblDownload, LblCredentials, LblCeo, LblCeoAddr, LblUpdate, TxtL0Title, TxtL1Title, TxtL2Title, TxtL3Title, TxtL4Title })
            title.Foreground = palette.Foreground;
        foreach (var sub in new[] { SubTheme, SubLanguage, SubAutoApprove, SubTaskBoard, SubSound, SubLogin, SubSync, SubProxyCheck, ProxyCheckSummary, SubDownload, SubCredentials, SubCeo, SubUpdate, TxtL0Desc, TxtL1Desc, TxtL2Desc, TxtL3Desc, TxtL4Desc })
            sub.Foreground = palette.MutedText;
        foreach (var btn in new[] { BtnThemeToggle, BtnResetDir, BtnPickDir, BtnCredentials, BtnCheckUpdate, BtnLocalUpdate, BtnSyncNow, BtnProxyCheck, BtnOpenCeo })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        RefreshLanguageButtonsVisual();
        RefreshTaskBoardToggleVisual();
        RefreshSoundToggleVisual();
        RefreshSyncToggleVisual();
        if (hasUpdate)
        {
            BtnCheckUpdate.Background = palette.Accent;
            BtnCheckUpdate.Foreground = Brushes.White;
        }
        BtnClose.Background = palette.Accent;
    }

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        isDarkTheme = toggleTheme();
        palette = ThemePalette.For(isDarkTheme);
        ApplyTheme();
        RefreshDynamicText(CurrentSelectedLevel());
    }

    private void OnLangSystemClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.System);
    private void OnLangZhClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.Zh);
    private void OnLangEnClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.En);

    private void SwitchLanguage(string chosen)
    {
        if (chosen == currentLanguagePref) return;
        currentLanguagePref = LanguageHelper.Normalize(setLanguage(chosen));
        ApplyLanguage();
        RefreshDynamicText(CurrentSelectedLevel());
    }

    private void RefreshOrchestrationVisual()
    {
        BtnOrchestrationToggle.Content = orchestrationEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnOrchestrationToggle.Background = orchestrationEnabled ? palette.Accent : palette.ButtonBg;
        BtnOrchestrationToggle.Foreground = orchestrationEnabled ? Brushes.White : palette.Foreground;
        OrchestrationStatusText.Text = string.IsNullOrEmpty(orchestrationStatus) ? Strings.OrchStatusOff : orchestrationStatus;
    }

    private void OnOrchestrationToggleClick(object sender, RoutedEventArgs e)
    {
        orchestrationEnabled = toggleOrchestration();
        orchestrationStatus = orchestrationEnabled ? Strings.OrchStatusWaiting : Strings.OrchStatusOff;
        RefreshOrchestrationVisual();
    }

    private void OnOrchestrationPortClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse((OrchestrationPortBox.Text ?? "").Trim(), out var port) || port < 1024 || port > 65535)
        {
            OrchestrationStatusText.Text = Strings.GsOrchPortInvalid;
            return;
        }
        orchestrationPort = setOrchestrationPort(port);
        OrchestrationPortBox.Text = orchestrationPort.ToString();
        OrchestrationStatusText.Text = Strings.F(nameof(Strings.OrchPortAppliedFmt), orchestrationPort);
    }

    private void OnOrchestrationTokenClick(object sender, RoutedEventArgs e)
    {
        OrchestrationStatusText.Text = copyOrchestrationToken();
    }

    private void OnTaskBoardToggleClick(object sender, RoutedEventArgs e)
    {
        taskBoardEnabled = toggleTaskBoard();
        RefreshTaskBoardToggleVisual();
    }

    private void OnSoundToggleClick(object sender, RoutedEventArgs e)
    {
        completionSoundEnabled = toggleCompletionSound();
        RefreshSoundToggleVisual();
    }

    private int CurrentSelectedLevel()
    {
        if (RbLevel4.IsChecked == true) return AutoApproveHelper.LevelStrongReminder;
        if (RbLevel3.IsChecked == true) return AutoApproveHelper.LevelFullBackground;
        if (RbLevel2.IsChecked == true) return AutoApproveHelper.LevelMultiAccount;
        if (RbLevel1.IsChecked == true) return AutoApproveHelper.LevelForeground;
        return AutoApproveHelper.LevelOff;
    }

    private void OnLevelChecked(object sender, RoutedEventArgs e)
    {
        if (suppressLevelEvents) return;
        var chosen = CurrentSelectedLevel();
        var applied = setAutoApproveLevel(chosen);
        if (applied != chosen)
        {
            suppressLevelEvents = true;
            SelectLevelRadio(applied);
            suppressLevelEvents = false;
        }
        AutoApproveBadge.Text = applied == AutoApproveHelper.LevelOff
            ? Strings.GsAutoApproveOff
            : $"L{applied} · {Strings.AutoApproveLevelShortName(applied)}";
        AutoApproveBadge.Foreground = applied > AutoApproveHelper.LevelOff ? palette.Accent : palette.MutedText;
    }

    private void OnPickDirClick(object sender, RoutedEventArgs e)
    {
        currentDownloadDir = pickDownloadDir() ?? "";
        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnResetDirClick(object sender, RoutedEventArgs e)
    {
        currentDownloadDir = resetDownloadDir() ?? "";
        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnCredentialsClick(object sender, RoutedEventArgs e)
    {
        Close();
        openCredentials();
    }

    private void OnLocalUpdateClick(object sender, RoutedEventArgs e) => installLocalUpdate();

    private void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        Close();
        checkUpdate();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ---------- 全局代理检测 ----------

    private static readonly Brush ProxyOkBrush = new SolidColorBrush(Color.FromRgb(0x4C, 0xC3, 0x7A));
    private static readonly Brush ProxyFailBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x6C, 0x6C));
    private const int ProxyCheckConcurrency = 5;

    private async void OnProxyCheckClick(object sender, RoutedEventArgs e)
    {
        if (proxyChecking) return;
        var accounts = getAccounts();
        proxyChecking = true;
        BtnProxyCheck.IsEnabled = false;
        var rows = accounts.Select(account => new ProxyCheckRowData
        {
            AccountName = account.Name,
            Mode = account.ProxyMode,
        }).ToList();
        activeProxyRows = rows;
        proxyCheckDone = 0;
        proxyCheckTotal = accounts.Count * 2;
        RenderProxyResults();
        RefreshProxySummary();
        using var gate = new SemaphoreSlim(ProxyCheckConcurrency);
        var jobs = new List<Task>();
        for (var index = 0; index < accounts.Count; index++)
        {
            var account = accounts[index];
            var row = rows[index];
            var (home, outside) = ProxyResolver.Slots(account);
            jobs.Add(ProbeOneAsync(gate, home, result => row.Home = result));
            jobs.Add(ProbeOneAsync(gate, outside, result => row.Outside = result));
        }
        try { await Task.WhenAll(jobs); }
        catch (OperationCanceledException) { /* 窗口已关闭 */ }
        if (!lifetime.IsCancellationRequested)
        {
            ProxyCheckCache.Rows = rows;
            ProxyCheckCache.CheckedAt = DateTimeOffset.Now;
            activeProxyRows = null;
            proxyChecking = false;
            BtnProxyCheck.IsEnabled = true;
            RenderProxyResults();
            RefreshProxySummary();
        }
    }

    private async Task ProbeOneAsync(SemaphoreSlim gate, string address, Action<ProxyHealthResult> apply)
    {
        await gate.WaitAsync(lifetime.Token);
        try
        {
            var result = await ProxyHealthProbe.ProbeAsync(address, lifetime.Token);
            apply(result);
        }
        finally
        {
            gate.Release();
            Interlocked.Increment(ref proxyCheckDone);
            if (!lifetime.IsCancellationRequested)
            {
                RenderProxyResults();
                RefreshProxySummary();
            }
        }
    }

    private void RefreshProxySummary()
    {
        if (proxyChecking)
        {
            ProxyCheckSummary.Text = Strings.F(nameof(Strings.GsProxyCheckProgressFmt), proxyCheckDone, proxyCheckTotal);
            return;
        }
        var rows = activeProxyRows ?? ProxyCheckCache.Rows;
        if (rows == null)
        {
            ProxyCheckSummary.Text = "";
            return;
        }
        var configured = 0;
        var usable = 0;
        foreach (var row in rows)
        {
            foreach (var result in new[] { row.Home, row.Outside })
            {
                if (result == null || result.Status == ProxyHealthStatus.NotConfigured) continue;
                configured++;
                if (result.Status == ProxyHealthStatus.Ok) usable++;
            }
        }
        var text = Strings.F(nameof(Strings.GsProxyCheckSummaryFmt), usable, configured);
        if (ProxyCheckCache.CheckedAt is { } at)
            text += " · " + Strings.F(nameof(Strings.GsProxyCheckLastFmt), at.ToLocalTime().ToString("HH:mm"));
        ProxyCheckSummary.Text = text;
    }

    private void RenderProxyResults()
    {
        ProxyCheckPanel.Children.Clear();
        var rows = activeProxyRows ?? ProxyCheckCache.Rows;
        if (rows == null || rows.Count == 0) return;

        var header = CreateProxyRowGrid();
        AddProxyCell(header, 0, Strings.GsProxyCheckColAccount, palette.MutedText, bold: true);
        AddProxyCell(header, 1, Strings.GsProxyCheckColHome, palette.MutedText, bold: true);
        AddProxyCell(header, 2, Strings.GsProxyCheckColOutside, palette.MutedText, bold: true);
        AddProxyCell(header, 3, Strings.GsProxyCheckColEffective, palette.MutedText, bold: true);
        ProxyCheckPanel.Children.Add(header);

        foreach (var row in rows)
        {
            var grid = CreateProxyRowGrid();
            AddProxyCell(grid, 0, row.AccountName, palette.Foreground, bold: false);
            AddProxyCell(grid, 1, ProxyCellText(row.Home), ProxyCellBrush(row.Home), bold: false);
            AddProxyCell(grid, 2, ProxyCellText(row.Outside), ProxyCellBrush(row.Outside), bold: false);
            var effective = ProxyHealthProbe.EffectiveSource(row.Mode, row.Home, row.Outside);
            AddProxyCell(grid, 3, effective switch
            {
                ProxySource.Home => Strings.GsProxyCheckColHome,
                ProxySource.Outside => Strings.GsProxyCheckColOutside,
                _ => Strings.GsProxyEffectiveDirect,
            }, palette.Foreground, bold: false);
            ProxyCheckPanel.Children.Add(grid);
        }
    }

    private static Grid CreateProxyRowGrid()
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        return grid;
    }

    private static void AddProxyCell(Grid grid, int column, string text, Brush brush, bool bold)
    {
        var block = new TextBlock
        {
            Text = text,
            Foreground = brush,
            FontSize = 11.5,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 6, 0),
        };
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }

    private Brush ProxyCellBrush(ProxyHealthResult? result) => result?.Status switch
    {
        ProxyHealthStatus.Ok => ProxyOkBrush,
        ProxyHealthStatus.Failed => ProxyFailBrush,
        _ => palette.MutedText,
    };

    private string ProxyCellText(ProxyHealthResult? result)
    {
        if (result == null) return Strings.GsProxyCheckPending;
        return result.Status switch
        {
            ProxyHealthStatus.NotConfigured => Strings.GsProxyCheckNotConfigured,
            ProxyHealthStatus.Ok => ProxyOkText(result),
            _ => "✗ " + ProxyFailureText(result),
        };
    }

    private static string ProxyOkText(ProxyHealthResult result)
    {
        var text = Strings.F(nameof(Strings.GsProxyCheckOkFmt), result.LatencyMs);
        if (result.Ip.Length > 0) text += " · " + result.Ip;
        if (result.Location.Length > 0) text += " · " + result.Location;
        return text;
    }

    private static string ProxyFailureText(ProxyHealthResult result) => result.Failure switch
    {
        ProxyHealthFailure.Timeout => Strings.GsProxyFailTimeout,
        ProxyHealthFailure.AuthFailed => Strings.GsProxyFailAuth,
        ProxyHealthFailure.InvalidAddress => Strings.GsProxyFailInvalid,
        ProxyHealthFailure.HttpError => Strings.F(nameof(Strings.GsProxyFailHttpFmt), result.HttpStatusCode),
        ProxyHealthFailure.Unreachable => Strings.GsProxyFailUnreachable,
        _ => Strings.GsProxyFailUnknown,
    };
}

/// <summary>一行账号的代理检测结果（检测中 Home/Outside 为 null 表示待检测）。</summary>
internal sealed class ProxyCheckRowData
{
    public string AccountName { get; set; } = "";
    public ProxyMode Mode { get; set; } = ProxyMode.Auto;
    public ProxyHealthResult? Home { get; set; }
    public ProxyHealthResult? Outside { get; set; }
}

/// <summary>全局代理检测的最近一次完整结果（进程内保留，设置窗重开不丢；下一次检测覆盖）。</summary>
internal static class ProxyCheckCache
{
    public static List<ProxyCheckRowData>? Rows { get; set; }
    public static DateTimeOffset? CheckedAt { get; set; }
}
