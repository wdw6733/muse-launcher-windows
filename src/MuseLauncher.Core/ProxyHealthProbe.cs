using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace MuseLauncher.Core;

/// <summary>单个代理地址的一次检测结论。</summary>
public enum ProxyHealthStatus
{
    /// <summary>经该代理成功发出请求。</summary>
    Ok,
    /// <summary>检测失败（原因见 Failure）。</summary>
    Failed,
    /// <summary>地址为空，未配置，跳过检测。</summary>
    NotConfigured,
}

/// <summary>检测失败的粗分类，供界面映射成用户能看懂的短文案。</summary>
public enum ProxyHealthFailure
{
    None,
    Timeout,
    InvalidAddress,
    AuthFailed,
    HttpError,
    Unreachable,
}

/// <summary>
/// 一个代理地址的检测结果。Ok 且 Ip/Location 为空表示 trace 没拿到出口信息、
/// 是靠既有测活口径（generate_204）确认的可用。
/// </summary>
public sealed record ProxyHealthResult(
    ProxyHealthStatus Status,
    long LatencyMs,
    string Ip,
    string Location,
    ProxyHealthFailure Failure,
    int HttpStatusCode)
{
    public static ProxyHealthResult NotConfigured { get; } =
        new(ProxyHealthStatus.NotConfigured, 0, "", "", ProxyHealthFailure.None, 0);

    public static ProxyHealthResult Invalid { get; } =
        new(ProxyHealthStatus.Failed, 0, "", "", ProxyHealthFailure.InvalidAddress, 0);
}

/// <summary>
/// 全局代理检测的单地址探针：与配置窗「测活」走完全相同的本机桥接/认证路径，
/// 先经代理取 Cloudflare trace 解析出口 IP 与地区；trace 失败时回落到既有测活
/// 口径（gstatic generate_204）确认可用性（此时 IP/地区留空）。
/// </summary>
public static class ProxyHealthProbe
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);
    private static readonly Uri TraceUri = new("https://www.cloudflare.com/cdn-cgi/trace");
    private static readonly Uri FallbackUri = new("https://www.gstatic.com/generate_204");

    /// <summary>解析 Cloudflare trace 响应体（key=value 每行一个）；缺失字段返回空串。</summary>
    public static (string Ip, string Location) ParseTrace(string? body)
    {
        var ip = "";
        var location = "";
        if (string.IsNullOrEmpty(body)) return (ip, location);
        foreach (var rawLine in body.Split('\n'))
        {
            var line = rawLine.Trim();
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            var key = line[..separator];
            var value = line[(separator + 1)..];
            if (key == "ip") ip = value;
            else if (key == "loc") location = value;
        }
        return (ip, location);
    }

    /// <summary>
    /// 按 ProxyMode 与 auto 选择逻辑（与 ProxyResolver.ResolveAsync 一致）算当前会用哪个：
    /// 固定模式按配置槽位（空则落到另一槽）；Auto 时家里探通优先家里，
    /// 家里不通/未配则外面已配置就用外面，都没有返回 None（直连）。
    /// </summary>
    public static ProxySource EffectiveSource(ProxyMode mode, ProxyHealthResult? home, ProxyHealthResult? outside)
    {
        var homeConfigured = home is { Status: not ProxyHealthStatus.NotConfigured };
        var outsideConfigured = outside is { Status: not ProxyHealthStatus.NotConfigured };
        return mode switch
        {
            ProxyMode.Home => homeConfigured ? ProxySource.Home
                : outsideConfigured ? ProxySource.Outside : ProxySource.None,
            ProxyMode.Outside => outsideConfigured ? ProxySource.Outside
                : homeConfigured ? ProxySource.Home : ProxySource.None,
            _ => homeConfigured && home!.Status == ProxyHealthStatus.Ok ? ProxySource.Home
                : outsideConfigured ? ProxySource.Outside : ProxySource.None,
        };
    }

    /// <summary>检测一个代理地址；调用方取消（关窗等）时抛 OperationCanceledException。</summary>
    public static async Task<ProxyHealthResult> ProbeAsync(string? address, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address)) return ProxyHealthResult.NotConfigured;
        ProxyConfiguration? configuration;
        try { configuration = ProxyConfiguration.Parse(address); }
        catch (FormatException) { return ProxyHealthResult.Invalid; }
        if (configuration == null) return ProxyHealthResult.NotConfigured;

        var started = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DefaultTimeout);
        var lastStatusCode = 0;
        try
        {
            await using var bridge = await LoopbackProxyBridge.StartAsync(configuration, timeout.Token).ConfigureAwait(false);
            using var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = new WebProxy(bridge.Address)
                {
                    Credentials = new NetworkCredential(bridge.Username, bridge.Password),
                },
                AllowAutoRedirect = false,
            };
            using var client = new HttpClient(handler) { Timeout = DefaultTimeout + TimeSpan.FromSeconds(2) };

            // 1) Cloudflare trace：成功即拿到出口 IP/地区。
            try
            {
                using var response = await client.GetAsync(TraceUri, timeout.Token).ConfigureAwait(false);
                lastStatusCode = (int)response.StatusCode;
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    var (ip, location) = ParseTrace(body);
                    return new ProxyHealthResult(ProxyHealthStatus.Ok, started.ElapsedMilliseconds,
                        ip, location, ProxyHealthFailure.None, lastStatusCode);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException) { /* 落到既有口径兜底 */ }

            // 2) 既有测活口径兜底：通了算可用，IP/地区留空。
            try
            {
                using var response = await client.GetAsync(FallbackUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                lastStatusCode = (int)response.StatusCode;
                if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent)
                    return new ProxyHealthResult(ProxyHealthStatus.Ok, started.ElapsedMilliseconds,
                        "", "", ProxyHealthFailure.None, lastStatusCode);
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException) { /* 归入下方统一失败分类 */ }

            return FailureResult(started, lastStatusCode, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProxyHealthResult(ProxyHealthStatus.Failed, started.ElapsedMilliseconds,
                "", "", ProxyHealthFailure.Timeout, lastStatusCode);
        }
        catch (Exception ex)
        {
            return FailureResult(started, lastStatusCode, ex);
        }
    }

    private static ProxyHealthResult FailureResult(Stopwatch started, int lastStatusCode, Exception? error)
    {
        var failure = ProxyHealthFailure.Unreachable;
        if (lastStatusCode == 407) failure = ProxyHealthFailure.AuthFailed;
        else if (error != null && HasSocketFailure(error)) failure = ProxyHealthFailure.Unreachable;
        else if (lastStatusCode > 0) failure = ProxyHealthFailure.HttpError;
        return new ProxyHealthResult(ProxyHealthStatus.Failed, started.ElapsedMilliseconds,
            "", "", failure, lastStatusCode);
    }

    private static bool HasSocketFailure(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is SocketException) return true;
        }
        return false;
    }
}
