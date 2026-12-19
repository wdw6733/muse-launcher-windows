using System.IO;
using System.Windows;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class UpdateDialogWindow : Window
{
    private readonly AppUpdateHelper.ReleaseInfo release;
    private readonly string? accountProxy;
    private readonly string downloadDir;
    private CancellationTokenSource? downloadCts;

    public UpdateDialogWindow(
        AppUpdateHelper.ReleaseInfo release,
        string currentVersion,
        string? accountProxy,
        string? customDownloadDir,
        ThemePalette palette)
    {
        this.release = release;
        this.accountProxy = accountProxy;
        downloadDir = !string.IsNullOrWhiteSpace(customDownloadDir) && Directory.Exists(customDownloadDir)
            ? customDownloadDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        InitializeComponent();
        Title = Strings.UpdateTitle;
        BtnClose.Content = Strings.UpdateBtnLater;
        BtnDownload.Content = Strings.UpdateBtnInstallNow;
        BtnOpenWeb.Content = Strings.UpdateBtnOpenWeb;
        ApplyTheme(palette);

        TitleLabel.Text = string.IsNullOrWhiteSpace(release.Title) ? Strings.F(nameof(Strings.UpdateTitleTagFmt), release.TagName) : release.Title;
        var sizeSuffix = release.AssetSizeBytes > 0 ? $" · {release.AssetSizeBytes / (1024.0 * 1024.0):F1} MB" : "";
        if (release.IsPatchAsset) sizeSuffix += " · " + Strings.UpdatePatchBadge;
        VersionLabel.Text = Strings.F(nameof(Strings.UpdateVersionLineFmt), AppUpdateHelper.NormalizeVersion(currentVersion), release.VersionName, sizeSuffix);
        NotesText.Text = string.IsNullOrWhiteSpace(release.Notes) ? Strings.UpdateDefaultNotes : release.Notes;
        if (string.IsNullOrWhiteSpace(release.AssetUrl))
            BtnDownload.Visibility = Visibility.Collapsed;

        Closed += (_, _) => downloadCts?.Cancel();
    }

    private void ApplyTheme(ThemePalette palette)
    {
        WindowChromeHelper.Apply(this, palette);
        Background = palette.DrawerBg;
        TitleLabel.Foreground = palette.Foreground;
        VersionLabel.Foreground = palette.MutedText;
        NotesCard.Background = palette.InputBg;
        NotesCard.BorderBrush = palette.BorderBrush;
        NotesText.Foreground = palette.Foreground;
        StatusText.Foreground = palette.MutedText;
        DownloadProgress.Foreground = palette.Accent;
        DownloadProgress.Background = palette.BorderBrush;
        BtnClose.Background = palette.ButtonBg;
        BtnClose.Foreground = palette.Foreground;
        BtnOpenWeb.Background = palette.ButtonBg;
        BtnOpenWeb.Foreground = palette.Foreground;
        BtnDownload.Background = palette.Accent;
    }

    private void OnOpenWebClick(object sender, RoutedEventArgs e)
    {
        App.TryOpenUrl(release.HtmlUrl);
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (downloadCts != null) return;

        downloadCts = new CancellationTokenSource();
        BtnDownload.IsEnabled = false;
        BtnClose.Content = Strings.UpdateBtnCancelDownload;
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgress.IsIndeterminate = true;
        StatusText.Text = Strings.UpdateConnecting;

        var progress = new Progress<(long Downloaded, long Total)>(p =>
        {
            if (p.Total > 0)
            {
                DownloadProgress.IsIndeterminate = false;
                DownloadProgress.Value = Math.Clamp(p.Downloaded * 100.0 / p.Total, 0, 100);
                StatusText.Text = Strings.F(nameof(Strings.UpdateProgressRatioFmt), p.Downloaded / (1024.0 * 1024.0), p.Total / (1024.0 * 1024.0));
            }
            else
            {
                DownloadProgress.IsIndeterminate = true;
                StatusText.Text = Strings.F(nameof(Strings.UpdateProgressBytesFmt), p.Downloaded / (1024.0 * 1024.0));
            }
        });

        try
        {
            var target = release;
            UpdateApplier.PreparedUpdate prepared;
            try
            {
                prepared = await DownloadAndPrepareAsync(target, progress);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && release.HasFallback)
            {
                // 增量包不适用（base 版本变了 / 清单无效 / 下载损坏）时，自动改用同 Release 的全量包。
                Log.I("Update", "patch path failed, falling back to full: " + ex.GetType().Name);
                StatusText.Text = Strings.UpdatePatchFallback;
                DownloadProgress.IsIndeterminate = true;
                DownloadProgress.Value = 0;
                target = release.AsFallback();
                prepared = await DownloadAndPrepareAsync(target, progress);
            }
            if (downloadCts.IsCancellationRequested)
            {
                StatusText.Text = Strings.UpdateCancelled;
                BtnDownload.IsEnabled = true;
                BtnClose.Content = Strings.UpdateBtnLater;
                return;
            }
            StatusText.Text = Strings.UpdateRestarting;
            await Task.Delay(900);
            UpdateApplier.Launch(prepared);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Strings.UpdateCancelled;
            BtnDownload.IsEnabled = true;
            BtnClose.Content = Strings.UpdateBtnLater;
        }
        catch (Exception ex)
        {
            StatusText.Text = Strings.UpdateApplyFailedPrefix + ex.Message;
            BtnDownload.IsEnabled = true;
            BtnClose.Content = Strings.BtnClose;
        }
        finally
        {
            downloadCts?.Dispose();
            downloadCts = null;
        }
    }

    /// <summary>下载 → 解压准备；增量包会在这里校验清单里的目标版本。</summary>
    private async Task<UpdateApplier.PreparedUpdate> DownloadAndPrepareAsync(
        AppUpdateHelper.ReleaseInfo asset,
        IProgress<(long Downloaded, long Total)> progress)
    {
        var path = await UpdateService.DownloadAssetAsync(asset, downloadDir, accountProxy, progress, downloadCts!.Token);
        DownloadProgress.IsIndeterminate = true;
        StatusText.Text = Strings.UpdateExtracting;
        return await Task.Run(() => UpdateApplier.Prepare(path, asset.TagName), downloadCts.Token);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (downloadCts != null)
        {
            downloadCts.Cancel();
            return;
        }
        Close();
    }
}
