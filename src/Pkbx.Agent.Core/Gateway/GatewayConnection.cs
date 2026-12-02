using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Gateway;

/// <summary>The handshake was refused with a connect error; <see cref="Code"/> is the protocol code (§3).</summary>
public sealed class GatewayRefusedException(string code) : Exception($"gateway refused the handshake: {code}")
{
    public string Code { get; } = code;
}

/// <summary>The connection is gone (or went while waiting for an ack).</summary>
public sealed class GatewayClosedException(string message) : Exception(message);

/// <summary>How a connection ended. <see cref="ClosingReason"/> is the <c>closing</c> event's reason, if one came first.</summary>
public sealed record GatewayClose(string? ClosingReason, string Detail);

public interface IGatewayConnection : IAsyncDisposable
{
    /// <summary>Server events (<c>state</c>, <c>closing</c>) as (name, exact JSON body).</summary>
    event Action<string, string>? ServerEvent;

    Task<GatewayClose> Closed { get; }

    /// <summary>Emits an event with an ack callback and returns the ack's first argument as JSON text.</summary>
    /// <exception cref="TimeoutException">No ack in time (10 s by default).</exception>
    /// <exception cref="GatewayClosedException">The connection is closed.</exception>
    Task<string> EmitAsync(string name, string bodyJson, CancellationToken ct, TimeSpan? timeout = null);
}

public interface IGatewayConnector
{
    /// <exception cref="GatewayRefusedException">connect error (<c>unauthorized</c>, <c>revoked</c>, ...).</exception>
    /// <exception cref="TimeoutException">No completed handshake within 10 s.</exception>
    Task<IGatewayConnection> ConnectAsync(Uri gatewayUrl, DeviceCredential credential, CancellationToken ct);
}

public sealed class GatewayConnector(ILogger log) : IGatewayConnector
{
    public async Task<IGatewayConnection> ConnectAsync(Uri gatewayUrl, DeviceCredential credential, CancellationToken ct) =>
        await GatewayConnection.ConnectAsync(gatewayUrl, credential, log, ct).ConfigureAwait(false);
}

/// <summary>
/// A minimal Socket.IO 4 client over <see cref="ClientWebSocket"/> (protocol §3): WebSocket transport only,
/// EIO 4 / SIO 5, namespace <c>/</c>, auth <c>{ credential }</c>, pings answered, acks by id, no
/// reconnection of its own (the agent applies the reconnect policy).
/// </summary>
public sealed class GatewayConnection : IGatewayConnection
{
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultAckTimeout = TimeSpan.FromSeconds(10);

    private readonly ClientWebSocket _ws;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<string>> _acks = new();
    private readonly TaskCompletionSource<GatewayClose> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _life = new();
    private long _nextAckId;
    private volatile string? _closingReason;
    private TimeSpan _liveness = Timeout.InfiniteTimeSpan; // pingInterval + pingTimeout from the open packet
    private Task? _receiveLoop;

    private GatewayConnection(ClientWebSocket ws, ILogger log) => (_ws, _log) = (ws, log);

    public event Action<string, string>? ServerEvent;

    public Task<GatewayClose> Closed => _closed.Task;

