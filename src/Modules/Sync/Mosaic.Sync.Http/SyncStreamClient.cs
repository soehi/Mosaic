using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Mosaic.Contracts;
using Mosaic.Sync.Contracts;

namespace Mosaic.Sync.Http;

/// <summary>
/// `GET /v1/sync/stream` 的 WebSocket 客户端：握手带 Bearer，读取 hello/change/ping/error 帧，
/// 对 ping 立即回 pong。重连、退避与触发同步的策略在 SyncModule，本类只负责一条连接的生命周期。
/// </summary>
public sealed class SyncStreamClient
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public async Task<OperationResult<ISyncStreamConnection>> ConnectAsync(
        ServerEndpoint endpoint, string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + accessToken);
        // 与服务端心跳间隔（默认 25 秒）同量级；断链由接收循环感知。
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(StreamUri(endpoint.BaseAddress), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            return OperationResult<ISyncStreamConnection>.Failure(
                new(SyncErrorCodes.NetworkUnavailable, "实时同步连接超时，稍后重试。"));
        }
        catch (Exception exception) when (exception is WebSocketException or HttpRequestException or IOException)
        {
            socket.Dispose();
            return OperationResult<ISyncStreamConnection>.Failure(
                new(SyncErrorCodes.NetworkUnavailable, "实时同步连接失败：" + exception.Message));
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return OperationResult<ISyncStreamConnection>.Success(new Connection(socket));
    }

    /// <summary>把服务基址映射为 WebSocket 地址：https→wss、http→ws，路径追加 /v1/sync/stream。</summary>
    public static Uri StreamUri(Uri baseAddress)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        var scheme = baseAddress.Scheme.ToLowerInvariant() switch
        {
            "https" => "wss",
            "http" => "ws",
            "ws" or "wss" => baseAddress.Scheme,
            _ => throw new ArgumentException("实时同步只支持 http/https 服务地址。", nameof(baseAddress)),
        };
        var builder = new UriBuilder(baseAddress)
        {
            Scheme = scheme,
            Path = baseAddress.AbsolutePath.TrimEnd('/') + SyncStreamProtocol.Path,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return builder.Uri;
    }

    private sealed class Connection(ClientWebSocket socket) : ISyncStreamConnection
    {
        private static readonly byte[] Pong = Encoding.UTF8.GetBytes("{\"type\":\"pong\"}");
        private readonly SemaphoreSlim _send = new(1, 1);

        public int? CloseCode { get; private set; }

        public async ValueTask<SyncStreamFrame?> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            var buffer = new byte[8192];
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    CloseCode = result.CloseStatus is { } status ? (int)status : SyncStreamCloseCodes.Normal;
                    return null;
                }
                if (result.MessageType == WebSocketMessageType.Binary) continue;

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;

                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                var frame = ParseFrame(text);
                if (frame is SyncStreamFrame.Ping)
                {
                    await SendPongAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (frame is not null) return frame;
                // 未知帧（含服务端 error 通知）跳过，不影响后续接收。
            }
        }

        public async Task SendPongAsync(CancellationToken cancellationToken = default)
        {
            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.SendAsync(Pong, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // 连接已断开：交由接收循环按断线处理。
            }
            finally
            {
                _send.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client stop", timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // 关闭帧送达与否不影响本地释放。
            }
            finally
            {
                socket.Dispose();
                _send.Dispose();
            }
        }
    }

    /// <summary>解析一帧 camelCase JSON；无法识别的帧返回 null。</summary>
    internal static SyncStreamFrame? ParseFrame(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String)
                return null;
            return type.GetString() switch
            {
                "hello" => new SyncStreamFrame.Hello(
                    ReadInt(root, "protocol"), ReadString(root, "epoch"), ReadLong(root, "cursor"),
                    ReadStrings(root, "features"), ReadString(root, "serverVersion")),
                "change" => new SyncStreamFrame.Change(
                    ReadString(root, "epoch"), ReadLong(root, "cursor"), ReadStrings(root, "keys"),
                    ReadString(root, "originDeviceId"), ReadString(root, "at")),
                "ping" => new SyncStreamFrame.Ping(ReadString(root, "at")),
                "error" => new SyncStreamFrame.Error(ReadString(root, "code")),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static long ReadLong(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : 0;

    private static int ReadInt(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static IReadOnlyList<string> ReadStrings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) return [];
        var items = new List<string>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) items.Add(item.GetString() ?? "");
        return items;
    }
}