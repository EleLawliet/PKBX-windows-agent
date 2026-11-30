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

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void Changing_the_windows_clock_moves_device_time_but_not_server_time(int hours)
    {
        var time = new WallClockTime(ServerTime.AddSeconds(25));
        var clock = new ServerClock(time);
        clock.Learn(ServerTime);

        time.Advance(TimeSpan.FromMinutes(5));
        time.ShiftWallClock(TimeSpan.FromHours(hours));

        Assert.Equal(ServerTime.AddMinutes(5), clock.Now);
        Assert.Equal(ServerTime.AddSeconds(25).AddMinutes(5).AddHours(hours), clock.DeviceNow);
        Assert.Equal(clock.NowMs - clock.DeviceNowMs, clock.OffsetMs);

        clock.Learn(ServerTime.AddMinutes(5)); // the next state agrees: nothing moves
        Assert.Equal(ServerTime.AddMinutes(5), clock.Now);
    }

    [Fact]
    public void Before_learning_server_time_is_anchored_at_start_too()
    {
        var time = new WallClockTime(ServerTime);
        var clock = new ServerClock(time, offsetMs: 1_000);

        time.ShiftWallClock(TimeSpan.FromHours(2));

        Assert.Equal(ServerTime.AddSeconds(1), clock.Now);
    }

    [Fact]
    public void A_starting_offset_can_be_restored()
    {
        var time = new FakeTimeProvider(ServerTime);
        var clock = new ServerClock(time, offsetMs: -25_000);

        Assert.Equal(ServerTime.AddSeconds(-25), clock.Now);
    }
}
