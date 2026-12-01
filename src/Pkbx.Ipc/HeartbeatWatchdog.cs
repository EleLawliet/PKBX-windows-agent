namespace Pkbx.Ipc;

/// <summary>
/// Watches the shell's heartbeats: when none arrives for more than <paramref name="limit"/> while
/// <paramref name="armed"/> (paired), calls <paramref name="onGap"/> once per outage with the gap.
/// Time spent disarmed does not count; a shell that never connected counts from <see cref="Start"/>.
/// </summary>
public sealed class HeartbeatWatchdog(TimeProvider time, TimeSpan limit, Func<bool> armed, Action<TimeSpan> onGap) : IDisposable
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMilliseconds(500);

    private readonly Lock _gate = new();
    private long _lastBeat;
    private bool _fired;
    private ITimer? _timer;

    public void Start()
    {
        lock (_gate)
        {
            _lastBeat = time.GetTimestamp();
            _timer ??= time.CreateTimer(_ => Check(), null, CheckEvery, CheckEvery);
        }
    }

    public void Beat()
    {
        lock (_gate)
        {
            _lastBeat = time.GetTimestamp();
            _fired = false;
        }
    }

    private void Check()
    {
        TimeSpan gap;
        lock (_gate)
        {
            if (!armed())
            {
                _lastBeat = time.GetTimestamp(); // count from when it is armed again
                return;
            }
            gap = time.GetElapsedTime(_lastBeat);
            if (_fired || gap <= limit) return;
            _fired = true;
        }
        onGap(gap);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
