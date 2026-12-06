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
    private readonly Func<string> pickDownloadDir;
    private readonly Func<string> resetDownloadDir;
    private readonly Action openCredentials;
    private readonly Action checkUpdate;
    private readonly Func<bool> toggleSync;
    private readonly Action<string> setSyncKey;
    private readonly Action<string> setSyncAddresses;
    private readonly Func<Task<string>> syncNow;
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
        Func<string> pickDownloadDir,
        Func<string> resetDownloadDir,
        Action openCredentials,
        Action checkUpdate,
        bool syncEnabled,
        string syncKey,
        string syncAddresses,
        string syncStatus,
        Func<bool> toggleSync,
        Action<string> setSyncKey,
        Action<string> setSyncAddresses,
        Func<Task<string>> syncNow)
    {
        this.isDarkTheme = isDarkTheme;
        currentLanguagePref = LanguageHelper.Normalize(languagePref);
        this.taskBoardEnabled = taskBoardEnabled;
        this.completionSoundEnabled = completionSoundEnabled;
        this.syncEnabled = syncEnabled;
        this.toggleSync = toggleSync;
        this.setSyncKey = setSyncKey;
        this.setSyncAddresses = setSyncAddresses;
        this.syncNow = syncNow;
        currentDownloadDir = downloadDir ?? "";
        this.toggleTheme = toggleTheme;
        this.setLanguage = setLanguage;
        this.setAutoApproveLevel = setAutoApproveLevel;
        this.toggleTaskBoard = toggleTaskBoard;
        this.toggleCompletionSound = toggleCompletionSound;
        this.pickDownloadDir = pickDownloadDir;
        this.resetDownloadDir = resetDownloadDir;
        this.openCredentials = openCredentials;
        this.checkUpdate = checkUpdate;
        this.hasUpdate = hasUpdate;
        this.currentVersion = currentVersion;
        palette = ThemePalette.For(isDarkTheme);

        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;
        SyncKeyBox.Password = syncKey ?? "";
        SyncAddrBox.Text = syncAddresses ?? "";
        SyncStatusText.Text = syncStatus ?? "";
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

        LblTaskBoard.Text = Strings.GsTaskBoardTitle;
        SubTaskBoard.Text = Strings.GsTaskBoardSub;

        LblSound.Text = Strings.GsSoundTitle;
        SubSound.Text = Strings.GsSoundSub;

        LblSync.Text = Strings.GsSyncTitle;
        SubSync.Text = Strings.GsSyncSub;
        LblSyncKey.Text = Strings.GsSyncKey;
        LblSyncAddr.Text = Strings.GsSyncAddr;
        BtnSyncNow.Content = Strings.GsSyncNow;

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
        RefreshSyncToggleVisual();

        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;

        SubUpdate.Text = hasUpdate
            ? Strings.F(nameof(Strings.GsUpdateSubHasUpdateFmt), currentVersion)
            : Strings.F(nameof(Strings.GsUpdateSubCurrentFmt), currentVersion);
        BtnCheckUpdate.Content = hasUpdate ? Strings.GsUpdateBtnView : Strings.GsUpdateBtnCheck;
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

    private void OnSyncToggleClick(object sender, RoutedEventArgs e)
    {
        syncEnabled = toggleSync();
        RefreshSyncToggleVisual();
    }

    private void OnSyncKeyChanged(object sender, RoutedEventArgs e) => setSyncKey(SyncKeyBox.Password);

    private void OnSyncAddrChanged(object sender, TextChangedEventArgs e) => setSyncAddresses(SyncAddrBox.Text);

    private async void OnSyncNowClick(object sender, RoutedEventArgs e)
    {
        BtnSyncNow.IsEnabled = false;
        try { SyncStatusText.Text = await syncNow(); }
        finally { BtnSyncNow.IsEnabled = true; }
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        foreach (var card in new[] { CardTheme, CardLanguage, CardAutoApprove, CardTaskBoard, CardSound, CardSync, CardDownload, CardCredentials, CardUpdate })
            card.Background = palette.CardBg;
        foreach (var title in new[] { LblTheme, LblLanguage, LblAutoApprove, LblTaskBoard, LblSound, LblSync, LblSyncKey, LblSyncAddr, LblDownload, LblCredentials, LblUpdate, TxtL0Title, TxtL1Title, TxtL2Title, TxtL3Title })
            title.Foreground = palette.Foreground;
        foreach (var sub in new[] { SubTheme, SubLanguage, SubAutoApprove, SubTaskBoard, SubSound, SubSync, SubDownload, SubCredentials, SubUpdate, TxtL0Desc, TxtL1Desc, TxtL2Desc, TxtL3Desc })
            sub.Foreground = palette.MutedText;
        foreach (var btn in new[] { BtnThemeToggle, BtnResetDir, BtnPickDir, BtnCredentials, BtnCheckUpdate, BtnSyncNow })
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

    private void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        Close();
        checkUpdate();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