    public static async Task<GatewayConnection> ConnectAsync(
        Uri gatewayUrl, DeviceCredential credential, ILogger log, CancellationToken ct, TimeSpan? connectTimeout = null)
    {
        var ws = new ClientWebSocket();
        var conn = new GatewayConnection(ws, log);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(connectTimeout ?? DefaultConnectTimeout);
        try
        {
            await ws.ConnectAsync(SocketIoPacket.WebSocketUri(gatewayUrl), timeout.Token).ConfigureAwait(false);
            await conn.HandshakeAsync(credential, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ws.Abort();
            ws.Dispose();
            throw new TimeoutException("gateway handshake did not complete in time");
        }
        catch
        {
            ws.Abort();
            ws.Dispose();
            throw;
        }

        conn._receiveLoop = Task.Run(conn.ReceiveLoopAsync);
        return conn;
    }

    private async Task HandshakeAsync(DeviceCredential credential, CancellationToken ct)
    {
        var opened = false;
        while (true)
        {
            var text = await ReceiveTextAsync(ct).ConfigureAwait(false)
                       ?? throw new GatewayClosedException("closed during the handshake");
            switch (SocketIoPacket.Decode(text))
            {
                case Frame.Open open when !opened:
                    opened = true;
                    _liveness = LivenessOf(open.HandshakeJson);
                    var auth = "{\"credential\":" + JsonEncodedString(credential.Value) + "}";
                    await SendAsync(SocketIoPacket.Connect(auth), ct).ConfigureAwait(false);
                    break;
                case Frame.Ping:
                    await SendAsync(SocketIoPacket.Pong, ct).ConfigureAwait(false);
                    break;
                case Frame.Connected when opened:
                    return;
                case Frame.ConnectError error:
                    throw new GatewayRefusedException(error.Message);
                case Frame.Close:
                    throw new GatewayClosedException("closed during the handshake");
            }
        }
    }

    public async Task<string> EmitAsync(string name, string bodyJson, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (_closed.Task.IsCompleted) throw new GatewayClosedException("gateway connection is closed");
        var id = Interlocked.Increment(ref _nextAckId);
        var ack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _acks[id] = ack;
        try
        {
            await SendAsync(SocketIoPacket.Event(name, bodyJson, id), ct).ConfigureAwait(false);
            return await ack.Task.WaitAsync(timeout ?? DefaultAckTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException)
        {
            throw new GatewayClosedException("gateway connection is closed");
        }
        finally
        {
            _acks.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var detail = "closed by the server";
        try
        {
            while (true)
            {
                string? text;
                using (var alive = CancellationTokenSource.CreateLinkedTokenSource(_life.Token))
                {
                    alive.CancelAfter(_liveness);
                    try
                    {
                        text = await ReceiveTextAsync(alive.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!_life.IsCancellationRequested)
                    {
                        // a half-open path (no ping, no RST): give up on it so the agent reconnects
                        detail = $"no ping from the server in {_liveness.TotalMilliseconds:0} ms";
                        _ws.Abort();
                        return;
                    }
                }
                if (text is null) break;
                switch (SocketIoPacket.Decode(text))
                {
                    case Frame.Ping:
                        await SendAsync(SocketIoPacket.Pong, _life.Token).ConfigureAwait(false);
                        break;
                    case Frame.Ack ack:
                        if (_acks.TryGetValue(ack.AckId, out var waiting))
                            waiting.TrySetResult(ack.Args.Count > 0 ? ack.Args[0] : "null");
                        break;
                    case Frame.Event e:
                        var body = e.Args.Count > 0 ? e.Args[0] : "null";
                        if (e.Name == "closing") _closingReason = ReasonOf(body);
                        Raise(e.Name, body);
                        break;
                    case Frame.Disconnect:
                    case Frame.Close:
                        detail = "disconnected by the server";
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
            detail = "closed by the agent";
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException)
        {
            detail = "transport lost: " + e.Message;
        }
        finally
        {
            Finish(detail);
        }
    }

    private void Raise(string name, string body)
    {
        try
        {
            ServerEvent?.Invoke(name, body);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Gateway event handler failed for {Event}", name);
        }
    }

    private void Finish(string detail)
    {
        if (!_closed.TrySetResult(new GatewayClose(_closingReason, detail))) return;
        foreach (var (_, waiting) in _acks) waiting.TrySetException(new GatewayClosedException(detail));
    }

    /// <returns>The next text message, or null when the socket closed.</returns>
    private async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    private async Task SendAsync(string frame, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ws.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Engine.IO: the server pings every pingInterval; no frame within pingInterval + pingTimeout means it is gone.</summary>
    private static TimeSpan LivenessOf(string handshakeJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(handshakeJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("pingInterval", out var i) && i.TryGetInt32(out var interval)
                && root.TryGetProperty("pingTimeout", out var t) && t.TryGetInt32(out var timeout)
                && interval > 0 && timeout > 0)
                return TimeSpan.FromMilliseconds(interval + (long)timeout);
        }
        catch (JsonException)
        {
            // keep the default
        }
        return TimeSpan.FromSeconds(45); // EIO 4 defaults (25 s + 20 s)
    }

    private static string? ReasonOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string JsonEncodedString(string value) =>
        "\"" + System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(value) + "\"";

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                // closing anyway
            }
        }
        _life.Cancel();
        if (_receiveLoop is not null)
        {
            try
            {
                await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _ws.Abort();
            }
        }
        Finish("closed by the agent");
        _ws.Dispose();
        _life.Dispose();
    }
}
