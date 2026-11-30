using Microsoft.Extensions.Time.Testing;

namespace Pkbx.Protocol.Tests;

public class ServerClockTests
{
    private static readonly DateTimeOffset ServerTime = DateTimeOffset.Parse("2026-11-23T18:00:00.000Z");

    [Fact]
    public void Without_a_server_time_the_offset_is_zero()
    {
        var time = new FakeTimeProvider(ServerTime);
        var clock = new ServerClock(time);

        Assert.Equal(0, clock.OffsetMs);
        Assert.Equal(ServerTime.ToUnixTimeMilliseconds(), clock.NowMs);
        Assert.Equal(ServerTime, clock.DeviceNow);
    }

    [Theory]
    [InlineData(25_000)]   // device clock 25 s fast
    [InlineData(-25_000)]  // device clock 25 s slow
    [InlineData(0)]
    public void Learnt_offset_puts_now_on_the_server_clock(long skewMs)
    {
        var time = new FakeTimeProvider(ServerTime.AddMilliseconds(skewMs));
        var clock = new ServerClock(time);

        clock.Learn(ServerTime);

        Assert.Equal(-skewMs, clock.OffsetMs);
        Assert.Equal(ServerTime.ToUnixTimeMilliseconds(), clock.NowMs);
        Assert.Equal(ServerTime, clock.Now);
        Assert.Equal(ServerTime.AddMilliseconds(skewMs), clock.DeviceNow);

        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(ServerTime.AddMinutes(10), clock.Now);
    }

    [Fact]
    public void Each_verified_server_time_replaces_the_offset()
    {
        var time = new FakeTimeProvider(ServerTime.AddSeconds(25));
        var clock = new ServerClock(time);
        clock.Learn(ServerTime);

        time.Advance(TimeSpan.FromSeconds(60));
        clock.Learn(ServerTime.AddSeconds(60).AddSeconds(3)); // server says 3 s more than the device thinks

        Assert.Equal(-22_000, clock.OffsetMs);
        Assert.Equal(ServerTime.AddSeconds(63), clock.Now);
    }

    [Fact]
    public void A_starting_offset_can_be_restored()
    {
        var time = new FakeTimeProvider(ServerTime);
        var clock = new ServerClock(time, offsetMs: -25_000);

        Assert.Equal(ServerTime.AddSeconds(-25), clock.Now);
    }
}
