using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Mosaic.Mobile.Core.Auth;

namespace Mosaic.Mobile.Core.Sync;

/// <summary>Access state handed to the stream loop before every connection attempt.</summary>
public sealed record SyncStreamAccess(bool SessionActive, string? AccessToken);

/// <summary>Local projection position used to decide whether a change frame is new.</summary>
public sealed record SyncStreamLocalState(string? Epoch, string? Cursor);

/// <summary>One receive result: either text or a close frame. Both null means the peer vanished.</summary>
public sealed record SyncStreamReceive(string? Text, int? CloseCode, string? CloseReason);

/// <summary>Server frame types. Unknown types are ignored without touching the connection.</summary>
public abstract record SyncStreamFrame;

public sealed record SyncStreamHello(int Protocol, string Epoch, long Cursor, IReadOnlyList<string> Features, string ServerVersion) : SyncStreamFrame;

public sealed record SyncStreamChange(string Epoch, long Cursor, IReadOnlyList<string> Keys, string OriginDeviceId, string At) : SyncStreamFrame;

public sealed record SyncStreamPing(string At) : SyncStreamFrame;

public sealed record SyncStreamError(string Code) : SyncStreamFrame;

/// <summary>The replaceable WebSocket boundary; the client never needs a real socket to be tested.</summary>
public interface ISyncStreamSocket : IAsyncDisposable
{
    Task<SyncStreamReceive> ReceiveAsync(CancellationToken cancellationToken);
    Task SendAsync(string text, CancellationToken cancellationToken);
    Task CloseAsync(int code, string reason, CancellationToken cancellationToken);
}

public interface ISyncStreamTransport
{
    Task<ISyncStreamSocket> ConnectAsync(Uri uri, string accessToken, CancellationToken cancellationToken);
}

/// <summary>
/// .NET built-in WebSocket transport. The handshake carries the access token as
/// <c>Authorization: Bearer</c>; no TLS validation is relaxed anywhere.
/// </summary>
public sealed class ClientWebSocketSyncStreamTransport : ISyncStreamTransport
{
    public async Task<ISyncStreamSocket> ConnectAsync(Uri uri, string accessToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentException.ThrowIfNullOrEmpty(accessToken);

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + accessToken);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return new ClientWebSocketSyncStreamSocket(socket);
    }
}

public sealed class ClientWebSocketSyncStreamSocket : ISyncStreamSocket
{
    private const int ReceiveBufferBytes = 16 * 1024;

    private readonly ClientWebSocket _socket;

    internal ClientWebSocketSyncStreamSocket(ClientWebSocket socket) => _socket = socket;

