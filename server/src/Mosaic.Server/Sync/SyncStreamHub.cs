using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Mosaic.Server.Data;
using Mosaic.Server.Http;

namespace Mosaic.Server.Sync;

/// <summary>
/// One WebSocket per account device, fanned out from committed writes. Frames only
/// carry epoch/cursor and affected keys; clients pull the authoritative range over
/// the existing HTTP sync endpoints, so a dropped frame never loses data.
/// </summary>
public sealed class SyncStreamHub(
    Database database,
    TimeProvider timeProvider,
    ServerOptions options,
    ILogger<SyncStreamHub> logger)
{
    /// <summary>Wire protocol revision announced in the hello frame.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>Concurrent stream sockets allowed for one account (the fifth is refused with 429).</summary>
    public const int MaxConnectionsPerAccount = 4;

    private const int MaxFrameBytes = 64 * 1024;

    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, AccountStream> accounts = new(StringComparer.Ordinal);
    private readonly TimeSpan heartbeat = TimeSpan.FromSeconds(Math.Max(1, options.SyncStreamHeartbeatSeconds));
    private readonly TimeSpan idleTimeout = TimeSpan.FromSeconds(Math.Max(1, options.SyncStreamIdleTimeoutSeconds));
    private readonly TimeSpan tick = TimeSpan.FromMilliseconds(Math.Clamp(
        Math.Min(Math.Max(1, options.SyncStreamHeartbeatSeconds) * 1000.0,
            Math.Max(1, options.SyncStreamIdleTimeoutSeconds) * 250.0), 50, 5000));

    /// <summary>
    /// Reserves a slot before the HTTP upgrade so the limit can be refused with 429
    /// while the response is still ordinary HTTP. Callers must release a reservation
    /// when the upgrade or hello fails.
    /// </summary>
    public bool TryReserve(string userId, StreamConnection connection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(connection);
        var account = accounts.GetOrAdd(userId, static _ => new AccountStream());
        lock (account.Connections)
        {
            if (account.Connections.Count >= MaxConnectionsPerAccount) return false;
            account.Connections.Add(connection);
            return true;
        }
    }

    public void Release(string userId, StreamConnection connection)
    {
        if (!accounts.TryGetValue(userId, out var account)) return;
        lock (account.Connections)
        {
            account.Connections.Remove(connection);
        }
    }

    /// <summary>
    /// True while the account has at least one reserved socket slot. Write paths that
    /// must not touch sync state for accounts nobody is watching check this first.
    /// </summary>
    public bool HasConnections(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId) || !accounts.TryGetValue(userId, out var account)) return false;
        lock (account.Connections)
        {
            return account.Connections.Count > 0;
        }
    }

    /// <summary>Canonical task key used in change frames: lowercase dashed UUID, no <c>task.</c> prefix.</summary>
    public static string TaskKey(string? taskId) =>
        Guid.TryParse(taskId, out var id) ? id.ToString("D").ToLowerInvariant() : taskId ?? string.Empty;

    /// <summary>
    /// Queues one change frame on every live connection of the account. This never
    /// blocks the committing request and never throws into it.
    /// </summary>
    public void BroadcastChange(
        string userId,
        string epoch,
        long cursor,
        IReadOnlyList<string> keys,
        string originDeviceId,
        DateTimeOffset? committedAt = null)
    {
        if (string.IsNullOrWhiteSpace(userId) || !accounts.TryGetValue(userId, out var account)) return;

        byte[] frame;
        try
        {
            frame = JsonSerializer.SerializeToUtf8Bytes(new ChangeFrame(
                "change",
                epoch,
                cursor,
                keys.Count == 0 ? [] : [.. keys],
                originDeviceId,
                TimeFormat.Iso((committedAt ?? timeProvider.GetUtcNow()).ToUnixTimeSeconds())), WireJson);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "无法序列化实时同步变更帧，user={UserId}", userId);
            return;
        }

        StreamConnection[] targets;
        lock (account.Connections)
        {
            targets = [.. account.Connections];
        }

        foreach (var target in targets)
        {
            if (!target.Enqueue(frame))
            {
                logger.LogDebug("实时同步连接帧队列已满或连接已结束，user={UserId}", userId);
            }
        }
    }

    /// <summary>Runs the socket until the peer closes, the token stops being valid, or the idle timeout fires.</summary>
    public async Task RunAsync(StreamConnection connection, StreamHello hello, CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(hello);
        var socket = connection.Socket ?? throw new InvalidOperationException("连接尚未附加 WebSocket。");
        var token = connection.Token;
        Task? writer = null;
        Task? reader = null;
        Task? keepAlive = null;
        try
        {
            await SendAsync(connection, SerializeHello(hello), token).ConfigureAwait(false);
            connection.Activate();
            connection.Touch();
            writer = WriteLoopAsync(connection, token);
            reader = ReceiveLoopAsync(connection, connection.AbortToken);
            keepAlive = KeepAliveLoopAsync(connection, token);
            await Task.WhenAny(writer, reader, keepAlive).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested || token.IsCancellationRequested)
        {
        }
        catch (WebSocketException exception)
        {
            logger.LogDebug(exception, "实时同步连接中断，session={SessionId}", connection.SessionId);
        }
        finally
        {
            connection.RequestClose(
                connection.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                connection.CloseReason ?? "closed");
            // Send the close frame before waiting: the receive loop stays pending so the
            // peer's close acknowledgement is read instead of cancelling its socket.
            await SendCloseAsync(connection, socket).ConfigureAwait(false);
            var pending = new[] { writer, reader, keepAlive }.Where(task => task is not null).Cast<Task>().ToArray();
            if (pending.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    socket.Abort();
                }
                catch (OperationCanceledException)
                {
                }
                catch (WebSocketException exception)
                {
                    logger.LogDebug(exception, "实时同步连接关闭时中断，session={SessionId}", connection.SessionId);
                }
            }

            connection.Deactivate();
            socket.Dispose();
            connection.Dispose();
        }
    }

    private static byte[] SerializeHello(StreamHello hello) =>
        JsonSerializer.SerializeToUtf8Bytes(new HelloFrame(
            "hello",
            ProtocolVersion,
            hello.Epoch,
            hello.Cursor,
            ["stream"],
            hello.ServerVersion), WireJson);

    private static byte[] BuildPingFrame() =>
        JsonSerializer.SerializeToUtf8Bytes(new PingFrame("ping", TimeFormat.Iso(DateTimeOffset.UtcNow.ToUnixTimeSeconds())), WireJson);

    private static byte[] BuildErrorFrame() =>
        JsonSerializer.SerializeToUtf8Bytes(new ErrorFrame("error", "sync.stream_unknown_message"), WireJson);

    private static async Task SendAsync(StreamConnection connection, byte[] frame, CancellationToken token)
    {
        await connection.SendLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var socket = connection.Socket;
            if (socket is null || socket.State != WebSocketState.Open) return;
            await socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, token).ConfigureAwait(false);
        }
        finally
        {
            connection.SendLock.Release();
        }
    }

    private async Task WriteLoopAsync(StreamConnection connection, CancellationToken token)
    {
        try
        {
            while (await connection.Outbound.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (connection.Outbound.Reader.TryRead(out var frame))
                {
                    await SendAsync(connection, frame, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReceiveLoopAsync(StreamConnection connection, CancellationToken abortToken)
    {
        var socket = connection.Socket!;
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (!abortToken.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer, abortToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                connection.RequestClose(
                    result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                    result.CloseStatusDescription ?? "client closed");
                return;
            }

            connection.Touch();
            if (result.MessageType == WebSocketMessageType.Binary)
            {
                connection.RequestClose((WebSocketCloseStatus)4002, "protocol not supported");
                return;
            }

            if (message.Length + result.Count > MaxFrameBytes)
            {
                connection.RequestClose(WebSocketCloseStatus.MessageTooBig, "frame too large");
                return;
            }

            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            HandleClientFrame(connection, text);
        }
    }

    private static void HandleClientFrame(StreamConnection connection, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "pong")
            {
                connection.Touch();
                return;
            }
        }
        catch (JsonException)
        {
        }

        connection.Enqueue(BuildErrorFrame());
    }

    private async Task KeepAliveLoopAsync(StreamConnection connection, CancellationToken token)
    {
        var lastPing = Stopwatch.GetTimestamp();
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(tick, token).ConfigureAwait(false);
            if (connection.IdleFor >= idleTimeout)
            {
                connection.RequestClose((WebSocketCloseStatus)1001, "idle timeout");
                return;
            }

            if (Stopwatch.GetElapsedTime(lastPing) < heartbeat) continue;
            lastPing = Stopwatch.GetTimestamp();
            if (!await IsSessionValidAsync(connection.SessionId, token).ConfigureAwait(false))
            {
                connection.RequestClose((WebSocketCloseStatus)4001, "token invalid");
                return;
            }

            if (!connection.Enqueue(BuildPingFrame())) return;
        }
    }

    private async Task<bool> IsSessionValidAsync(string sessionId, CancellationToken token)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        try
        {
            var valid = await database.ReadAsync(
                async (connection, cancellation) => await connection.ScalarInt64Async(
                    transaction: null,
                    "SELECT COUNT(*) FROM sessions WHERE id=$id AND revoked_at IS NULL AND expires_at>$now",
                    cancellation,
                    ("$id", sessionId),
                    ("$now", now)).ConfigureAwait(false),
                token).ConfigureAwait(false);
            return valid > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException or ObjectDisposedException)
        {
            // A transient database error must not evict a healthy client; the next
            // heartbeat retries the check.
            logger.LogWarning(exception, "实时同步令牌校验失败，session={SessionId}", sessionId);
            return true;
        }
    }

    private async Task SendCloseAsync(StreamConnection connection, WebSocket socket)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        if (!await connection.SendLock.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false)) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await socket.CloseOutputAsync(
                connection.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                connection.CloseReason ?? "closed",
                timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            logger.LogDebug(exception, "实时同步关闭帧未送达，session={SessionId}", connection.SessionId);
        }
        finally
        {
            connection.SendLock.Release();
        }
    }

    private sealed class AccountStream
    {
        public HashSet<StreamConnection> Connections { get; } = [];
    }

    private sealed record HelloFrame(
        string Type,
        int Protocol,
        string Epoch,
        long Cursor,
        string[] Features,
        string ServerVersion);

    private sealed record ChangeFrame(
        string Type,
        string Epoch,
        long Cursor,
        string[] Keys,
        string OriginDeviceId,
        string At);

    private sealed record PingFrame(string Type, string At);

    private sealed record ErrorFrame(string Type, string Code);
}

