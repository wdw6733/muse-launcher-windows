using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>每账号独立的浏览器和本机代理桥接。初始化不导航，由调用方注册事件后开始加载。</summary>
public sealed class AccountWebHost : IAsyncDisposable
{
    public const string StartUrl = "https://muse.ai/";
    public const string AuthCookieName = "hatch_sess";
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(15);
    private static readonly ConcurrentDictionary<string, Task> PendingProfileExits =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly TaskCompletionSource<bool> browserExited =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string profileDirectory;
    private CoreWebView2Environment? environment;
    private LoopbackProxyBridge? proxyBridge;
    private Task? disposeTask;
    private int? browserProcessId;
    private bool disposing;
    private bool failureReported;
    private bool isDarkTheme = true;
    private int autoApproveLevel;
    private bool taskBoardEnabled;
    private bool completionSoundEnabled = true;
    private int syncedAutoApproveLevel = -1;
    private bool? syncedProbeEnabled;
    private bool backgroundEnabled;
    private bool? syncedBackgroundEnabled;
    private bool scrollRescueSynced;
    private bool backgroundVisualActive;
    private bool? syncedThemeCookieDark;
    private int activeDownloads;

    public long AccountId { get; }
    public WebView2 Control { get; }
    public bool Loaded { get; private set; }
    public bool Errored { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool HasNavigated { get; private set; }
    public long? LoadStartAt { get; private set; }
    public string CurrentUrl { get; private set; } = "";
    public bool IsNavigating { get; private set; }
    public bool IsSuspended { get; private set; }
    public long LastActiveAt { get; private set; } = Environment.TickCount64;
    public bool IsBusyInBackground => activeDownloads > 0 || (!disposing && Control.CoreWebView2?.IsDocumentPlayingAudio == true);
    public bool IsDisposed => disposing;

    public CoreWebView2 Core
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposing, this);
            return Control.CoreWebView2 ?? throw new InvalidOperationException("浏览器尚未初始化");
        }
    }

    public event Action<AccountWebHost>? NavigationStarting;
    public event Action<AccountWebHost, bool, string?>? NavigationCompleted;
    public event Action<AccountWebHost>? RendererFailed;
    public event Action<AccountWebHost, string>? CurrentUrlChanged;
    public event Action<AccountWebHost, string>? TaskEventReceived;
    public event Action<AccountWebHost, bool, string>? DownloadFinished;

    internal AccountWebHost(long accountId, string profileDirectory, WebView2 control)
    {
        AccountId = accountId;
        this.profileDirectory = profileDirectory;
        Control = control;
    }

    public static string ProfilesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "Profiles");

    public static string ProfileDir(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        return Path.Combine(ProfilesRoot, "acct_" + id);
    }

    public static async Task<AccountWebHost> CreateAsync(
        long accountId,
        BrowserSessionConfiguration configuration,
        Action<WebView2> attachControl,
        CancellationToken cancellationToken = default,
        bool isDarkTheme = true,
        string? downloadDirectory = null,
        int autoApproveLevel = 0,
        bool taskBoardEnabled = false,
        bool completionSoundEnabled = true,
        bool hasBackground = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var proxy = ProxyConfiguration.Parse(configuration.Proxy);
        if (configuration.ForceProxy && proxy == null)
            throw new FormatException("启用代理绕过控制时必须填写有效代理，不能回退为系统网络");

        var profile = Path.GetFullPath(configuration.ProfileDirectory ?? ProfileDir(accountId));
        if (PendingProfileExits.TryGetValue(profile, out var pendingExit))
        {
            try { await pendingExit.WaitAsync(ExitTimeout, cancellationToken); }
            catch (TimeoutException)
            {
                throw new IOException("旧浏览器仍在使用该账号目录。请稍后重试，或关闭其他使用此目录的启动器。");
            }
            PendingProfileExits.TryRemove(profile, out _);
        }

        var control = new WebView2
        {
            DefaultBackgroundColor = ThemePalette.For(isDarkTheme).WebViewBgColor,
            Visibility = Visibility.Hidden,
        };
        var host = new AccountWebHost(accountId, profile, control)
        {
            isDarkTheme = isDarkTheme,
            autoApproveLevel = AutoApproveHelper.ClampLevel(autoApproveLevel),
            taskBoardEnabled = taskBoardEnabled,
            completionSoundEnabled = completionSoundEnabled,
            backgroundEnabled = hasBackground,
        };
        try
        {
            if (proxy != null)
                host.proxyBridge = await LoopbackProxyBridge.StartAsync(proxy, cancellationToken);

            var arguments = new List<string>();
            if (host.proxyBridge != null)
                arguments.Add("--proxy-server=" + host.proxyBridge.Address.GetLeftPart(UriPartial.Authority));
            if (configuration.ForceProxy)
                arguments.Add("--proxy-bypass-list=<-loopback>");

            var options = new CoreWebView2EnvironmentOptions(string.Join(" ", arguments))
            {
                ExclusiveUserDataFolderAccess = true,
                Language = LanguageHelper.ToBrowserLocaleTag(Strings.CurrentPreference),
            };
            host.environment = await CoreWebView2Environment.CreateAsync(null, profile, options);
            host.environment.BrowserProcessExited += host.OnBrowserProcessExited;
            cancellationToken.ThrowIfCancellationRequested();

            attachControl(control);
            // WebView2 的初始化不能真正取消；始终等待结束后清理，避免同一目录的初始化重叠。
            await control.EnsureCoreWebView2Async(host.environment);
            host.browserProcessId = (int)control.CoreWebView2.BrowserProcessId;
            cancellationToken.ThrowIfCancellationRequested();
            host.AttachEvents();
            host.ApplyDownloadDirectory(downloadDirectory);
            await host.ApplyThemeAsync(isDarkTheme, syncDom: false);
            Log.I("MuseWebview", $"created id={accountId} proxy={(proxy == null ? "system" : proxy.DisplayAddress)}");
            return host;
        }
        catch
        {
            if (host.browserProcessId == null && control.CoreWebView2 != null)
            {
                try { host.browserProcessId = (int)control.CoreWebView2.BrowserProcessId; } catch { }
            }
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 给某个 WebView2 core 接本机代理桥的 Basic 认证应答。主页面与额度隐藏探针页都要接：
    /// 预载账号的主页面从未导航、环境里没有缓存的代理凭证，探针页不接就会 nav-failed。
    /// </summary>
    private void AttachProxyAuth(CoreWebView2 core)
    {
        core.BasicAuthenticationRequested += (_, e) =>
        {
            if (disposing || proxyBridge == null) return;
            // 只给本机桥接完整 origin 的固定 realm 提供随机本地凭证，绝不向 WebView2 提交上游密码。
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var challenge)
                || challenge.Scheme != proxyBridge.Address.Scheme
                || !string.Equals(challenge.Host, proxyBridge.Address.Host, StringComparison.OrdinalIgnoreCase)
                || challenge.Port != proxyBridge.Address.Port
                || !string.Equals(e.Challenge.Trim(),
                    "Basic realm=\"" + LoopbackProxyBridge.AuthenticationRealm + "\"", StringComparison.OrdinalIgnoreCase))
                return;

            e.Response.UserName = proxyBridge.Username;
            e.Response.Password = proxyBridge.Password;
        };
    }

    private void AttachEvents()
    {
        var core = Core;
        AttachProxyAuth(core);
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (disposing) return;
            // 只记 scheme+host，不记完整链接（附件链接带签名参数）
            Log.I("MuseWebview", $"new window id={AccountId} uri={SafeUriLabel(e.Uri)}");
            if (e.Uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
            {
                // blob 下载：留在本页触发 DownloadStarting 接管落盘
                core.Navigate(e.Uri);
                return;
            }
            if (!IsWebUri(e.Uri)) return;
            // 聊天附件下载链接：启动器自己下载落盘+弹提示，丢给系统浏览器会「点了没反应」
            if (MuseUrlHelper.IsFileDownloadUri(e.Uri)) { _ = DownloadUrlAsync(e.Uri); return; }
            // Muse 与第三方登录页在应用内打开；普通外部链接用系统默认浏览器打开，避免离开对话回不来
            if (MuseUrlHelper.IsInAppAuthHost(e.Uri)) core.Navigate(e.Uri);
            else App.TryOpenUrl(e.Uri);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (disposing) { e.Cancel = true; return; }
            if (!MuseUrlHelper.IsAllowedNavigationUri(e.Uri)) { e.Cancel = true; return; }
            // 主框架跳附件下载链接时拦截下载，避免离开对话页 / 点了没反应
            if (HasNavigated && MuseUrlHelper.IsFileDownloadUri(e.Uri)
                && !MuseUrlHelper.IsMusePage(e.Uri))
            {
                e.Cancel = true;
                Log.I("MuseWebview", $"nav download id={AccountId} uri={SafeUriLabel(e.Uri)}");
                _ = DownloadUrlAsync(e.Uri);
                return;
            }
            HasNavigated = true;
            IsNavigating = true;
            Errored = false;
            ErrorMessage = null;
            LoadStartAt = Environment.TickCount64;
            NavigationStarting?.Invoke(this);
        };
        core.SourceChanged += (_, _) =>
        {
            if (disposing) return;
            var url = core.Source ?? "";
            if (!string.Equals(CurrentUrl, url, StringComparison.Ordinal))
            {
                CurrentUrl = url;
                CurrentUrlChanged?.Invoke(this, url);
            }
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (disposing || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
            IsNavigating = false;
            var url = core.Source ?? "";
            if (!string.Equals(CurrentUrl, url, StringComparison.Ordinal))
            {
                CurrentUrl = url;
                CurrentUrlChanged?.Invoke(this, url);
            }
            var success = e.IsSuccess && e.HttpStatusCode < 400;
            Errored = !success;
            Loaded |= success;
            ErrorMessage = success ? null : e.IsSuccess
                ? "HTTP " + e.HttpStatusCode + Strings.WebErrAuthHint
                : DescribeError(e.WebErrorStatus);
            if (LoadStartAt is long started)
            {
                Log.I("MusePerf", $"load end id={AccountId} cost={Environment.TickCount64 - started}ms errored={!success}");
                LoadStartAt = null;
            }
            if (success && MuseUrlHelper.IsMusePage(url))
            {
                syncedAutoApproveLevel = -1;
                syncedProbeEnabled = null;
                syncedBackgroundEnabled = null;
                scrollRescueSynced = false;
                _ = syncedThemeCookieDark == isDarkTheme
                    ? SyncThemeDomOnlyAsync(isDarkTheme)
                    : ApplyThemeAsync(isDarkTheme, syncDom: true);
                if (autoApproveLevel > AutoApproveHelper.LevelOff) _ = ApplyAutoApproveLevelAsync(autoApproveLevel);
                if (ProbeEnabled) _ = ApplyTaskBoardAsync(taskBoardEnabled);
                _ = ApplyBackgroundAsync();
                _ = ApplyScrollRescueAsync();
            }
            NavigationCompleted?.Invoke(this, success, ErrorMessage);
        };
        core.WebMessageReceived += (_, e) =>
        {
            if (disposing || !ProbeEnabled) return;
            if (!MuseUrlHelper.IsMusePage(e.Source)) return;
            string raw;
            try { raw = e.TryGetWebMessageAsString(); }
            catch { raw = e.WebMessageAsJson; }
            if (!string.IsNullOrWhiteSpace(raw))
                TaskEventReceived?.Invoke(this, raw);
        };
        core.PermissionRequested += (_, e) =>
        {
            if (disposing) return;
            if (e.PermissionKind is CoreWebView2PermissionKind.Microphone
                or CoreWebView2PermissionKind.Camera
                or CoreWebView2PermissionKind.ClipboardRead
                && MuseUrlHelper.IsTrustedWebPermissionOrigin(e.Uri))
            {
                e.State = CoreWebView2PermissionState.Allow;
            }
        };
        core.DownloadStarting += (_, e) =>
        {
            if (disposing || e.DownloadOperation == null) return;
            // 接管下载落盘：不依赖 WebView2 默认下载 UI（同名/第二个文件时
            // 默认对话框可能不出现导致下不了）。同名自动加 (1)(2) 后缀。
            try
            {
                var dir = core.Profile.DefaultDownloadFolderPath;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                Directory.CreateDirectory(dir);
                var name = Path.GetFileName(e.ResultFilePath);
                if (string.IsNullOrWhiteSpace(name)) name = "download";
                foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
                var stem = Path.GetFileNameWithoutExtension(name);
                var ext = Path.GetExtension(name);
                var target = Path.Combine(dir, name);
                for (var i = 1; File.Exists(target); i++)
                    target = Path.Combine(dir, $"{stem} ({i}){ext}");
                e.ResultFilePath = target;
                e.Handled = true;
                Log.I("MuseWebview", $"download id={AccountId} file={Path.GetFileName(target)}");
            }
            catch (Exception ex)
            {
                Log.I("MuseWebview", $"download handle failed id={AccountId} type={ex.GetType().Name}");
            }
            Interlocked.Increment(ref activeDownloads);
            var op = e.DownloadOperation;
            void OnStateChanged(object? s, object args)
            {
                if (op.State != CoreWebView2DownloadState.InProgress)
                {
                    op.StateChanged -= OnStateChanged;
                    Interlocked.Decrement(ref activeDownloads);
                    var ok = op.State == CoreWebView2DownloadState.Completed;
                    Log.I("MuseWebview", $"download {(ok ? "done" : "failed")} id={AccountId} file={Path.GetFileName(op.ResultFilePath)} state={op.State}");
                    DownloadFinished?.Invoke(this, ok, op.ResultFilePath ?? "");
                }
            }
            op.StateChanged += OnStateChanged;
            // 小文件可能在订阅前已完成，补查一次避免计数泄漏/无提示
            if (op.State != CoreWebView2DownloadState.InProgress) OnStateChanged(op, EventArgs.Empty);
        };
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                or CoreWebView2ProcessFailedKind.FrameRenderProcessExited)
            {
                Log.I("MuseWebview", $"process failed id={AccountId} kind={e.ProcessFailedKind}");
                ReportFailure();
            }
        };
        core.Settings.AreDefaultContextMenusEnabled = true;
    }

    private static string SafeUriLabel(string uri)
        => Uri.TryCreate(uri, UriKind.Absolute, out var u) ? u.Scheme + "://" + u.Host : "(invalid)";

    private string UniqueDownloadPath(string fileName)
    {
        var dir = Core.Profile.DefaultDownloadFolderPath;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(dir);
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(name)) name = "download";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var target = Path.Combine(dir, name);
        for (var i = 1; File.Exists(target); i++)
            target = Path.Combine(dir, $"{stem} ({i}){ext}");
        return target;
    }

    /// <summary>用当前账号的 Cookie 直接下载附件链接落盘，完成后走 DownloadFinished 弹提示。</summary>
    private async Task DownloadUrlAsync(string url)
    {
        Interlocked.Increment(ref activeDownloads);
        var target = "";
        try
        {
            var cookies = new CookieContainer();
            foreach (var c in await Core.CookieManager.GetCookiesAsync(url))
            {
                try { cookies.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain)); }
                catch { /* 单个 Cookie 域不匹配不影响下载 */ }
            }
            // 必须走与页面相同的账号代理：直连附件 CDN 在国内常被墙/重置，
            // 表现为第一个偶尔能下、后面的点了没反应。代理桥只绑本机回环。
            var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
            if (proxyBridge != null)
            {
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(proxyBridge.Address)
                {
                    Credentials = new NetworkCredential(proxyBridge.Username, proxyBridge.Password),
                };
            }
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode)
                Log.I("MuseWebview", $"download http {(int)resp.StatusCode} id={AccountId}");
            resp.EnsureSuccessStatusCode();
            var fileName = resp.Content.Headers.ContentDisposition?.FileNameStar
                ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                ?? Uri.UnescapeDataString(Path.GetFileName(new Uri(url).AbsolutePath));
            // CreateNew 原子占名：连续下载同名附件时自动 (1)(2)，不互相覆盖
            FileStream? fs = null;
            for (var i = 0; fs == null; i++)
            {
                target = UniqueDownloadPath(i == 0 ? fileName
                    : $"{Path.GetFileNameWithoutExtension(fileName)} ({i}){Path.GetExtension(fileName)}");
                try { fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
                catch (IOException) when (i < 99) { /* 名字被并发下载占了，换下一个 */ }
            }
            await using (fs)
                await resp.Content.CopyToAsync(fs);
            Log.I("MuseWebview", $"download done id={AccountId} file={Path.GetFileName(target)} via=http");
            DownloadFinished?.Invoke(this, true, target);
        }
        catch (Exception ex)
        {
            Log.I("MuseWebview", $"download failed id={AccountId} via=http type={ex.GetType().Name}");
            DownloadFinished?.Invoke(this, false, target);
        }
        finally
        {
            Interlocked.Decrement(ref activeDownloads);
        }
    }

    private void ReportFailure()
    {
        if (disposing || failureReported) return;
        failureReported = true;
        // 不在 WebView2 的同步回调中销毁控件或创建新窗口。
        Control.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!disposing) RendererFailed?.Invoke(this);
        }));
    }

    private void OnBrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
    {
        if (browserProcessId is int expected && e.BrowserProcessId != expected) return;
        browserExited.TrySetResult(true);
        if (environment != null) environment.BrowserProcessExited -= OnBrowserProcessExited;
        if (!disposing) ReportFailure();
    }

    private static bool IsWebUri(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static string DescribeError(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => Strings.WebErrCertMismatch,
        CoreWebView2WebErrorStatus.CertificateExpired => Strings.WebErrCertExpired,
        CoreWebView2WebErrorStatus.CertificateIsInvalid => Strings.WebErrCertInvalid,
        CoreWebView2WebErrorStatus.ServerUnreachable => Strings.WebErrHostUnreachable,
        CoreWebView2WebErrorStatus.Timeout => Strings.WebErrTimeout,
        CoreWebView2WebErrorStatus.ConnectionAborted => Strings.WebErrAborted,
        CoreWebView2WebErrorStatus.ConnectionReset => Strings.WebErrReset,
        CoreWebView2WebErrorStatus.CannotConnect => Strings.WebErrCannotConnect,
        CoreWebView2WebErrorStatus.HostNameNotResolved => Strings.WebErrDnsFailed,
        CoreWebView2WebErrorStatus.ValidProxyAuthenticationRequired => Strings.WebErrProxyAuth,
        CoreWebView2WebErrorStatus.ValidAuthenticationCredentialsRequired => Strings.WebErrSiteAuth,
        _ => status.ToString(),
    };

    public void SetVisible(bool visible)
    {
        if (disposing) return;
        if (visible)
        {
            ResumeIfSuspended();
            LastActiveAt = Environment.TickCount64;
        }
        else
        {
            LastActiveAt = Environment.TickCount64;
        }
        Control.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    public void TouchActivity() => LastActiveAt = Environment.TickCount64;

    public void ApplyDownloadDirectory(string? directory)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                Control.CoreWebView2.Profile.DefaultDownloadFolderPath = directory;
        }
        catch (Exception ex)
        {
            Log.I("MuseWebview", $"set download dir failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task ApplyThemeAsync(bool dark, bool syncDom = true)
    {
        isDarkTheme = dark;
        if (disposing || Control.CoreWebView2 == null) return;
        try
        {
            Control.DefaultBackgroundColor = backgroundVisualActive
                ? System.Drawing.Color.Transparent
                : ThemePalette.For(dark).WebViewBgColor;
            var core = Control.CoreWebView2;
            core.Profile.PreferredColorScheme = dark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;

            var existing = await core.CookieManager.GetCookiesAsync("https://muse.ai/");
            string? currentVal = null;
            foreach (var c in existing)
            {
                if (string.Equals(c.Name, ThemeHelper.ThemeCookieName, StringComparison.Ordinal))
                {
                    currentVal = c.Value;
                    if (!string.Equals(c.Domain, ThemeHelper.ThemeCookieDomain, StringComparison.OrdinalIgnoreCase))
                        core.CookieManager.DeleteCookie(c);
                }
            }
            var newVal = ThemeHelper.BuildUpdatedThemeCookieValue(currentVal, dark);
            var cookie = core.CookieManager.CreateCookie(ThemeHelper.ThemeCookieName, newVal, ThemeHelper.ThemeCookieDomain, "/");
            cookie.IsSecure = true;
            cookie.SameSite = CoreWebView2CookieSameSiteKind.Lax;
            cookie.Expires = DateTime.UtcNow.AddYears(1);
            core.CookieManager.AddOrUpdateCookie(cookie);
            syncedThemeCookieDark = dark;

            if (syncDom && !IsSuspended && MuseUrlHelper.IsMusePage(core.Source))
                await core.ExecuteScriptAsync(ThemeHelper.BuildDomThemeSyncScript(dark));
        }
        catch (Exception ex)
        {
            Log.I("MuseTheme", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    private async Task SyncThemeDomOnlyAsync(bool dark)
    {
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return;
        var core = Control.CoreWebView2;
        if (!MuseUrlHelper.IsMusePage(core.Source)) return;
        try
        {
            await core.ExecuteScriptAsync(ThemeHelper.BuildDomThemeSyncScript(dark));
        }
        catch (Exception ex)
        {
            Log.I("MuseTheme", $"dom sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task ApplyAutoApproveLevelAsync(int level)
    {
        autoApproveLevel = AutoApproveHelper.ClampLevel(level);
        if (disposing || Control.CoreWebView2 == null) return;
        if (autoApproveLevel >= AutoApproveHelper.LevelMultiAccount && IsSuspended)
            ResumeIfSuspended();
        if (IsSuspended) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        if (syncedAutoApproveLevel == autoApproveLevel) return;
        if (syncedAutoApproveLevel == -1 && autoApproveLevel == AutoApproveHelper.LevelOff)
        {
            syncedAutoApproveLevel = AutoApproveHelper.LevelOff;
            return;
        }
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(AutoApproveHelper.BuildSyncScript(autoApproveLevel));
            syncedAutoApproveLevel = autoApproveLevel;
        }
        catch (Exception ex)
        {
            Log.I("MuseAutoApprove", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task ApplyTaskBoardAsync(bool enabled)
    {
        taskBoardEnabled = enabled;
        await SyncProbeAsync();
    }

    public async Task ApplyCompletionSoundAsync(bool enabled)
    {
        completionSoundEnabled = enabled;
        await SyncProbeAsync();
    }

    /// <summary>探针脚本的实际开关：任务面板与完成铃声共用同一套 completed 事件，任一开启即注入。</summary>
    public bool ProbeEnabled => taskBoardEnabled || completionSoundEnabled;

    private async Task SyncProbeAsync()
    {
        var enabled = ProbeEnabled;
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        if (syncedProbeEnabled == enabled) return;
        if (syncedProbeEnabled == null && !enabled)
        {
            syncedProbeEnabled = false;
            return;
        }
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(TaskProbeHelper.BuildSyncScript(enabled));
            syncedProbeEnabled = enabled;
        }
        catch (Exception ex)
        {
            Log.I("MuseTaskBoard", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    /// <summary>把本账号的背景图开关同步到页面：开启时注入透明背景样式，控件下方的宿主背景层透出。</summary>
    public async Task ApplyBackgroundAsync()
    {
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        if (syncedBackgroundEnabled == backgroundEnabled) return;
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(BackgroundHelper.BuildSyncScript(backgroundEnabled));
            syncedBackgroundEnabled = backgroundEnabled;
        }
        catch (Exception ex)
        {
            Log.I("MuseBackground", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public void SetBackgroundEnabled(bool enabled)
    {
        backgroundEnabled = enabled;
        _ = ApplyBackgroundAsync();
    }

    /// <summary>
    /// 面板滚动救援（常开、无开关）：抽屉式面板被 Radix 滚动锁在事件层吃掉滚轮/手势，
    /// 注入脚本打标弹层后按滚轮增量/手指位移直接驱动其滚动容器的 scrollTop（见 PanelScrollRescue）。
    /// 脚本本身幂等，导航后新文档需重注，故 NavigationCompleted 里把 scrollRescueSynced 复位再同步。
    /// </summary>
    public async Task ApplyScrollRescueAsync()
    {
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        if (scrollRescueSynced) return;
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(PanelScrollRescue.BuildRescueScript());
            scrollRescueSynced = true;
        }
        catch (Exception ex)
        {
            Log.I("MuseScrollRescue", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    /// <summary>控件底色透明开关：仅当前台账号且有背景图时透明，露出 WebContainer 下方的背景层。</summary>
    public void SetBackgroundVisual(bool active)
    {
        backgroundVisualActive = active;
        if (disposing) return;
        Control.DefaultBackgroundColor = active
            ? System.Drawing.Color.Transparent
            : ThemePalette.For(isDarkTheme).WebViewBgColor;
    }

    /// <summary>
    /// 检测页面里的待确认请求（侧边栏徽标用）。返回 null 表示本轮无法判定
    /// （未初始化 / 已挂起 / 不在 muse 页面 / 脚本异常），调用方应保留旧状态不清徽标。
    /// </summary>
    public async Task<IReadOnlyList<PendingRequest>?> DetectPendingRequestsAsync()
    {
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return null;
        if (!MuseUrlHelper.IsMusePage(CurrentUrl)) return null;
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(PendingRequestDetector.BuildDetectScript());
            return PendingRequestDetector.TryParseDetectResult(raw, out var requests) ? requests : null;
        }
        catch (Exception ex)
        {
            Log.I("MusePending", $"detect failed id={AccountId} type={ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// 在页面里点击某个待确认请求的选项（按检测时打的 DOM 标记 + 文本双重校验）。
    /// 返回 false 表示标记已失效（页面重渲染），调用方应重新检测刷新，不要盲点。
    /// </summary>
    public async Task<bool> ClickPendingOptionAsync(PendingRequest request, PendingRequestOption option)
    {
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return false;
        if (!MuseUrlHelper.IsMusePage(CurrentUrl)) return false;
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(
                PendingRequestDetector.BuildClickScript(request.Id, option.Id, option.Text));
            return PendingRequestDetector.ParseClickResult(raw);
        }
        catch (Exception ex)
        {
            Log.I("MusePending", $"click failed id={AccountId} type={ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>额度隐藏读取结果：Text 为用量区文案；失败时 Status/LastProbeState/Detail 只含分类信息，不含页面全文。</summary>
    public sealed record UsageFetchResult(string? Text, string Status, string? LastProbeState = null, string? Detail = null);

    /// <summary>
    /// 读取本账号的额度文案：在与本账号同一浏览器环境（同 profile / Cookie / 代理桥）里开一个
    /// 屏幕外不可见的 WebView2，打开 muse.ai 后按 UsageQuotaProbe 的步进脚本点开「设置 → 用量」，
    /// 回传用量区 innerText 供 UsageQuota 解析。全程不触碰用户可见页；失败返回分类状态，
    /// 调用方保留旧值不清占位。只能在 UI 线程调用（窗口与 WebView2 的线程亲和）。
    /// </summary>
    public async Task<UsageFetchResult> FetchUsageAsync(CancellationToken cancellationToken = default)
    {
        if (disposing || environment == null || Control.CoreWebView2 == null)
            return new UsageFetchResult(null, "host-unavailable");
        Window? window = null;
        WebView2? probe = null;
        string? lastState = null;
        string? lastDetail = null;
        try
        {
            probe = new WebView2 { DefaultBackgroundColor = ThemePalette.For(isDarkTheme).WebViewBgColor };
            window = new Window
            {
                Content = probe,
                Width = 1024,
                Height = 768,
                Left = -32000,
                Top = -32000,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            window.Show();
            await probe.EnsureCoreWebView2Async(environment);
            AttachProxyAuth(probe.CoreWebView2);
            cancellationToken.ThrowIfCancellationRequested();

            var navDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNavCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
            {
                if (!e.IsSuccess)
                    lastDetail = $"webError={e.WebErrorStatus} http={e.HttpStatusCode}";
                // 代理/Basic 认证挑战的那次导航先以 407/401 完成，WebView2 拿到凭证后
                // 自动重试并再报一次完成；不能把挑战那次当最终失败关掉探针页。
                if (!e.IsSuccess
                    && e.WebErrorStatus is CoreWebView2WebErrorStatus.ValidProxyAuthenticationRequired
                        or CoreWebView2WebErrorStatus.ValidAuthenticationCredentialsRequired)
                    return;
                navDone.TrySetResult(e.IsSuccess);
            }
            probe.CoreWebView2.NavigationCompleted += OnNavCompleted;
            bool navSuccess;
            try
            {
                probe.CoreWebView2.Navigate(StartUrl);
                navSuccess = await navDone.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (TimeoutException)
            {
                return new UsageFetchResult(null, "nav-timeout", lastState, lastDetail);
            }
            finally { probe.CoreWebView2.NavigationCompleted -= OnNavCompleted; }
            if (!navSuccess) return new UsageFetchResult(null, "nav-failed", lastState, lastDetail);

            var deadline = Environment.TickCount64 + UsageQuotaProbe.MaxWaitMs;
            while (Environment.TickCount64 < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (disposing) return new UsageFetchResult(null, "host-disposed", lastState, lastDetail);
                var raw = await probe.CoreWebView2.ExecuteScriptAsync(UsageQuotaProbe.BuildStepScript());
                if (UsageQuotaProbe.TryParseStepResult(raw, out var step))
                {
                    lastState = step.State.ToString();
                    lastDetail = step.Detail;
                    if (step.State == UsageProbeState.Ready)
                        return new UsageFetchResult(step.Text, "ready", lastState, lastDetail);
                }
                else
                {
                    lastState = UsageProbeState.Unknown.ToString();
                    lastDetail = "script-result-invalid";
                }
                await Task.Delay(UsageQuotaProbe.PollIntervalMs, cancellationToken);
            }
            return new UsageFetchResult(null, "timeout", lastState, lastDetail);
        }
        catch (OperationCanceledException)
        {
            return new UsageFetchResult(null, "cancelled", lastState, lastDetail);
        }
        catch (Exception ex)
        {
            return new UsageFetchResult(null, "exception", lastState, ex.GetType().Name);
        }
        finally
        {
            try { window?.Close(); } catch { }
            try { probe?.Dispose(); } catch { }
        }
    }

    public async Task<bool> TrySuspendAsync()
    {
        if (disposing || IsSuspended || IsBusyInBackground || Control.CoreWebView2 == null) return false;
        try
        {
            Control.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            var ok = await Control.CoreWebView2.TrySuspendAsync();
            if (ok)
            {
                IsSuspended = true;
                Log.I("MusePerf", $"suspended background id={AccountId}");
            }
            return ok;
        }
        catch (Exception ex)
        {
            Log.I("MusePerf", $"suspend failed id={AccountId} type={ex.GetType().Name}");
            return false;
        }
    }

    public void ResumeIfSuspended()
    {
        if (disposing || !IsSuspended || Control.CoreWebView2 == null) return;
        try
        {
            Control.CoreWebView2.Resume();
            Control.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            IsSuspended = false;
            Log.I("MusePerf", $"resumed id={AccountId}");
        }
        catch (Exception ex)
        {
            Log.I("MusePerf", $"resume failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public void Reload()
    {
        ResumeIfSuspended();
        Core.Reload();
    }

    public void Navigate(string url)
    {
        ResumeIfSuspended();
        Core.Navigate(url);
    }

    public bool CanGoBack => !disposing && Control.CoreWebView2?.CanGoBack == true;
    public void GoBack()
    {
        ResumeIfSuspended();
        Core.GoBack();
    }

    /// <summary>导出整个 profile 中尚有效的 muse.ai Cookie；不导航，也不记录 Cookie 内容。</summary>
    public async Task<List<CredentialCookie>> ExportMuseCookiesAsync()
    {
        try
        {
            var cookies = await Core.CookieManager.GetCookiesAsync(null);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            return cookies
                .Where(cookie => IsMuseCookieDomain(cookie.Domain))
                .Select(ToCredentialCookie)
                .Where(cookie => cookie.IsSession || cookie.ExpiresUnixSeconds > now)
                .ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            throw new InvalidDataException("Cookie 导出失败");
        }
    }

    /// <summary>
    /// 使用归档的同一套规则校验后写入 Cookie，并从整个 profile 回读核对；不触发导航。
    /// 新建 Cookie 默认为 session；仅持久 Cookie 设置 Expires，保留浏览器报告的域表示。
    /// </summary>
    public async Task<bool> RestoreMuseCookiesAsync(IReadOnlyList<CredentialCookie> cookies)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(cookies);
            var sources = cookies.ToList();
            CredentialArchive.Validate(new CredentialBundle
            {
                Accounts = new() { new CredentialAccount { CookiesCaptured = true, Cookies = sources } },
            });

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            sources = sources.Where(cookie => cookie.IsSession || cookie.ExpiresUnixSeconds > now).ToList();
            if (!sources.Any(cookie => string.Equals(cookie.Name, AuthCookieName, StringComparison.Ordinal)))
                return false;

            var manager = Core.CookieManager;
            var validated = new List<(CredentialCookie Source, CoreWebView2Cookie Cookie)>();
            foreach (var source in sources)
            {
                var cookie = manager.CreateCookie(source.Name, source.Value, source.Domain, source.Path);
                cookie.IsSecure = source.IsSecure;
                cookie.IsHttpOnly = source.IsHttpOnly;
                cookie.SameSite = ParseSameSite(source.SameSite);
                if (!source.IsSession)
                    cookie.Expires = DateTimeOffset.FromUnixTimeMilliseconds(
                        (long)Math.Round(source.ExpiresUnixSeconds!.Value * 1000d)).UtcDateTime;
                validated.Add((source, cookie));
            }

            foreach (var item in validated) manager.AddOrUpdateCookie(item.Cookie);
            var stored = await manager.GetCookiesAsync(null);
            foreach (var item in validated)
            {
                var actual = stored.FirstOrDefault(cookie => CookieIdentityEquals(cookie, item.Source));
                if (actual == null)
                {
                    // Cookie may expire between validation and the asynchronous readback.
                    if (!item.Source.IsSession && item.Source.ExpiresUnixSeconds
                        <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d) continue;
                    if (item.Source.Name == AuthCookieName) continue;
                    throw new InvalidDataException("Cookie 恢复校验失败");
                }
                if (!CookieAttributesEqual(actual, item.Source))
                    throw new InvalidDataException("Cookie 恢复校验失败");
            }

            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            return sources.Where(source => source.Name == AuthCookieName)
                .Any(source => stored.Any(cookie => CookieIdentityEquals(cookie, source)
                    && CookieAttributesEqual(cookie, source)
                    && (cookie.IsSession || ToCredentialCookie(cookie).ExpiresUnixSeconds > now)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // COM and validation exceptions can contain Cookie values; never retain an inner exception.
            throw new InvalidDataException("Cookie 恢复失败");
        }
    }

    public async Task<List<string>> GetMuseCookieNamesAsync()
    {
        var cookies = await Core.CookieManager.GetCookiesAsync("https://muse.ai/");
        return cookies.Select(c => c.Name).ToList();
    }

    private static CredentialCookie ToCredentialCookie(CoreWebView2Cookie cookie)
    {
        var session = cookie.IsSession;
        double? expiry = session
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(cookie.Expires, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds() / 1000d;
        return new CredentialCookie
        {
            Name = cookie.Name,
            Value = cookie.Value,
            Domain = cookie.Domain,
            Path = cookie.Path,
            IsSecure = cookie.IsSecure,
            IsHttpOnly = cookie.IsHttpOnly,
            IsSession = session,
            SameSite = cookie.SameSite.ToString(),
            ExpiresUnixSeconds = expiry,
        };
    }

    private static CoreWebView2CookieSameSiteKind ParseSameSite(string sameSite)
    {
        if (!Enum.TryParse<CoreWebView2CookieSameSiteKind>(sameSite, ignoreCase: false, out var parsed)
            || !Enum.IsDefined(parsed) || parsed.ToString() != sameSite)
            throw new InvalidDataException("Cookie 数据无效");
        return parsed;
    }

    private static bool CookieIdentityEquals(CoreWebView2Cookie actual, CredentialCookie expected)
        => string.Equals(actual.Name, expected.Name, StringComparison.Ordinal)
        && string.Equals(actual.Domain, expected.Domain, StringComparison.OrdinalIgnoreCase)
        && string.Equals(actual.Path, expected.Path, StringComparison.Ordinal);

    private static bool CookieAttributesEqual(CoreWebView2Cookie actual, CredentialCookie expected)
    {
        var actualExpiry = actual.IsSession
            ? (double?)null
            : new DateTimeOffset(DateTime.SpecifyKind(actual.Expires, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds() / 1000d;
        return actual.Value == expected.Value
            && actual.IsSecure == expected.IsSecure
            && actual.IsHttpOnly == expected.IsHttpOnly
            && actual.IsSession == expected.IsSession
            && actual.SameSite.ToString() == expected.SameSite
            && ((actualExpiry is null && expected.ExpiresUnixSeconds is null)
                || (actualExpiry is double actualSeconds && expected.ExpiresUnixSeconds is double expectedSeconds
                    && Math.Abs(actualSeconds - expectedSeconds) < 0.001));
    }

    private static bool IsMuseCookieDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return false;
        var value = domain.StartsWith('.') ? domain[1..] : domain;
        return value.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".muse.ai", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>诊断只输出 localStorage 键和 cookie 名，不记录 cookie 值。</summary>
    public Task<string> EvalAuthStateAsync() => Core.ExecuteScriptAsync(
        "(function(){try{return JSON.stringify({storageKeys:Object.keys(localStorage),"
        + "cookieNames:document.cookie.split(';').filter(Boolean).map(x=>x.trim().split('=')[0])})}"
        + "catch(e){return 'unavailable'}})()");

    public ValueTask DisposeAsync()
    {
        Control.Dispatcher.VerifyAccess();
        disposeTask ??= DisposeCoreAsync();
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        disposing = true;
        NavigationStarting = null;
        NavigationCompleted = null;
        RendererFailed = null;
        CurrentUrlChanged = null;
        TaskEventReceived = null;
        if (browserProcessId != null)
            PendingProfileExits[profileDirectory] = browserExited.Task;

        Exception? failure = null;
        try
        {
            if (Control.Parent is System.Windows.Controls.Panel panel) panel.Children.Remove(Control);
            Control.Dispose();
        }
        catch (Exception ex) { failure = ex; }
        try
        {
            if (proxyBridge != null) await proxyBridge.DisposeAsync();
        }
        catch (Exception ex) { failure ??= ex; }

        if (browserProcessId != null)
        {
            try
            {
                await browserExited.Task.WaitAsync(ExitTimeout);
                PendingProfileExits.TryRemove(profileDirectory, out _);
            }
            catch (TimeoutException)
            {
                // 旧浏览器进程迟迟不退会毒化协调器的清理闩锁，后续所有账号都建不了环境。
                // 强杀该账号自己的浏览器进程树后视为清理完成（profile 退出仍由 PendingProfileExits 守着）。
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(browserProcessId.Value);
                    proc.Kill(entireProcessTree: true);
                    await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    PendingProfileExits.TryRemove(profileDirectory, out _);
                    Log.I("MuseWebview", $"browser process force-killed id={AccountId}");
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    // 进程已不存在，清理完成
                    PendingProfileExits.TryRemove(profileDirectory, out _);
                }
                catch (TimeoutException)
                {
                    failure ??= new IOException("等待旧浏览器退出超时。账号数据未删除，请关闭其他使用此目录的窗口后重试。");
                }
            }
        }
        else if (environment != null)
        {
            environment.BrowserProcessExited -= OnBrowserProcessExited;
        }
        if (failure != null) throw failure;
    }
}
