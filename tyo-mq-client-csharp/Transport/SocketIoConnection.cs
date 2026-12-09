using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace TyoMq.Transport;

/// <summary>
/// One Socket.IO v4 session over BCL ClientWebSockets: Engine.IO handshake,
/// ping→pong keepalive, thread-safe event emit, event dispatch from a
/// background receive loop, and automatic reconnection.
///
/// Reconnection (2.0.1, incident 2026-12-08): when the transport is lost the
/// connection reconnects by itself with backoff (1 s doubling to 5 s, for
/// ever) on a fresh websocket, and raises <see cref="Connected"/> again so the
/// owner can re-register. There is exactly ONE connect loop at a time;
/// <see cref="ConnectAsync"/> while it runs just waits for it. An emit while
/// disconnected is DROPPED (counted in <see cref="Dropped"/>), never queued,
/// and never starts a connection attempt.
/// </summary>
public sealed class SocketIoConnection : IDisposable
{
    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan ReconnectDelayMin = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReconnectDelayMax = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly Uri uri;
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly object handlerLock = new();
    private readonly object stateLock = new();
    private readonly Dictionary<string, List<Action<JsonNode?>>> handlers = new();
    private ClientWebSocket? ws;                       // the live socket; replaced on every (re)connect
    private Task? connectLoop;                         // the one connect / reconnect loop, null when idle
    private TaskCompletionSource connectedSignal = NewSignal();
    private volatile bool connected;
    private volatile bool closed;                      // Disconnect() / Dispose(): no reconnect after this
    private long dropped;
    // Engine.IO keepalive: the server pings every pingInterval; silence for longer than interval + timeout is a dead link
    private TimeSpan silenceLimit = TimeSpan.FromSeconds(60);

    public event Action? Connected;
    public event Action? Disconnected;

    /// <summary>True only while the Socket.IO session is open on a live websocket.</summary>
    public bool IsConnected => connected && ws?.State == WebSocketState.Open;

    /// <summary>Reconnect by itself after the transport is lost (default true).</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>Frames dropped because the connection was down when they were emitted.</summary>
    public long Dropped => Interlocked.Read(ref dropped);