/// <summary>State handed to the client in the first frame after the upgrade.</summary>
public sealed record StreamHello(string Epoch, long Cursor, string ServerVersion);

/// <summary>One reserved socket slot owned by the hub for exactly one account.</summary>
public sealed class StreamConnection : IDisposable
{
    private readonly CancellationTokenSource lifetime;
    private long lastSeen = Stopwatch.GetTimestamp();
    private int closeRequested;
    private volatile bool active;

    public StreamConnection(string sessionId, CancellationToken requestAborted)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SessionId = sessionId;
        AbortToken = requestAborted;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
    }

    public string SessionId { get; }

    /// <summary>Request lifetime only; canceling it aborts the socket, so internal close paths never use it.</summary>
    public CancellationToken AbortToken { get; }

    public bool Active => active;

    public WebSocket? Socket { get; private set; }

    public WebSocketCloseStatus? CloseStatus { get; private set; }

    public string? CloseReason { get; private set; }

    public CancellationToken Token => lifetime.Token;

    public TimeSpan IdleFor => Stopwatch.GetElapsedTime(Interlocked.Read(ref lastSeen));

    internal SemaphoreSlim SendLock { get; } = new(1, 1);

    internal Channel<byte[]> Outbound { get; } = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

    public void Attach(WebSocket socket)
    {
        Socket = socket ?? throw new ArgumentNullException(nameof(socket));
    }

    public void Activate() => active = true;

    public void Deactivate()
    {
        active = false;
        Outbound.Writer.TryComplete();
    }

    public void Touch() => Interlocked.Exchange(ref lastSeen, Stopwatch.GetTimestamp());

    /// <summary>Queues a frame; false when the connection is no longer live.</summary>
    public bool Enqueue(byte[] frame) => active && Outbound.Writer.TryWrite(frame);

    public void RequestClose(WebSocketCloseStatus status, string reason)
    {
        if (Interlocked.Exchange(ref closeRequested, 1) == 0)
        {
            CloseStatus = status;
            CloseReason = reason;
        }

        try
        {
            lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        Deactivate();
        lifetime.Dispose();
        SendLock.Dispose();
    }
}