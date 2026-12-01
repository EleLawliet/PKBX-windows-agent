using System.Collections.Concurrent;
using System.IO.Pipes;

namespace Pkbx.Ipc;

/// <summary>
/// The service's end of the pipe: accepts shell connections, sends each one the latest
/// <see cref="UiState"/> on connect and on every <see cref="Publish"/>, and raises what the shell sends.
/// The <paramref name="createPipe"/> factory is where the Windows ACL goes (SYSTEM + kiosk user).
/// </summary>
public sealed class PipeServer(string name, Func<string, NamedPipeServerStream>? createPipe = null) : IAsyncDisposable
{
    public const string DefaultName = "pkbx-agent";

    private readonly Func<string, NamedPipeServerStream> _createPipe = createPipe ?? DefaultPipe;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Connection, byte> _connections = new();
    private UiState? _latest;
    private Task? _accept;

    /// <summary>Raised on the reading thread for every message a shell sends (heartbeats included).</summary>
    public event Action<IpcMessage>? MessageReceived;

    /// <summary>Raised when a shell connects or disconnects, with the number connected.</summary>
    public event Action<int>? ClientsChanged;

    public int ClientCount => _connections.Count;

    public static NamedPipeServerStream DefaultPipe(string name) => new(name, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    public void Start() => _accept ??= Task.Run(() => AcceptLoopAsync(_stop.Token));

    /// <summary>Remembers <paramref name="state"/> and sends it to every connected shell.</summary>
    public void Publish(UiState state)
    {
        Volatile.Write(ref _latest, state);
        foreach (var c in _connections.Keys) _ = c.SendAsync(state);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = _createPipe(name);
            }
            catch (IOException)
            {
                // all instances busy or the name is held by someone else: try again shortly
                await Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                continue;
            }
            var connection = new Connection(this, pipe, ct);
            _connections[connection] = 0;
            ClientsChanged?.Invoke(_connections.Count);
            _ = connection.RunAsync();
        }
    }

    private static async Task Delay(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    private void Closed(Connection connection)
    {
        if (_connections.TryRemove(connection, out _)) ClientsChanged?.Invoke(_connections.Count);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var c in _connections.Keys) await c.DisposeAsync().ConfigureAwait(false);
        if (_accept is not null)
        {
            try
            {
                await _accept.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        }
        _stop.Dispose();
    }

    private sealed class Connection(PipeServer server, NamedPipeServerStream pipe, CancellationToken ct) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _write = new(1, 1);

        public async Task RunAsync()
        {
            try
            {
                if (Volatile.Read(ref server._latest) is { } latest) await SendAsync(latest).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                while (!ct.IsCancellationRequested && await PipeFraming.ReadAsync(reader, ct).ConfigureAwait(false) is { } message)
                {
                    if (message is UiStateRequest && Volatile.Read(ref server._latest) is { } current)
                        await SendAsync(current).ConfigureAwait(false);
                    try
                    {
                        server.MessageReceived?.Invoke(message);
                    }
                    catch (Exception)
                    {
                        // a listener's failure must not drop the shell
                    }
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                // the shell went away, or sent garbage: drop it, it reconnects
            }
            finally
            {
                server.Closed(this);
                await DisposeAsync().ConfigureAwait(false);
            }
        }

        public async Task SendAsync(IpcMessage message)
        {
            try
            {
                await _write.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await PipeFraming.WriteAsync(pipe, message, ct).ConfigureAwait(false);
                }
                finally
                {
                    _write.Release();
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // the reader notices and drops the connection
            }
        }

        public async ValueTask DisposeAsync() => await pipe.DisposeAsync().ConfigureAwait(false);
    }
}
