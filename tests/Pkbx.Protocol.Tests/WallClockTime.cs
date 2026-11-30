using Microsoft.Extensions.Time.Testing;

namespace Pkbx.Protocol.Tests;

/// <summary>
/// A fake clock where the wall clock (what a user can change in Windows) and the monotonic
/// clock (what timers and elapsed time follow) can drift apart, as they do on a real PC.
/// </summary>
public sealed class WallClockTime(DateTimeOffset start) : FakeTimeProvider(start)
{
    private TimeSpan _wallShift;

    /// <summary>Someone changed the Windows clock: only <see cref="GetUtcNow"/> moves.</summary>
    public void ShiftWallClock(TimeSpan by) => _wallShift += by;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _wallShift;

    // The monotonic clock ignores the wall shift.
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => base.GetUtcNow().UtcTicks;
}

public class WallClockTimeTests
{
    [Fact]
    public void Shifting_the_wall_clock_moves_neither_timers_nor_timestamps()
    {
        var time = new WallClockTime(DateTimeOffset.Parse("2026-11-23T18:00:00Z"));
        var fired = false;
        using var timer = time.CreateTimer(_ => fired = true, null, TimeSpan.FromMinutes(1), Timeout.InfiniteTimeSpan);
        var ts = time.GetTimestamp();

        time.ShiftWallClock(TimeSpan.FromHours(1));

        Assert.False(fired);
        Assert.Equal(TimeSpan.Zero, time.GetElapsedTime(ts));
        Assert.Equal(DateTimeOffset.Parse("2026-11-23T19:00:00Z"), time.GetUtcNow());

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(fired);
        Assert.Equal(TimeSpan.FromMinutes(1), time.GetElapsedTime(ts));
    }
}
