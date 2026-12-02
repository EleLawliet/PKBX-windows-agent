using Pkbx.Agent.Shell.Rules;

namespace Pkbx.Agent.Shell.Tests;

public class CountdownTests
{
    private const long Frequency = 1_000; // 1 tick = 1 ms
    private static readonly DateTimeOffset Wall = DateTimeOffset.Parse("2026-11-23T18:00:00Z");

    [Fact]
    public void Time_left_is_taken_on_the_server_clock_when_the_state_arrives()
    {
        // the PC is 25 s slow: server now = wall + 25 s, so 10 min on the server clock is 9:35 from the wall
        var c = Countdown.Start(endsAt: Wall.AddMinutes(10), offsetMs: 25_000, wallNow: Wall, timestamp: 0, frequency: Frequency);
        Assert.Equal(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(25), c.Remaining(0));
    }

    [Fact]
    public void After_that_it_counts_on_the_monotonic_clock_so_a_windows_clock_step_changes_nothing()
    {
        var c = Countdown.Start(Wall.AddMinutes(10), 0, Wall, timestamp: 5_000, frequency: Frequency);
        // 60 s pass for real; meanwhile Windows steps its clock +2 min (w32time, or a hand change): not an input
        Assert.Equal(TimeSpan.FromMinutes(9), c.Remaining(65_000));
    }

    [Fact]
    public void It_runs_out_and_stays_out()
    {
        var c = Countdown.Start(Wall.AddSeconds(3), 0, Wall, 0, Frequency);
        Assert.True(c.Remaining(3_000) <= TimeSpan.Zero);
        Assert.True(c.Remaining(10_000) < TimeSpan.Zero);
    }
}
