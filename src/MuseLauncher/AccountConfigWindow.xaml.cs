using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>配置采用独立草稿，保存失败不会修改正在运行的账号。</summary>
public partial class AccountConfigWindow : Window
{
    private static readonly Uri TestUri = new("https://www.gstatic.com/generate_204");
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private readonly Account original;
    private readonly long accountId;
    private readonly string avatarDirectory;
    private readonly Action<Account> save;
    private readonly ThemePalette palette;
    private readonly string? profileDirectory;
    private readonly CancellationTokenSource lifetime = new();
    private bool testing;
    private bool detecting;
    private string avatarImagePath = "";

    public bool Saved { get; private set; }
    public bool ProxyChanged { get; private set; }
    /// <summary>本次打开期间是否成功粘贴导入过 CK（已写入待恢复文件，关窗后由主窗重建会话消费）。</summary>
    public bool CookiesImported { get; private set; }

    public AccountConfigWindow(Account account, Action<Account> save, string? avatarDirectory = null, ThemePalette? palette = null,
        string? profileDirectory = null)
    {
        original = account.Clone();
        accountId = account.Id;
        this.avatarDirectory = Path.GetFullPath(avatarDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher", "Avatars"));
        this.save = save;
        this.palette = palette ?? ThemePalette.Dark;
        this.profileDirectory = profileDirectory == null ? null : Path.GetFullPath(profileDirectory);
        InitializeComponent();
        ApplyLanguage();
        ApplyTheme();

        AvatarInput.Text = account.Avatar;
        LoadAvatarImage(account.AvatarImage);
        NameInput.Text = account.Name;
        ProxyInput.Text = account.Proxy;
        ForceProxyCheck.IsChecked = account.ForceProxy;
        TagsInput.Text = string.Join(", ", account.Tags);
        UpdateTile();
        Loaded += (_, _) => NameInput.Focus();
        Closed += (_, _) => lifetime.Cancel();
    }

    private void ApplyLanguage()
    {
        Title = Strings.ConfigTitle;
        LblAvatar.Text = Strings.ConfigAvatar;
        UploadAvatarBtn.Content = Strings.ConfigAvatarPick;
        ClearAvatarBtn.Content = Strings.ConfigAvatarReset;
        HintAvatar.Text = Strings.ConfigAvatarHint;
        LblName.Text = Strings.ConfigName;
        LblProxy.Text = Strings.ConfigProxy;
        DetectBtn.Content = Strings.ConfigProxyDetect;
        TestBtn.Content = Strings.ConfigProxyTest;
        ForceProxyCheck.Content = Strings.ConfigProxyForceCheck;
        HintProxy1.Text = Strings.ConfigProxyHint;
        HintProxy2.Text = Strings.ConfigProxyHint2;
        LblTags.Text = Strings.ConfigTags;
        HintTags.Text = Strings.ConfigTagsFullHint;
        LblCk.Text = Strings.ConfigCkLabel;
        HintCk.Text = Strings.ConfigCkHint;
        ImportCkBtn.Content = Strings.ConfigCkImportBtn;
        ShortcutBtn.Content = Strings.ConfigShortcutBtn;
        ShortcutBtn.ToolTip = Strings.ConfigShortcutTooltip;
        SaveBtn.Content = Strings.ConfigSave;
        CancelBtn.Content = Strings.BtnCancel;
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        TilePreview.Background = palette.TileBg;
        TileText.Foreground = palette.Accent;
        foreach (var label in new[] { LblAvatar, LblName, LblProxy, LblTags, LblCk })
            label.Foreground = palette.Foreground;
        foreach (var hint in new[] { HintAvatar, HintProxy1, HintProxy2, HintTags, TestStatus, HintCk, CkStatus })
            hint.Foreground = palette.MutedText;
        ForceProxyCheck.Foreground = palette.SecondaryText;

        foreach (var input in new[] { AvatarInput, NameInput, ProxyInput, TagsInput, CkInput })
        {
            input.Foreground = palette.Foreground;
            input.CaretBrush = palette.Foreground;
            input.Background = palette.InputBg;
            input.BorderBrush = palette.BorderBrush;
        }
        foreach (var btn in new[] { UploadAvatarBtn, ClearAvatarBtn, DetectBtn, TestBtn, ShortcutBtn, CancelBtn, ImportCkBtn })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        SaveBtn.Background = palette.Accent;
    }

    private static string LimitText(string text, int length)
    {
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        var elements = new List<string>();
        while (elements.Count < length && enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
        return string.Concat(elements);
    }

    private void LoadAvatarImage(string path)
    {
        avatarImagePath = path ?? "";
        AvatarImagePreview.Source = null;
        if (avatarImagePath.Length > 0)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 128;
                using var stream = File.OpenRead(avatarImagePath);
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                AvatarImagePreview.Source = image;
            }
            catch (Exception ex) when (ex is IOException or FileFormatException or UnauthorizedAccessException or NotSupportedException
                or InvalidOperationException or ArgumentException or FormatException or OutOfMemoryException)
            {
                // 暂时不可读时保留路径，避免仅编辑名称就清掉原头像配置。
            }
        }
        AvatarImagePreview.Visibility = AvatarImagePreview.Source == null
            ? Visibility.Collapsed : Visibility.Visible;
        TileText.Visibility = AvatarImagePreview.Source == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTile()
    {
        if (TileText == null) return;
        var avatar = LimitText(AvatarInput.Text.Trim(), 2);
        var display = string.IsNullOrEmpty(avatar) ? "m" : avatar;
        TileText.Text = display;
        var count = new StringInfo(display).LengthInTextElements;
        var hasWide = display.Any(ch => ch > 0x2E7F || char.IsSurrogate(ch));
        TileText.FontSize = display == "m" ? 24 : count <= 1 ? (hasWide ? 20 : 22) : (hasWide ? 15 : 18);
    }

    private void OnAvatarChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateTile();

    private void OnChooseAvatarClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.ConfigAvatarDialogTitle,
            Filter = Strings.ConfigAvatarDialogFilter,
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                var extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
                if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
                    throw new InvalidDataException(Strings.ConfigAvatarInvalidType);
                if (new FileInfo(dialog.FileName).Length > 5 * 1024 * 1024)
                    throw new InvalidDataException(Strings.ConfigAvatarTooLarge);
                var previous = avatarImagePath;
                LoadAvatarImage(dialog.FileName);
                if (AvatarImagePreview.Source == null)
                {
                    LoadAvatarImage(previous);
                    TestStatus.Text = Strings.ConfigAvatarReadCorrupt;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                TestStatus.Text = Strings.F(nameof(Strings.ConfigAvatarReadFailedFmt), ex.Message);
            }
        }
    }

    private void OnResetAvatarClick(object sender, RoutedEventArgs e)
    {
        AvatarInput.Text = "m";
        LoadAvatarImage("");
    }

    private void OnCreateShortcutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var preview = original.Clone();
            var avatar = LimitText(AvatarInput.Text.Trim(), 2);
            preview.Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar;
            preview.AvatarImage = avatarImagePath;
            var name = LimitText(NameInput.Text.Trim(), 16);
            if (!string.IsNullOrEmpty(name)) preview.Name = name;

            var path = DesktopShortcutHelper.CreateAccountShortcut(preview, palette);
            TestStatus.Text = Strings.F(nameof(Strings.ConfigShortcutCreatedFmt), Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            TestStatus.Text = Strings.F(nameof(Strings.ConfigShortcutFailedFmt), ex.Message);
            Log.I("Shortcut", "create failed: " + ex.GetType().Name);
        }
    }

    private string StoreAvatarImage(out string? createdPath)
    {
        createdPath = null;
        if (avatarImagePath.Length == 0) return "";
        if (avatarImagePath == original.AvatarImage) return original.AvatarImage;
        var source = Path.GetFullPath(avatarImagePath);
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
            throw new InvalidDataException(Strings.ConfigAvatarInvalidType);
        var info = new FileInfo(source);
        if (!info.Exists || info.Length > 5 * 1024 * 1024)
            throw new InvalidDataException(Strings.ConfigAvatarMissingOrLarge);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        Directory.CreateDirectory(avatarDirectory);
        var destination = Path.Combine(avatarDirectory, accountId + "-" + hash + extension);
        if (!File.Exists(destination))
        {
            File.Copy(source, destination);
            createdPath = destination;
        }
        return destination;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string? createdAvatar = null;
        try
        {
            var draft = original.Clone();
            var avatar = LimitText(AvatarInput.Text.Trim(), 2);
            draft.Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar;
            var name = LimitText(NameInput.Text.Trim(), 16);
            if (!string.IsNullOrEmpty(name)) draft.Name = name;
            draft.Proxy = ProxyInput.Text.Trim();
            draft.ForceProxy = ForceProxyCheck.IsChecked == true;
            var configuration = ProxyConfiguration.Parse(draft.Proxy);
            if (draft.ForceProxy && configuration == null)
                throw new FormatException(Strings.ConfigProxyForceRequiresAddr);
            draft.Tags = TagsInput.Text.Split(',', '，').Select(t => LimitText(t.Trim(), 8))
                .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // 账密与用户名中的 country/session 同样属于生效配置，不能只比较网关地址。
            ProxyChanged = draft.Proxy != original.Proxy || draft.ForceProxy != original.ForceProxy;
            draft.AvatarImage = StoreAvatarImage(out createdAvatar);
            save(draft);

            Saved = true;
            // 旧头像仍可能被账号备份引用，保留以支持恢复。
            createdAvatar = null;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            TestStatus.Text = Strings.ConfigNotSavedPrefix + ex.Message;
        }
        finally
        {
            if (createdAvatar != null)
            {
                try { File.Delete(createdAvatar); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TestStatus.Text += Strings.ConfigAvatarCleanupWarn;
                }
            }
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>
    /// 粘贴 CK 导入：解析后只写入该账号 profile 目录的 DPAPI 待恢复文件，
    /// 关窗后主窗重建会话时由 RestoreMuseCookiesAsync 校验写入并验证登录态。
    /// CK 不落明文文件、不写日志；粘贴框无论成败都在处理后清空。
    /// </summary>
    private void OnImportCkClick(object sender, RoutedEventArgs e)
    {
        if (profileDirectory == null)
        {
            CkStatus.Text = Strings.ConfigCkNoProfile;
            return;
        }
        try
        {
            var cookies = CookieHeaderParser.Parse(CkInput.Text);
            var pending = new CredentialAccount
            {
                Name = original.Name,
                CookiesCaptured = true,
                Cookies = cookies,
            };
            // 已有未消费的待恢复文件时以本次粘贴为准（Write 用 CreateNew，不先删会失败）。
            if (PendingCredentials.Exists(profileDirectory)) PendingCredentials.Delete(profileDirectory);
            PendingCredentials.Write(profileDirectory, pending);
            CookiesImported = true;
            CkStatus.Text = Strings.F(nameof(Strings.ConfigCkImportedFmt), cookies.Count);
            Log.I("MuseCk", $"pasted cookies staged id={accountId} count={cookies.Count}");
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            // 解析器与归档校验的异常文案都是不含 Cookie 值的固定文案，可直接展示。
            CkStatus.Text = Strings.ConfigCkFailedPrefix + ex.Message;
            Log.I("MuseCk", "paste import rejected: " + ex.GetType().Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            CkStatus.Text = Strings.ConfigCkFailedGeneric;
            Log.I("MuseCk", "paste import failed: " + ex.GetType().Name);
        }
        finally
        {
            CkInput.Clear();
        }
    }

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (testing) return;
        testing = true;
        TestBtn.IsEnabled = false;
        TestStatus.Text = Strings.ConfigProxyTesting;
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TestTimeout);
        try
        {
            var proxy = ProxyConfiguration.Parse(ProxyInput.Text.Trim())
                ?? throw new FormatException(Strings.ConfigProxyEmpty);
            // 与浏览器走完全相同的桥接/认证路径，SOCKS 测活不再只检查 TCP 端口。
            await using var bridge = await LoopbackProxyBridge.StartAsync(proxy, timeout.Token);
            using var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = new WebProxy(bridge.Address)
                {
                    Credentials = new NetworkCredential(bridge.Username, bridge.Password),
                },
                AllowAutoRedirect = false,
            };
            using var client = new HttpClient(handler) { Timeout = TestTimeout };
            using var response = await client.GetAsync(TestUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            TestStatus.Text = response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent
                ? Strings.F(nameof(Strings.ConfigProxyOkMsFmt), started.ElapsedMilliseconds)
                : Strings.F(nameof(Strings.ConfigProxyHttpStatusFmt), (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested) TestStatus.Text = Strings.ConfigProxyTimeout;
        }
        catch (Exception ex)
        {
            // 不拼入原始地址，避免将用户输入的账密记入错误或日志。
            TestStatus.Text = ex is FormatException ? ex.Message
                : Strings.ConfigProxyReqFailed;
            Log.I("MuseProxy", "probe failed: " + ex.GetType().Name);
        }
        finally
        {
            testing = false;
            if (!lifetime.IsCancellationRequested) TestBtn.IsEnabled = true;
        }
    }

    private async void OnDetectClick(object sender, RoutedEventArgs e)
    {
        if (detecting) return;
        detecting = true;
        DetectBtn.IsEnabled = false;
        TestStatus.Text = Strings.ConfigProxyDetecting;
        try
        {
            var port = await Task.Run(ProxyUtil.ProbeLocalProxy, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (port > 0)
            {
                ProxyInput.Text = ProxyUtil.ProxyUrlForPort(port);
                TestStatus.Text = string.Format(Strings.ConfigProxyDetectFound, port);
            }
            else TestStatus.Text = Strings.ConfigProxyDetectNone;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested) TestStatus.Text = Strings.ConfigProxyDetectFailed;
            Log.I("MuseProxy", "port probe failed: " + ex.GetType().Name);
        }
        finally
        {
            detecting = false;
            if (!lifetime.IsCancellationRequested) DetectBtn.IsEnabled = true;
        }
    }
}
