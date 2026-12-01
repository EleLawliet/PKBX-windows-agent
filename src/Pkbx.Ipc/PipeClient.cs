using System.IO.Pipes;

namespace Pkbx.Ipc;

/// <summary>
/// The shell's end of the pipe: connects (and reconnects, forever) to the service, raises every
/// <see cref="UiState"/> it receives, and sends a <see cref="Heartbeat"/> every 2 s while connected.
/// </summary>
public sealed class PipeClient(string name, TimeSpan? retryDelay = null, TimeSpan? heartbeatEvery = null) : IAsyncDisposable
{
    public static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _retry = retryDelay ?? TimeSpan.FromSeconds(1);
    private readonly TimeSpan _heartbeat = heartbeatEvery ?? DefaultHeartbeat;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private volatile NamedPipeClientStream? _pipe;
    private Task? _run;

    public event Action<UiState>? StateReceived;

    /// <summary>Raised with true on connect and false on disconnect.</summary>
    public event Action<bool>? ConnectionChanged;

    public bool IsConnected => _pipe is { IsConnected: true };

    public void Start() => _run ??= Task.Run(() => RunAsync(_stop.Token));

    /// <returns>False when not connected (the message is dropped: the service resends state on reconnect).</returns>
    public async Task<bool> SendAsync(IpcMessage message, CancellationToken ct)
    {
        if (_pipe is not { IsConnected: true } pipe) return false;
        try
        {
            await _write.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await PipeFraming.WriteAsync(pipe, message, ct).ConfigureAwait(false);
                return true;
            }
            finally
            {
                _write.Release();
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync((int)Math.Max(100, _retry.TotalMilliseconds), ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException or IOException or OperationCanceledException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                await Delay(_retry, ct).ConfigureAwait(false);
                continue;
            }

            _pipe = pipe;
            ConnectionChanged?.Invoke(true);
            using var connected = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeats = HeartbeatLoopAsync(connected.Token);
            try
            {
                using var reader = new StreamReader(pipe, leaveOpen: true);
                while (await PipeFraming.ReadAsync(reader, ct).ConfigureAwait(false) is { } message)
                    if (message is UiState state) StateReceived?.Invoke(state);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                // the service went away (restart, update): reconnect
            }
            finally
            {
                _pipe = null;
                await connected.CancelAsync().ConfigureAwait(false);
                await heartbeats.ConfigureAwait(false);
                await pipe.DisposeAsync().ConfigureAwait(false);
                ConnectionChanged?.Invoke(false);
            }
            await Delay(_retry, ct).ConfigureAwait(false);
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_heartbeat);
        try
        {
            do
            {
                await SendAsync(new Heartbeat(), ct).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // disconnected or stopping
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

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_pipe is { } pipe) await pipe.DisposeAsync().ConfigureAwait(false);
        if (_run is not null) await _run.ConfigureAwait(false);
        _stop.Dispose();
    }
}
