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
    private string backgroundImagePath = "";

    public bool Saved { get; private set; }
    public bool ProxyChanged { get; private set; }
    /// <summary>本次打开期间是否成功粘贴导入过 CK（已写入待恢复文件，关窗后由主窗重建会话消费）。</summary>
    public bool CookiesImported { get; private set; }

    public AccountConfigWindow(Account account, Action<Account> save, string? avatarDirectory = null, ThemePalette? palette = null,
        string? profileDirectory = null)
    {
        original = account.Clone();
        // 旧账号只有单代理时先按 host 归类填入双地址槽位，输入与保存比较都以归一化后为准。
        if (original.ProxyHome.Length == 0 && original.ProxyOutside.Length == 0)
        {
            var (legacyHome, legacyOutside) = ProxyResolver.ClassifyLegacy(original.Proxy);
            original.ProxyHome = legacyHome;
            original.ProxyOutside = legacyOutside;
        }
        accountId = account.Id;
        this.avatarDirectory = Path.GetFullPath(avatarDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher", "Avatars"));
        this.save = save;
        this.palette = palette ?? ThemePalette.Dark;
        this.profileDirectory = profileDirectory == null ? null : Path.GetFullPath(profileDirectory);
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height * 0.95;
        ApplyLanguage();
        ApplyTheme();

        AvatarInput.Text = account.Avatar;
        LoadAvatarImage(account.AvatarImage);
        LoadBackgroundImage(account.BackgroundImage);
        NameInput.Text = account.Name;
        ProxyHomeInput.Text = original.ProxyHome;
        ProxyOutsideInput.Text = original.ProxyOutside;
        ModeAutoRadio.IsChecked = original.ProxyMode == ProxyMode.Auto;
        ModeHomeRadio.IsChecked = original.ProxyMode == ProxyMode.Home;
        ModeOutsideRadio.IsChecked = original.ProxyMode == ProxyMode.Outside;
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
        LblBackground.Text = Strings.ConfigBackground;
        PickBackgroundBtn.Content = Strings.ConfigBackgroundPick;
        ClearBackgroundBtn.Content = Strings.ConfigBackgroundReset;
        HintBackground.Text = Strings.ConfigBackgroundHint;
        LblName.Text = Strings.ConfigName;
        LblProxy.Text = Strings.ConfigProxy;
        LblProxyHome.Text = Strings.ConfigProxyHome;
        LblProxyOutside.Text = Strings.ConfigProxyOutside;
        LblProxyMode.Text = Strings.ConfigProxyMode;
        ModeAutoRadio.Content = Strings.ConfigProxyModeAuto;
        ModeHomeRadio.Content = Strings.ConfigProxyModeHome;
        ModeOutsideRadio.Content = Strings.ConfigProxyModeOutside;
        DetectBtn.Content = Strings.ConfigProxyDetect;
        TestHomeBtn.Content = Strings.ConfigProxyTest;
        TestOutsideBtn.Content = Strings.ConfigProxyTest;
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
        WindowChromeHelper.Apply(this, palette);
        Background = palette.DrawerBg;
        TilePreview.Background = palette.TileBg;
        TileText.Foreground = palette.Accent;
        foreach (var label in new[] { LblAvatar, LblBackground, LblName, LblProxy, LblTags, LblCk })
            label.Foreground = palette.Foreground;
        foreach (var label in new[] { LblProxyHome, LblProxyOutside, LblProxyMode })
            label.Foreground = palette.SecondaryText;
        foreach (var radio in new[] { ModeAutoRadio, ModeHomeRadio, ModeOutsideRadio })
            radio.Foreground = palette.SecondaryText;
        foreach (var hint in new[] { HintAvatar, HintBackground, HintProxy1, HintProxy2, HintTags, TestStatus, HintCk, CkStatus })
            hint.Foreground = palette.MutedText;
        ForceProxyCheck.Foreground = palette.SecondaryText;

        foreach (var input in new[] { AvatarInput, NameInput, ProxyHomeInput, ProxyOutsideInput, TagsInput, CkInput })
        {
            input.Foreground = palette.Foreground;
            input.CaretBrush = palette.Foreground;
            input.Background = palette.InputBg;
            input.BorderBrush = palette.BorderBrush;
        }
        foreach (var btn in new[] { UploadAvatarBtn, ClearAvatarBtn, PickBackgroundBtn, ClearBackgroundBtn, DetectBtn, TestHomeBtn, TestOutsideBtn, ShortcutBtn, CancelBtn, ImportCkBtn })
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

    private void LoadBackgroundImage(string path)
    {
        backgroundImagePath = path ?? "";
        BackgroundPreview.Source = backgroundImagePath.Length > 0
            ? BackgroundStore.LoadImage(backgroundImagePath)
            : null;
        BackgroundPreview.Visibility = BackgroundPreview.Source == null
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnChooseBackgroundClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.ConfigBackgroundDialogTitle,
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
                if (new FileInfo(dialog.FileName).Length > 10 * 1024 * 1024)
                    throw new InvalidDataException(Strings.ConfigAvatarTooLarge);
                var previous = backgroundImagePath;
                LoadBackgroundImage(dialog.FileName);
                if (BackgroundPreview.Source == null)
                {
                    LoadBackgroundImage(previous);
                    TestStatus.Text = Strings.ConfigAvatarReadCorrupt;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                TestStatus.Text = Strings.F(nameof(Strings.ConfigAvatarReadFailedFmt), ex.Message);
            }
        }
    }

    private void OnResetBackgroundClick(object sender, RoutedEventArgs e) => LoadBackgroundImage("");

    /// <summary>保存时把新选的背景图导入托管目录（缩放转 JPEG），返回存入账号的引用；未改动时原样返回。</summary>
    private string StoreBackgroundImage(out string? createdPath)
    {
        createdPath = null;
        if (backgroundImagePath.Length == 0) return "";
        if (backgroundImagePath == original.BackgroundImage) return original.BackgroundImage;
        var fileName = BackgroundStore.ImportImage(accountId, backgroundImagePath);
        createdPath = BackgroundStore.ResolvePath(fileName);
        return fileName;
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
        string? createdBackground = null;
        try
        {
            var draft = original.Clone();
            var avatar = LimitText(AvatarInput.Text.Trim(), 2);
            draft.Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar;
            var name = LimitText(NameInput.Text.Trim(), 16);
            if (!string.IsNullOrEmpty(name)) draft.Name = name;
            draft.ProxyHome = ProxyHomeInput.Text.Trim();
            draft.ProxyOutside = ProxyOutsideInput.Text.Trim();
            draft.ProxyMode = ModeHomeRadio.IsChecked == true ? ProxyMode.Home
                : ModeOutsideRadio.IsChecked == true ? ProxyMode.Outside : ProxyMode.Auto;
            draft.ForceProxy = ForceProxyCheck.IsChecked == true;
            _ = ProxyConfiguration.Parse(draft.ProxyHome);
            _ = ProxyConfiguration.Parse(draft.ProxyOutside);
            if (draft.ForceProxy && ProxyResolver.ResolveStatic(draft).Address.Length == 0)
                throw new FormatException(Strings.ConfigProxyForceRequiresAddr);
            // 旧单代理字段同步为镜像值（家里优先），供旧版本与凭证归档读取。
            draft.Proxy = draft.ProxyHome.Length > 0 ? draft.ProxyHome : draft.ProxyOutside;
            draft.Tags = TagsInput.Text.Split(',', '，').Select(t => LimitText(t.Trim(), 8))
                .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            // 账密与用户名中的 country/session 同样属于生效配置，不能只比较网关地址。
            ProxyChanged = draft.ProxyHome != original.ProxyHome || draft.ProxyOutside != original.ProxyOutside
                || draft.ProxyMode != original.ProxyMode || draft.ForceProxy != original.ForceProxy;
            draft.AvatarImage = StoreAvatarImage(out createdAvatar);
            draft.BackgroundImage = StoreBackgroundImage(out createdBackground);
            save(draft);

            Saved = true;
            // 旧头像仍可能被账号备份引用，保留以支持恢复。
            createdAvatar = null;
            createdBackground = null;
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
            if (createdBackground != null)
            {
                try { File.Delete(createdBackground); }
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

    private async void OnTestHomeClick(object sender, RoutedEventArgs e) => await TestProxyAsync(ProxyHomeInput, TestHomeBtn);

    private async void OnTestOutsideClick(object sender, RoutedEventArgs e) => await TestProxyAsync(ProxyOutsideInput, TestOutsideBtn);

    private async Task TestProxyAsync(System.Windows.Controls.TextBox input, System.Windows.Controls.Button button)
    {
        if (testing) return;
        testing = true;
        button.IsEnabled = false;
        TestStatus.Text = Strings.ConfigProxyTesting;
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TestTimeout);
        try
        {
            var proxy = ProxyConfiguration.Parse(input.Text.Trim())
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
            if (!lifetime.IsCancellationRequested) button.IsEnabled = true;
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
                ProxyHomeInput.Text = ProxyUtil.ProxyUrlForPort(port);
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