    public SocketIoConnection(string url)
    {
        var u = new Uri(url);
        var scheme = u.Scheme switch
        {
            "https" or "wss" => "wss",
            _ => "ws",
        };
        uri = new Uri($"{scheme}://{u.Host}:{u.Port}/socket.io/?EIO=4&transport=websocket");
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once the Socket.IO session is open. Safe to call at any time
    /// and from several callers: a connection attempt already in progress is
    /// awaited, never duplicated. With <see cref="AutoReconnect"/> the attempts
    /// go on in the background when <paramref name="ct"/> gives up; without it
    /// the first failure is thrown.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        Task signal;
        lock (stateLock)
        {
            if (IsConnected)
                return;
            closed = false;
            signal = connectedSignal.Task;
            connectLoop ??= Task.Run(() => ConnectLoopAsync(immediate: true), CancellationToken.None);
        }
        await signal.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Registers a handler for a Socket.IO event (additive). Handlers survive reconnects.</summary>
    public void On(string eventName, Action<JsonNode?> handler)
    {
        lock (handlerLock)
        {
            if (!handlers.TryGetValue(eventName, out var list))
                handlers[eventName] = list = new List<Action<JsonNode?>>();
            list.Add(handler);
        }
    }

    /// <summary>Removes all handlers for an event.</summary>
    public void Off(string eventName)
    {
        lock (handlerLock)
            handlers.Remove(eventName);
    }

    /// <summary>Emits an event; a frame emitted while disconnected is dropped (see <see cref="TryEmit"/>).</summary>
    public void Emit(string eventName, JsonNode? payload) => TryEmit(eventName, payload);

    /// <summary>Emits an event. False when it was not sent: the connection is down and the frame was dropped.</summary>
    public bool TryEmit(string eventName, JsonNode? payload) =>
        TryEmitAsync(eventName, payload).GetAwaiter().GetResult();

    public async Task EmitAsync(string eventName, JsonNode? payload, CancellationToken ct = default) =>
        await TryEmitAsync(eventName, payload, ct).ConfigureAwait(false);

    public async Task<bool> TryEmitAsync(string eventName, JsonNode? payload, CancellationToken ct = default)
    {
        var socket = ws;
        if (!connected || socket == null || socket.State != WebSocketState.Open)
        {
            Interlocked.Increment(ref dropped);
            return false;
        }
        try
        {
            await SendFrameAsync(socket, SioCodec.EncodeEvent(eventName, payload), ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // the socket died under the send: the frame is lost, the receive loop notices and reconnects
            Interlocked.Increment(ref dropped);
            Abort(socket);
            return false;
        }
    }

    public void Disconnect()
    {
        closed = true;
        var socket = ws;
        var was = connected;
        connected = false;
        try
        {
            if (socket?.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).GetAwaiter().GetResult();
            }
        }
        catch
        {
            // closing a dying socket is best-effort
        }
        Abort(socket);
        if (was)
            Raise(Disconnected, "Disconnected");
    }

    public void Dispose()
    {
        Disconnect();
        ws?.Dispose();
    }

    private static void Abort(ClientWebSocket? socket)
    {
        try { socket?.Abort(); } catch { /* already gone */ }
    }

    /// <summary>The one loop that owns connecting: tries until the session is open (or once, without AutoReconnect).</summary>
    private async Task ConnectLoopAsync(bool immediate)
    {
        var delay = ReconnectDelayMin;
        for (;;)
        {
            if (!immediate)
            {
                await Task.Delay(delay).ConfigureAwait(false);
                delay = delay + delay > ReconnectDelayMax ? ReconnectDelayMax : delay + delay;
            }
            immediate = false;
            if (closed)
            {
                lock (stateLock) connectLoop = null;
                return;
            }
            try
            {
                await OpenAsync().ConfigureAwait(false);
                break;
            }
            catch (Exception e)
            {
                if (!AutoReconnect)
                {
                    TaskCompletionSource failed;
                    lock (stateLock)
                    {
                        failed = connectedSignal;
                        connectedSignal = NewSignal();
                        connectLoop = null;
                    }
                    failed.TrySetException(e);
                    return;
                }
            }
        }

        TaskCompletionSource done;
        lock (stateLock)
        {
            done = connectedSignal;
            connectedSignal = NewSignal();      // for the next outage
            connectLoop = null;
        }
        // the owner re-registers in Connected BEFORE a ConnectAsync caller goes on to produce
        Raise(Connected, "Connected");
        done.TrySetResult();
    }

    /// <summary>One attempt: a fresh websocket, the Engine.IO + Socket.IO handshake, then the receive loop.</summary>
    private async Task OpenAsync()
    {
        var socket = new ClientWebSocket();
        try
        {
            using var cts = new CancellationTokenSource(HandshakeTimeout);
            await socket.ConnectAsync(uri, cts.Token).ConfigureAwait(false);

            var open = SioCodec.Decode(await ReceiveFrameAsync(socket, cts.Token).ConfigureAwait(false));
            if (open.Kind != SioMessageKind.Open)
                throw new IOException($"expected Engine.IO open, got kind {open.Kind}");
            if (open.Payload is JsonObject hs
                && hs["pingInterval"] is JsonValue pi && pi.TryGetValue<int>(out var interval)
                && hs["pingTimeout"] is JsonValue pt && pt.TryGetValue<int>(out var timeout)
                && interval > 0 && timeout > 0)
                silenceLimit = TimeSpan.FromMilliseconds(interval + timeout + 5000);

            await SendFrameAsync(socket, SioCodec.SioConnect, cts.Token).ConfigureAwait(false);
            var sio = SioCodec.Decode(await ReceiveFrameAsync(socket, cts.Token).ConfigureAwait(false));
            if (sio.Kind != SioMessageKind.SioConnected)
                throw new IOException($"expected Socket.IO connected, got kind {sio.Kind}");
        }
        catch
        {
            Abort(socket);
            socket.Dispose();
            throw;
        }

        var old = ws;
        ws = socket;
        connected = true;
        try { old?.Dispose(); } catch { /* the previous, dead socket */ }
        _ = Task.Run(() => ReceiveLoopAsync(socket), CancellationToken.None);
    }

    private async Task SendFrameAsync(ClientWebSocket socket, string frame, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        await sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task<string> ReceiveFrameAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        for (;;)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new IOException("websocket closed by server");
            ms.Write(buffer, 0, result.Count);
            if (ms.Length > MaxFrameBytes)
                throw new IOException("frame exceeds size limit");
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket)
    {
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                // the server pings on a schedule: longer silence than that is a half-open link, not an idle one
                using var silence = new CancellationTokenSource(silenceLimit);
                var msg = SioCodec.Decode(await ReceiveFrameAsync(socket, silence.Token).ConfigureAwait(false));
                switch (msg.Kind)
                {
                case SioMessageKind.Ping:
                    await SendFrameAsync(socket, SioCodec.EnginePong, CancellationToken.None).ConfigureAwait(false);
                    break;
                case SioMessageKind.Event:
                    Dispatch(msg.EventName!, msg.Payload);
                    break;
                default:
                    break; // open/connected duplicates and unknown frames are ignored
                }
            }
        }
        catch
        {
            // any receive error ends THIS socket; the connection reconnects on a new one below
        }
        Abort(socket);
        if (!ReferenceEquals(ws, socket))
            return;                              // an older socket's loop: the session has already moved on

        var was = connected;
        connected = false;
        if (was)
            Raise(Disconnected, "Disconnected");
        if (AutoReconnect && !closed)
        {
            lock (stateLock)
                connectLoop ??= Task.Run(() => ConnectLoopAsync(immediate: false), CancellationToken.None);
        }
    }

    private static void Raise(Action? handlers, string what)
    {
        if (handlers == null)
            return;
        foreach (var h in handlers.GetInvocationList())
        {
            try
            {
                ((Action)h)();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"tyo-mq: {what} handler failed: {e.Message}");
            }
        }
    }

    private void Dispatch(string eventName, JsonNode? payload)
    {
        Action<JsonNode?>[] snapshot;
        lock (handlerLock)
        {
            if (!handlers.TryGetValue(eventName, out var list))
                return;
            snapshot = list.ToArray();
        }
        foreach (var h in snapshot)
        {
            try
            {
                h(payload);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"tyo-mq: handler for {eventName} failed: {e.Message}");
            }
        }
    }
}
