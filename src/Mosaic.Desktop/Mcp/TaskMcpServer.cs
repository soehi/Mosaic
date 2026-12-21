using System.Net;
using System.Net.Sockets;
using System.Text;
using Mosaic.Contracts;
using Mosaic.Tasks.Contracts;

namespace Mosaic.Desktop.Mcp;

/// <summary>
/// 本地 MCP 端点：仅监听 127.0.0.1，POST /mcp 接受 JSON-RPC 2.0 请求（Streamable HTTP 的最小子集）。
/// 用 TcpListener 而不是 HttpListener：回环地址无需管理员 URL ACL 预留，普通用户即可启动。
/// </summary>
internal sealed class TaskMcpServer : IAsyncDisposable
{
    private const int MaxRequestBytes = 4 * 1024 * 1024;
    private readonly TaskMcpHandler _handler;
    private readonly IDiagnosticSink _diagnostics;
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private int _disposed;

    internal TaskMcpServer(ITasksApi api, IDiagnosticSink diagnostics, int port, string? version = null)
    {
        Port = port;
        _diagnostics = diagnostics;
        _handler = new(api, version ?? typeof(TaskMcpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
    }

    /// <summary>监听端口；构造时传 0 表示由系统分配，Start 之后读取实际端口。</summary>
    internal int Port { get; private set; }

    internal string Endpoint => $"http://127.0.0.1:{Port}/mcp";

    internal bool IsRunning => _listener is not null;

    internal bool Start()
    {
        if (_listener is not null) return true;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _stop.Token));
            return true;
        }
        catch (Exception ex)
        {
            Report(ex);
            return false;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) { Report(ex); continue; }
            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (request is null) { await WriteResponseAsync(stream, 400, "Bad Request", null, cancellationToken).ConfigureAwait(false); return; }
                var (method, path, body) = request.Value;
                if (!path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase)) { await WriteResponseAsync(stream, 404, "Not Found", null, cancellationToken).ConfigureAwait(false); return; }
                if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) { await WriteResponseAsync(stream, 405, "Method Not Allowed", null, cancellationToken).ConfigureAwait(false); return; }
                var response = await _handler.HandleAsync(body, cancellationToken).ConfigureAwait(false);
                if (response is null) await WriteResponseAsync(stream, 202, "Accepted", "", cancellationToken).ConfigureAwait(false);
                else await WriteResponseAsync(stream, 200, "OK", response, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex) { Report(ex); }
        }
    }

    private static async Task<(string Method, string Path, string Body)?> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var head = new MemoryStream();
        var terminator = "\r\n\r\n"u8.ToArray();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0) return null;
            head.Write(buffer, 0, read);
            if (head.Length > 64 * 1024) return null;
            var bytes = head.GetBuffer();
            var length = (int)head.Length;
            var index = IndexOf(bytes, length, terminator);
            if (index < 0) continue;
            var lines = Encoding.ASCII.GetString(bytes, 0, index).Split("\r\n");
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2) return null;
            var contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                if (line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line[(colon + 1)..].Trim(), out var parsed)) contentLength = parsed;
            }
            if (contentLength < 0 || contentLength > MaxRequestBytes) return null;
            var bodyStart = index + terminator.Length;
            var body = new byte[contentLength];
            var copied = Math.Min(length - bodyStart, contentLength);
            if (copied > 0) Buffer.BlockCopy(bytes, bodyStart, body, 0, copied);
            while (copied < contentLength)
            {
                var more = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), cancellationToken).ConfigureAwait(false);
                if (more <= 0) return null;
                copied += more;
            }
            return (requestLine[0], requestLine[1], Encoding.UTF8.GetString(body));
        }
    }

    private static int IndexOf(byte[] buffer, int length, byte[] pattern)
    {
        for (var i = 0; i <= length - pattern.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                if (buffer[i + j] == pattern[j]) continue;
                matched = false;
                break;
            }
            if (matched) return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string reason, string? body, CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(body ?? string.Empty);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        if (payload.Length > 0) await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Report(Exception exception)
    {
        try { _diagnostics.Report(Guid.NewGuid().ToString("N"), exception); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            _acceptLoop = null;
        }
        _stop.Dispose();
    }
}
