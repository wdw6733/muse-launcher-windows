using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace MuseLauncher;

/// <summary>
/// NAS 同步传输（普通 HTTP PUT/GET，WebDAV 风格）。
/// 基地址按配置顺序逐个尝试，第一个能连通的即为本轮端点（用户可在设置里填同一台 NAS 的多个入口）。
/// Basic Auth：用户名取同步设置（AccountsStore.GetSyncUsername，未填回退 muse），密码 = 同步口令。
/// </summary>
internal sealed class SyncHttpClient : IDisposable
{
    private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(8);
    private readonly HttpClient http;
    private readonly IReadOnlyList<string> bases;

    public SyncHttpClient(IReadOnlyList<string> baseAddresses, string username, string passphrase)
    {
        bases = baseAddresses
            .Select(address => (address ?? "").Trim().TrimEnd('/'))
            .Where(address => address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                              || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .ToList();
        http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + passphrase));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
    }

    /// <summary>本轮选定的端点（GET 成功或返回 404 的第一个基地址）。</summary>
    public string? ActiveBase { get; private set; }

    /// <summary>解析设置里的基地址串（逗号/分号/空白分隔）。</summary>
    public static IReadOnlyList<string> ParseAddresses(string? raw)
        => (raw ?? "")
            .Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();

    /// <summary>GET 一个文件。返回 null = 所有端点都报 404（远端尚无此文件）。全部不可达抛 HttpRequestException。</summary>
    public async Task<byte[]?> GetAsync(string path)
    {
        Exception? lastError = null;
        foreach (var baseAddress in bases)
        {
            try
            {
                using var cts = new CancellationTokenSource(PerRequestTimeout);
                using var response = await http.GetAsync(baseAddress + path, cts.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    ActiveBase ??= baseAddress;
                    return null;
                }
                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    throw new HttpRequestException("NAS 认证失败（同步口令不正确）");
                response.EnsureSuccessStatusCode();
                ActiveBase = baseAddress;
                return await response.Content.ReadAsByteArrayAsync();
            }
            catch (HttpRequestException) { throw; }
            catch (Exception ex) when (ex is TaskCanceledException or IOException or System.Net.Sockets.SocketException)
            {
                lastError = ex;
            }
        }
        throw new HttpRequestException("NAS 不可达（所有同步地址都连不上）", lastError);
    }

    /// <summary>PUT 一个文件到本轮端点（未选定端点时用第一个基地址）。</summary>
    public async Task PutAsync(string path, byte[] bytes)
    {
        var baseAddress = ActiveBase ?? bases.FirstOrDefault()
            ?? throw new HttpRequestException("未配置同步地址");
        using var cts = new CancellationTokenSource(PerRequestTimeout);
        using var content = new ByteArrayContent(bytes);
        using var response = await http.PutAsync(baseAddress + path, content, cts.Token);
        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            throw new HttpRequestException("NAS 认证失败（同步口令不正确）");
        response.EnsureSuccessStatusCode();
        ActiveBase = baseAddress;
    }

    /// <summary>DELETE 一个文件（远端头像清理用）。404 视为已不存在、同样成功；认证失败抛 HttpRequestException。</summary>
    public async Task DeleteAsync(string path)
    {
        var baseAddress = ActiveBase ?? bases.FirstOrDefault()
            ?? throw new HttpRequestException("未配置同步地址");
        using var cts = new CancellationTokenSource(PerRequestTimeout);
        using var response = await http.DeleteAsync(baseAddress + path, cts.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            throw new HttpRequestException("NAS 认证失败（同步口令不正确）");
        response.EnsureSuccessStatusCode();
        ActiveBase = baseAddress;
    }

    public void Dispose() => http.Dispose();
}
