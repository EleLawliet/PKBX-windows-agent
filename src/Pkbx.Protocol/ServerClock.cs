namespace Pkbx.Protocol;

/// <summary>
/// Keeps the offset between the device clock and the server's (protocol §5 rule 2):
/// <c>serverNow = deviceNow + offset</c>, with <c>offset = serverTime − deviceNow</c> taken from the
/// last verified state. Session ends are compared against server time, so a wrong PC clock
/// neither shortens nor stretches a paid session. <c>sentAt</c> uses <see cref="DeviceNow"/>.
/// </summary>
public sealed class ServerClock(TimeProvider time, long offsetMs = 0)
{
    private long _offsetMs = offsetMs;

    public long OffsetMs => Interlocked.Read(ref _offsetMs);

    public DateTimeOffset DeviceNow => time.GetUtcNow();
    public long DeviceNowMs => DeviceNow.ToUnixTimeMilliseconds();

    public long NowMs => DeviceNowMs + OffsetMs;
    public DateTimeOffset Now => DateTimeOffset.FromUnixTimeMilliseconds(NowMs);

    /// <summary>Learns the offset from the <c>serverTime</c> of a verified message.</summary>
    public void Learn(DateTimeOffset serverTime) =>
        Interlocked.Exchange(ref _offsetMs, serverTime.ToUnixTimeMilliseconds() - DeviceNowMs);
}
