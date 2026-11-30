namespace Pkbx.Protocol;

/// <summary>
/// The server clock as the device knows it (protocol §5 rule 2). Each verified <c>serverTime</c>
/// is an anchor; server time now is that anchor plus the time elapsed since, measured on the
/// monotonic clock. So a wrong PC clock, or one changed by hand mid-session, neither shortens nor
/// stretches a paid session. <see cref="DeviceNow"/> is the PC's own clock, for <c>sentAt</c>.
/// </summary>
public sealed class ServerClock
{
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private long _anchorServerMs;
    private long _anchorTimestamp;

    /// <param name="offsetMs">A previously learnt <c>serverTime − deviceNow</c>, used until the first <see cref="Learn"/>.</param>
    public ServerClock(TimeProvider time, long offsetMs = 0)
    {
        _time = time;
        _anchorTimestamp = time.GetTimestamp();
        _anchorServerMs = time.GetUtcNow().ToUnixTimeMilliseconds() + offsetMs;
    }

    public DateTimeOffset DeviceNow => _time.GetUtcNow();
    public long DeviceNowMs => DeviceNow.ToUnixTimeMilliseconds();

    public long NowMs
    {
        get
        {
            lock (_gate)
                return _anchorServerMs + (long)_time.GetElapsedTime(_anchorTimestamp).TotalMilliseconds;
        }
    }

    public DateTimeOffset Now => DateTimeOffset.FromUnixTimeMilliseconds(NowMs);

    /// <summary><c>serverNow − deviceNow</c>: what to persist, and how far the PC clock is off.</summary>
    public long OffsetMs => NowMs - DeviceNowMs;

    /// <summary>Anchors server time on the <c>serverTime</c> of a verified message.</summary>
    public void Learn(DateTimeOffset serverTime)
    {
        lock (_gate)
        {
            _anchorTimestamp = _time.GetTimestamp();
            _anchorServerMs = serverTime.ToUnixTimeMilliseconds();
        }
    }
}
