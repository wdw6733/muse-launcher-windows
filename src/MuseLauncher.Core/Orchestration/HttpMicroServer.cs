using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MuseLauncher.Core.Orchestration;

/// <summary>编排数据目录与文件布局（Ledger / 策略 / 密钥 / 令牌 / 日志）。</summary>
public sealed class OrchestrationPaths
{
    public OrchestrationPaths(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("root required", nameof(root));
        Root = root;
    }

    public string Root { get; }
    public string Ledger => Path.Combine(Root, "ledger.jsonl");
    public string Policy => Path.Combine(Root, "policy.json");
    public string Key => Path.Combine(Root, "pmo.key");
    public string Token => Path.Combine(Root, "pmo.token");
    public string LogFile => Path.Combine(Root, "orchestrator.log");

    public static OrchestrationPaths Default(string? dataDirectory = null)
        => new(Path.Combine(
            dataDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher"),
            "Orchestration"));

    public void EnsureDirectory()
    {
        if (!Directory.Exists(Root)) Directory.CreateDirectory(Root);
    }

    /// <summary>首次运行写出可编辑的默认 policy.json；已存在则不覆盖。</summary>
    public string EnsurePolicyFile(OrchestrationPolicy? policy = null)
    {
        EnsureDirectory();
        if (!File.Exists(Policy))
            File.WriteAllText(Policy, (policy ?? OrchestrationPolicy.CreateDefault()).ToJson(), Encoding.UTF8);
        return Policy;
    }
}

public sealed record HttpMicroRequest(
    string Method,
    string Path,
    string Query,
    IReadOnlyDictionary<string, string> Headers,
    string Body)
{
    public string? Header(string name)
        => Headers.TryGetValue(name, out var value) ? value : null;
}

public sealed record HttpMicroResponse(int Status, string ContentType, string Body)
{
    public static HttpMicroResponse Json(int status, string json)
        => new(status, "application/json; charset=utf-8", json);

    public static HttpMicroResponse Text(int status, string text)
        => new(status, "text/plain; charset=utf-8", text);
}

/// <summary>
/// 极简 loopback HTTP/1.1 服务器（TcpListener 手写，不依赖 HttpListener / URL ACL）。
/// 只处理一份请求、默认 Connection: close；每连接一个任务，带并发上限与超时。
/// </summary>
public sealed class HttpMicroServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<HttpMicroRequest, CancellationToken, Task<HttpMicroResponse>> handler;
    private readonly Action<string>? log;
    private readonly SemaphoreSlim concurrency;
    private readonly CancellationTokenSource lifetime = new();
    private TcpListener? listener;
    private Task? acceptLoop;

    public HttpMicroServer(Func<HttpMicroRequest, CancellationToken, Task<HttpMicroResponse>> handler,
        Action<string>? log = null, int maxConcurrent = 8)
    {
        this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
        this.log = log;
        concurrency = new SemaphoreSlim(Math.Clamp(maxConcurrent, 1, 64));
    }

    public int Port { get; private set; }
    public bool IsRunning => listener != null;

    /// <summary>启动监听；port=0 时由系统分配，实际端口见 <see cref="Port"/>。</summary>
    public Task StartAsync(int port = 0)
    {
        if (listener != null) return Task.CompletedTask;
        var bound = new TcpListener(IPAddress.Loopback, port);
        bound.Start(backlog: 64);
        listener = bound;
        Port = ((IPEndPoint)bound.LocalEndpoint).Port;
        acceptLoop = Task.Run(() => AcceptLoopAsync(bound, lifetime.Token));
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(TcpListener bound, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await bound.AcceptTcpClientAsync(token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            _ = HandleClientAsync(client, token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        if (!await concurrency.WaitAsync(TimeSpan.FromSeconds(5), token))
        {
            client.Dispose();
            return;
        }
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(IoTimeout);
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, timeout.Token);
                if (request == null) return;
                HttpMicroResponse response;
                try { response = await handler(request, timeout.Token); }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    log?.Invoke("handler-error " + ex.GetType().Name);
                    response = HttpMicroResponse.Json(500, "{\"error\":\"internal\"}");
                }
                await WriteResponseAsync(stream, response, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
            or ObjectDisposedException)
        {
            // 客户端提前断开 / 超时，直接丢掉。
        }
        finally
        {
            concurrency.Release();
        }
    }

    private static async Task<HttpMicroRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var requestLine = await ReadLineAsync(stream, token);
        if (string.IsNullOrEmpty(requestLine)) return null;
        var parts = requestLine.Split(' ', 3);
        if (parts.Length < 2) return null;
        var method = parts[0].ToUpperInvariant();
        var target = parts[1];
        var path = target;
        var query = "";
        var q = target.IndexOf('?');
        if (q >= 0)
        {
            path = target[..q];
            query = target[(q + 1)..];
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headerBytes = 0;
        while (true)
        {
            var line = await ReadLineAsync(stream, token);
            if (line == null) return null;
            if (line.Length == 0) break;
            headerBytes += line.Length;
            if (headerBytes > MaxHeaderBytes) return null;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var body = "";
        if (headers.TryGetValue("Content-Length", out var lengthText)
            && int.TryParse(lengthText, out var length) && length > 0)
        {
            if (length > MaxBodyBytes) return null;
            var buffer = new byte[length];
            var read = 0;
            while (read < length)
            {
                var chunk = await stream.ReadAsync(buffer.AsMemory(read, length - read), token);
                if (chunk <= 0) break;
                read += chunk;
            }
            body = Encoding.UTF8.GetString(buffer, 0, read);
        }
        return new HttpMicroRequest(method, Uri.UnescapeDataString(path), query, headers, body);
    }

    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken token)
    {
        var sb = new StringBuilder(96);
        var single = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(single.AsMemory(0, 1), token);
            if (read <= 0) return sb.Length == 0 ? null : sb.ToString();
            var ch = (char)single[0];
            if (ch == '\n') return sb.ToString().TrimEnd('\r');
            if (ch == '\r') continue;
            sb.Append(ch);
            if (sb.Length > MaxHeaderBytes) return null;
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, HttpMicroResponse response, CancellationToken token)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(response.Body ?? "");
        var head = new StringBuilder(256);
        head.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(ReasonPhrase(response.Status)).Append("\r\n");
        head.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        head.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("Connection: close\r\n\r\n");
        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        await stream.WriteAsync(headBytes, token);
        if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes, token);
        await stream.FlushAsync(token);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        413 => "Payload Too Large",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        _ => "Status",
    };

    public Task StopAsync()
    {
        if (listener == null) return Task.CompletedTask;
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        try { listener.Stop(); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        listener = null;
        Port = 0;
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        concurrency.Dispose();
        lifetime.Dispose();
    }
}