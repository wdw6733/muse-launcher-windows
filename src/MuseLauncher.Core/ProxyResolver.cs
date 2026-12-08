using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace MuseLauncher.Core;

/// <summary>双地址代理的选择模式：自动（家里优先）/ 只用家里 / 只用外面。</summary>
public enum ProxyMode
{
    Auto,
    Home,
    Outside,
}

/// <summary>本次实际生效的代理来源。</summary>
public enum ProxySource
{
    None,
    Home,
    Outside,
}

/// <summary>解析结果：生效地址（空 = 跟随系统网络）与来源。</summary>
public readonly record struct ResolvedProxy(string Address, ProxySource Source);

/// <summary>
/// 双地址代理解析。Auto 模式先探测家里代理可达性（与配置窗测活相同的桥接 + HTTPS
/// 路径，约 1.5 秒超时），通则用家里，不通自动落到外面；启动、打开账号、网络变化时重新解析。
/// </summary>
public static class ProxyResolver
{
    public static readonly TimeSpan AutoProbeTimeout = TimeSpan.FromMilliseconds(1500);
    // 家里可达性按主机缓存：不在家时每次切号都白等 1.5 秒探测超时，缓存后直接落外面。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Reachable, DateTimeOffset At)> HomeProbeCache = new();
    private static readonly TimeSpan HomeProbeCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly Uri ProbeUri = new("https://www.gstatic.com/generate_204");

    /// <summary>
    /// 地址是否属于「家里」：环回或私有/本地地址段（10/8、172.16–31、192.168/16、
    /// 链路本地与 IPv6 ULA）。域名与公网 IP 一律算外面；无法解析的地址也算外面。
    /// </summary>
    public static bool IsHomeAddress(string? address)
    {
        ProxyConfiguration? configuration;
        try { configuration = ProxyConfiguration.Parse(address); }
        catch (FormatException) { return false; }
        if (configuration == null) return false;
        if (!IPAddress.TryParse(configuration.Host, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        var bytes = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254);
        }
        // IPv6 ULA fc00::/7 与链路本地 fe80::/10 视为本地。
        return (bytes[0] & 0xFE) == 0xFC || (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80);
    }

    /// <summary>旧版单代理迁移：按 host 归类到家里或外面槽位。</summary>
    public static (string Home, string Outside) ClassifyLegacy(string? legacy)
    {
        var value = (legacy ?? "").Trim();
        if (value.Length == 0) return ("", "");
        return IsHomeAddress(value) ? (value, "") : ("", value);
    }

    /// <summary>账号的家里/外面槽位；双地址都为空时回落旧单代理字段并归类。</summary>
    public static (string Home, string Outside) Slots(Account account)
    {
        var home = account.ProxyHome.Trim();
        var outside = account.ProxyOutside.Trim();
        if (home.Length == 0 && outside.Length == 0)
            return ClassifyLegacy(account.Proxy);
        return (home, outside);
    }

    /// <summary>不做网络探测的静态选择；Auto 时按家里优先猜测（家里为空则外面）。</summary>
    public static ResolvedProxy ResolveStatic(Account account)
    {
        var (home, outside) = Slots(account);
        return account.ProxyMode switch
        {
            ProxyMode.Home => Pick(home, ProxySource.Home, outside, ProxySource.Outside),
            ProxyMode.Outside => Pick(outside, ProxySource.Outside, home, ProxySource.Home),
            _ => Pick(home, ProxySource.Home, outside, ProxySource.Outside),
        };
    }

    /// <summary>
    /// 完整解析：Home/Outside 模式直接选定；Auto 先探测家里代理，
    /// 可达用家里，不可达（或地址无效且外面已配置）落到外面。
    /// </summary>
    public static async Task<ResolvedProxy> ResolveAsync(Account account,
        CancellationToken cancellationToken = default,
        Func<ProxyConfiguration, CancellationToken, Task<bool>>? probe = null)
    {
        if (account.ProxyMode != ProxyMode.Auto) return ResolveStatic(account);
        var (home, outside) = Slots(account);
        if (home.Length == 0) return Pick(outside, ProxySource.Outside, "", ProxySource.None);
        ProxyConfiguration? configuration;
        try { configuration = ProxyConfiguration.Parse(home); }
        catch (FormatException)
        {
            // 家里地址写错时让外面顶上；外面未配置则原样返回，交给会话创建报格式错误。
            return outside.Length > 0
                ? new ResolvedProxy(outside, ProxySource.Outside)
                : new ResolvedProxy(home, ProxySource.Home);
        }
        if (configuration == null) return Pick(outside, ProxySource.Outside, "", ProxySource.None);
        bool reachable;
        if (probe == null
            && HomeProbeCache.TryGetValue(configuration.Host, out var cached)
            && DateTimeOffset.UtcNow - cached.At < HomeProbeCacheTtl)
        {
            reachable = cached.Reachable;
        }
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AutoProbeTimeout);
            try
            {
                reachable = await (probe ?? ProbeViaBridgeAsync)(configuration, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { reachable = false; }
            if (probe == null) HomeProbeCache[configuration.Host] = (reachable, DateTimeOffset.UtcNow);
        }
        return reachable
            ? new ResolvedProxy(home, ProxySource.Home)
            : Pick(outside, ProxySource.Outside, "", ProxySource.None);
    }

    /// <summary>默认探测：经本机桥接发一次 HTTPS 请求，与配置窗「测活」同一路径。</summary>
    public static async Task<bool> ProbeViaBridgeAsync(ProxyConfiguration configuration, CancellationToken cancellationToken)
    {
        await using var bridge = await LoopbackProxyBridge.StartAsync(configuration, cancellationToken).ConfigureAwait(false);
        using var handler = new HttpClientHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(bridge.Address)
            {
                Credentials = new NetworkCredential(bridge.Username, bridge.Password),
            },
            AllowAutoRedirect = false,
        };
        using var client = new HttpClient(handler);
        using var response = await client.GetAsync(ProbeUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        return response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent;
    }

    private static ResolvedProxy Pick(string primary, ProxySource primarySource, string fallback, ProxySource fallbackSource)
        => primary.Length > 0 ? new ResolvedProxy(primary, primarySource)
            : fallback.Length > 0 ? new ResolvedProxy(fallback, fallbackSource)
            : new ResolvedProxy("", ProxySource.None);
}
