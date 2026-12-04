using Pkbx.Agent.Shell.Rules;

namespace Pkbx.Agent.Shell.Tests;

public class OverlayPolicyTests
{
    private static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(10);

    [Theory]
    [InlineData(60.0)]
    [InlineData(5.01)]
    public void More_than_five_minutes_left_shows_nothing(double minutesLeft) =>
        Assert.Equal(OverlayLook.Hidden, OverlayPolicy.Decide(M(minutesLeft), visibleFor: TimeSpan.Zero));

    [Fact]
    public void At_five_minutes_it_appears_in_full_colour_for_six_seconds_then_dims()
    {
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(M(5), S(0)));
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(M(5) - S(5.9), S(5.9)));
        Assert.Equal(OverlayLook.Dimmed, OverlayPolicy.Decide(M(5) - S(6), S(6)));
        Assert.Equal(OverlayLook.Dimmed, OverlayPolicy.Decide(M(2), M(3)));
    }

    [Fact]
    public void The_last_minute_flashes_full_colour_again_for_six_seconds()
    {
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(M(1), M(4)));
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(M(1) - S(5), M(4) + S(5)));
        Assert.Equal(OverlayLook.Dimmed, OverlayPolicy.Decide(M(1) - S(7), M(4) + S(7)));
    }

    [Fact]
    public void A_session_that_starts_inside_the_window_gets_its_six_seconds_too()
    {
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(M(3), S(1)));
        Assert.Equal(OverlayLook.Dimmed, OverlayPolicy.Decide(M(3) - S(10), S(10)));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void Time_up_shows_nothing_the_lock_screen_takes_over(double minutesLeft) =>
        Assert.Equal(OverlayLook.Hidden, OverlayPolicy.Decide(M(minutesLeft), M(5)));

    [Theory]
    [InlineData(299.0, "4:59")]
    [InlineData(60.0, "1:00")]
    [InlineData(59.2, "1:00")]
    [InlineData(0.4, "0:01")]
    [InlineData(0.0, "0:00")]
    [InlineData(3725.0, "62:05")]
    public void Remaining_time_rounds_up_to_the_second(double seconds, string text) =>
        Assert.Equal(text, OverlayPolicy.Format(S(seconds)));

    // notices (2026-12-02): the overlay shows while there are any, flashing when they change

    [Fact]
    public void With_notices_the_overlay_shows_even_with_20_minutes_left()
    {
        Assert.NotEqual(OverlayLook.Hidden, OverlayPolicy.Decide(TimeSpan.FromMinutes(20), Long, true, Long));
    }

    [Fact]
    public void A_change_in_the_notices_shows_it_in_full_for_6_seconds_then_dimmed()
    {
        var left = TimeSpan.FromMinutes(20);
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(left, Long, true, TimeSpan.Zero));
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(left, Long, true, TimeSpan.FromSeconds(5.9)));
        Assert.Equal(OverlayLook.Dimmed, OverlayPolicy.Decide(left, Long, true, TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void Without_notices_nothing_shows_before_the_last_5_minutes()
    {
        Assert.Equal(OverlayLook.Hidden, OverlayPolicy.Decide(TimeSpan.FromMinutes(20), Long, false, Long));
        Assert.Equal(OverlayLook.Full, OverlayPolicy.Decide(TimeSpan.FromMinutes(4), TimeSpan.Zero, false, Long));
    }

    [Fact]
    public void Time_up_hides_it_even_with_notices()
    {
        Assert.Equal(OverlayLook.Hidden, OverlayPolicy.Decide(TimeSpan.Zero, Long, true, TimeSpan.Zero));
    }
}