    public async Task<SyncStreamReceive> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[ReceiveBufferBytes];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                var code = _socket.CloseStatus is { } status ? (int)status : 1000;
                return new SyncStreamReceive(null, code, _socket.CloseStatusDescription);
            }

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                // The contract is text-only; discard binary fragments and keep the connection alive.
                continue;
            }

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return new SyncStreamReceive(Encoding.UTF8.GetString(message.ToArray()), null, null);
            }
        }
    }

    public Task SendAsync(string text, CancellationToken cancellationToken) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    public async Task CloseAsync(int code, string reason, CancellationToken cancellationToken)
    {
        if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await _socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // The peer may already be gone; disposal below releases the socket either way.
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The legacy .NET mobile subscription to <c>GET /v1/sync/stream</c>.
///
/// It only translates server notifications into one run of the existing sync
/// path; a lost frame never loses data because every run pulls from the HTTP
/// sync endpoints. Any exception stays inside <see cref="RunAsync"/>, so the
/// scheduled and manual sync paths are untouched.
/// </summary>
public sealed class SyncStreamClient
{
    public const string Feature = "stream";
    public const string StreamPath = "/v1/sync/stream";
    public const int ProtocolVersion = 1;
    public const int CloseNormal = 1000;
    public const int CloseIdleTimeout = 1001;
    public const int CloseTokenInvalid = 4001;
    public const int CloseProtocolUnsupported = 4002;
    public const int MaxBackoffAttempt = 5;
    public const string PongFrame = "{\"type\":\"pong\"}";
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(500);

    private readonly Uri _baseUri;
    private readonly string _deviceId;
    private readonly Func<CancellationToken, Task<bool?>> _streamEnabled;
    private readonly Func<bool, CancellationToken, Task<SyncStreamAccess>> _accessProvider;
    private readonly Func<CancellationToken, Task<SyncStreamLocalState?>> _localState;
    private readonly Func<CancellationToken, Task> _synchronize;
    private readonly ISyncStreamTransport _transport;
    private readonly TimeSpan _debounce;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<double> _random;
    private bool _everConnected;

    public SyncStreamClient(
        Uri baseUri,
        string deviceId,
        Func<CancellationToken, Task<bool?>> streamEnabled,
        Func<bool, CancellationToken, Task<SyncStreamAccess>> accessProvider,
        Func<CancellationToken, Task<SyncStreamLocalState?>> localState,
        Func<CancellationToken, Task> synchronize,
        ISyncStreamTransport? transport = null,
        TimeSpan? debounce = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<double>? random = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        ArgumentNullException.ThrowIfNull(streamEnabled);
        ArgumentNullException.ThrowIfNull(accessProvider);
        ArgumentNullException.ThrowIfNull(localState);
        ArgumentNullException.ThrowIfNull(synchronize);

        _baseUri = baseUri;
        _deviceId = deviceId;
        _streamEnabled = streamEnabled;
        _accessProvider = accessProvider;
        _localState = localState;
        _synchronize = synchronize;
        _transport = transport ?? new ClientWebSocketSyncStreamTransport();
        _debounce = debounce ?? DefaultDebounce;
        _delay = delay ?? Task.Delay;
        _random = random ?? (() => Random.Shared.NextDouble());
    }

    /// <summary>
    /// Keeps the subscription until the caller cancels, the server stops
    /// declaring <c>stream</c>, the protocol changes, or a refreshed token is
    /// still rejected. Never throws for transport or sync failures.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        SyncStreamScheduler? scheduler = null;
        try
        {
            scheduler = new SyncStreamScheduler(_debounce, _delay, _synchronize, cancellationToken);
            await ConnectionLoopAsync(scheduler, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal stop: logout, process end, or an identity replacement.
        }
        catch
        {
            // The stream is an accelerator only. Its failure must not escape.
        }
        finally
        {
            if (scheduler is not null)
            {
                await scheduler.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ConnectionLoopAsync(SyncStreamScheduler scheduler, CancellationToken cancellationToken)
    {
        var attempt = 0;
        // A 4001 refresh grants exactly one reconnect; a second 4001 stops the stream.
        var tokenRefreshRetried = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            var access = await ReadAccessAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
            if (!access.SessionActive)
            {
                return;
            }

            if (string.IsNullOrEmpty(access.AccessToken))
            {
                await BackoffAsync(attempt, cancellationToken).ConfigureAwait(false);
                attempt = NextAttempt(attempt);
                continue;
            }

            var enabled = await ProbeStreamAsync(cancellationToken).ConfigureAwait(false);
            if (enabled == false)
            {
                return;
            }

            if (enabled is null)
            {
                await BackoffAsync(attempt, cancellationToken).ConfigureAwait(false);
                attempt = NextAttempt(attempt);
                continue;
            }

            var result = await ConnectAndPumpAsync(access.AccessToken, scheduler, cancellationToken).ConfigureAwait(false);
            if (result.Unsupported || result.CloseCode == CloseProtocolUnsupported)
            {
                return;
            }

            if (result.Opened)
            {
                attempt = 0;
            }

            if (result.CloseCode == CloseTokenInvalid)
            {
                if (tokenRefreshRetried)
                {
                    return;
                }

                tokenRefreshRetried = true;
                var refreshed = await ReadAccessAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
                if (!refreshed.SessionActive)
                {
                    return;
                }
            }
            else
            {
                tokenRefreshRetried = false;
            }

            await BackoffAsync(attempt, cancellationToken).ConfigureAwait(false);
            attempt = NextAttempt(attempt);
        }
    }

    private async Task<bool?> ProbeStreamAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _streamEnabled(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<SyncStreamAccess> ReadAccessAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        try
        {
            return await _accessProvider(forceRefresh, cancellationToken).ConfigureAwait(false)
                ?? new SyncStreamAccess(false, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new SyncStreamAccess(true, null);
        }
    }

    private async Task<ConnectionResult> ConnectAndPumpAsync(
        string accessToken,
        SyncStreamScheduler scheduler,
        CancellationToken cancellationToken)
    {
        ISyncStreamSocket socket;
        try
        {
            socket = await _transport.ConnectAsync(StreamUri(_baseUri), accessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new ConnectionResult(false, null, Unsupported: false);
        }

        var opened = true;
        var clientClosedWithProtocolError = false;
        try
        {
            if (_everConnected)
            {
                // A successful reconnect skips the debounce and pulls the gap immediately.
                scheduler.Request(immediate: true);
            }

            _everConnected = true;

            while (!cancellationToken.IsCancellationRequested)
            {
                SyncStreamReceive receive;
                try
                {
                    receive = await socket.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    return new ConnectionResult(opened, null, Unsupported: false);
                }

                if (receive.Text is null)
                {
                    return new ConnectionResult(opened, receive.CloseCode ?? CloseNormal, Unsupported: false);
                }

                var frame = ParseFrame(receive.Text);
                switch (frame)
                {
                    case SyncStreamHello hello:
                        if (hello.Protocol != ProtocolVersion || !hello.Features.Contains(Feature, StringComparer.Ordinal))
                        {
                            clientClosedWithProtocolError = true;
                            try
                            {
                                await socket.CloseAsync(CloseProtocolUnsupported, "protocol unsupported", CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                                // Closing is best effort; stopping the loop is what matters.
                            }

                            return new ConnectionResult(opened, CloseProtocolUnsupported, Unsupported: true);
                        }

                        scheduler.Request(immediate: true);
                        break;

                    case SyncStreamChange change:
                        if (await ChangeTriggersSyncAsync(change, cancellationToken).ConfigureAwait(false))
                        {
                            scheduler.Request(immediate: false);
                        }

                        break;

                    case SyncStreamPing:
                        try
                        {
                            await socket.SendAsync(PongFrame, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            return new ConnectionResult(opened, null, Unsupported: false);
                        }

                        break;

                    case SyncStreamError:
                    default:
                        // Unknown or error frames never disturb the connection.
                        break;
                }
            }

            return new ConnectionResult(opened, null, Unsupported: false);
        }
        finally
        {
            if (!clientClosedWithProtocolError)
            {
                try
                {
                    await socket.CloseAsync(CloseNormal, "client closing", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Already closed or unreachable; disposal follows.
                }
            }

            await socket.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> ChangeTriggersSyncAsync(SyncStreamChange change, CancellationToken cancellationToken)
    {
        SyncStreamLocalState? local;
        try
        {
            local = await _localState(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            local = null;
        }

        return ChangeRequiresSync(local, change.Epoch, change.Cursor, change.OriginDeviceId, _deviceId);
    }

    /// <summary>
    /// Contract predicate: a change from another device whose epoch differs from
    /// the local projection or whose cursor is ahead of the local cursor.
    /// A missing local position counts as a different epoch.
    /// </summary>
    public static bool ChangeRequiresSync(
        SyncStreamLocalState? local,
        string changeEpoch,
        long changeCursor,
        string originDeviceId,
        string localDeviceId)
    {
        if (string.Equals(originDeviceId, localDeviceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (local is null)
        {
            return true;
        }

        if (!string.Equals(local.Epoch ?? string.Empty, changeEpoch ?? string.Empty, StringComparison.Ordinal))
        {
            return true;
        }

        return !long.TryParse(local.Cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cursor)
            || changeCursor > cursor;
    }

    /// <summary>Parses one text frame; unknown types and malformed JSON return null.</summary>
    public static SyncStreamFrame? ParseFrame(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return ReadString(root, "type") switch
            {
                "hello" => new SyncStreamHello(
                    (int)ReadLong(root, "protocol"),
                    ReadString(root, "epoch") ?? string.Empty,
                    ReadLong(root, "cursor"),
                    ReadStrings(root, "features"),
                    ReadString(root, "serverVersion") ?? string.Empty),
                "change" => new SyncStreamChange(
                    ReadString(root, "epoch") ?? string.Empty,
                    ReadLong(root, "cursor"),
                    ReadStrings(root, "keys"),
                    ReadString(root, "originDeviceId") ?? string.Empty,
                    ReadString(root, "at") ?? string.Empty),
                "ping" => new SyncStreamPing(ReadString(root, "at") ?? string.Empty),
                "error" => new SyncStreamError(ReadString(root, "code") ?? string.Empty),
                _ => null,
            };
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long ReadLong(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    private static IReadOnlyList<string> ReadStrings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
            {
                items.Add(text);
            }
        }

        return items;
    }

    /// <summary><c>https://host/prefix/</c> → <c>wss://host/prefix/v1/sync/stream</c>.</summary>
    public static Uri StreamUri(Uri baseUri)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var scheme = string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? "wss"
            : "ws";
        var builder = new UriBuilder(baseUri)
        {
            Scheme = scheme,
            Path = baseUri.AbsolutePath.TrimEnd('/') + StreamPath,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        return builder.Uri;
    }

    /// <summary>1, 2, 4, 8, 16, 30 seconds with ±20% jitter; <paramref name="randomValue"/> 0.5 is exact.</summary>
    public static TimeSpan BackoffDelay(int attempt, double randomValue)
    {
        var seconds = Math.Min(30d, Math.Pow(2, Math.Clamp(attempt, 0, MaxBackoffAttempt)));
        var jitter = 0.8 + Math.Clamp(randomValue, 0d, 1d) * 0.4;
        return TimeSpan.FromSeconds(seconds * jitter);
    }

    private Task BackoffAsync(int attempt, CancellationToken cancellationToken) =>
        _delay(BackoffDelay(attempt, _random()), cancellationToken);

    private static int NextAttempt(int attempt) => Math.Min(attempt + 1, MaxBackoffAttempt);

    private sealed record ConnectionResult(bool Opened, int? CloseCode, bool Unsupported);
}

/// <summary>
/// Serializes "run the normal sync" requests.
/// Changes wait for the debounce window and coalesce; hello and reconnect skip
/// it. A request that arrives while a run is in progress only marks the run
/// dirty and causes exactly one follow-up run.
/// </summary>
public sealed class SyncStreamScheduler : IAsyncDisposable
{
    private readonly TimeSpan _debounce;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<CancellationToken, Task> _synchronize;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _outer;
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
    private readonly object _gate = new();
    private readonly Task _loop;

    private long _generation;
    private bool _pendingImmediate;

    public SyncStreamScheduler(
        TimeSpan debounce,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<CancellationToken, Task> synchronize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delay);
        ArgumentNullException.ThrowIfNull(synchronize);
        _debounce = debounce;
        _delay = delay;
        _synchronize = synchronize;
        _outer = cancellationToken;
        if (cancellationToken.IsCancellationRequested)
        {
            _stop.Cancel();
        }
        else
        {
            cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), _stop);
        }

        _loop = Task.Run(LoopAsync);
    }

    public void Request(bool immediate)
    {
        lock (_gate)
        {
            _generation++;
            if (immediate)
            {
                _pendingImmediate = true;
            }
        }

        _signal.Writer.TryWrite(true);
    }

    private async Task LoopAsync()
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _outer);
        var token = linked.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _signal.Reader.ReadAsync(token).ConfigureAwait(false);

                bool immediate;
                lock (_gate)
                {
                    immediate = _pendingImmediate;
                    _pendingImmediate = false;
                }

                if (!immediate)
                {
                    await _delay(_debounce, token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_pendingImmediate)
                        {
                            _pendingImmediate = false;
                            immediate = true;
                        }
                    }
                }

                long started;
                lock (_gate)
                {
                    started = _generation;
                }

                try
                {
                    await _synchronize(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // A failed regular sync is already recorded by its own outcome type.
                }

                lock (_gate)
                {
                    if (_generation == started)
                    {
                        // Requests that arrived during debounce are already covered by
                        // this run; drop their conflated wake-up instead of running twice.
                        while (_signal.Reader.TryRead(out _))
                        {
                        }

                        _pendingImmediate = false;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
        catch (ChannelClosedException)
        {
            // Writer completed during stop.
        }
        finally
        {
            _signal.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _signal.Writer.TryComplete();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch
        {
            // The loop never surfaces failures; disposal is best effort.
        }

        _stop.Dispose();
    }
}