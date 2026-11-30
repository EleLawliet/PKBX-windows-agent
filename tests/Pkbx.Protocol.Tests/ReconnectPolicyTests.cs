namespace Pkbx.Protocol.Tests;

// Protocol §6: first retry uniform 0–1000 ms, then 1/2/4/8 s, then 10 s forever,
// every wait after the first multiplied by a factor in [0.8, 1.2]; reset only on an accepted hello.
public class ReconnectPolicyTests
{
    private static readonly long[] BaseMs = [1_000, 2_000, 4_000, 8_000, 10_000, 10_000, 10_000];

    [Fact]
    public void Waits_follow_the_schedule_with_jitter()
    {
        for (var seed = 0; seed < 200; seed++)
        {
            var policy = new ReconnectPolicy(new Random(seed));

            var first = policy.NextDelay().TotalMilliseconds;
            Assert.InRange(first, 0, 1_000);

            foreach (var b in BaseMs)
                Assert.InRange(policy.NextDelay().TotalMilliseconds, b * 0.8, b * 1.2);
        }
    }

    [Fact]
    public void The_longest_wait_is_12_seconds()
    {
        var policy = new ReconnectPolicy(new Random(1));
        for (var i = 0; i < 1_000; i++)
            Assert.True(policy.NextDelay() <= TimeSpan.FromSeconds(12));
    }

    [Fact]
    public void Jitter_and_first_wait_actually_spread()
    {
        var firsts = new List<double>();
        var tens = new List<double>();
        for (var seed = 0; seed < 500; seed++)
        {
            var policy = new ReconnectPolicy(new Random(seed));
            firsts.Add(policy.NextDelay().TotalMilliseconds);
            for (var i = 0; i < 4; i++) policy.NextDelay();
            tens.Add(policy.NextDelay().TotalMilliseconds);
        }

        Assert.True(firsts.Min() < 100 && firsts.Max() > 900);
        Assert.True(tens.Min() < 8_200 && tens.Max() > 11_800);
    }

    [Fact]
    public void Reset_starts_again_from_the_random_first_wait()
    {
        var policy = new ReconnectPolicy(new Random(7));
        for (var i = 0; i < 10; i++) policy.NextDelay();
        Assert.Equal(10, policy.Attempts);

        policy.Reset();

        Assert.Equal(0, policy.Attempts);
        Assert.InRange(policy.NextDelay().TotalMilliseconds, 0, 1_000);
        Assert.InRange(policy.NextDelay().TotalMilliseconds, 800, 1_200);
    }

    [Fact]
    public void Same_seed_same_waits()
    {
        var a = new ReconnectPolicy(new Random(42));
        var b = new ReconnectPolicy(new Random(42));
        for (var i = 0; i < 10; i++)
            Assert.Equal(a.NextDelay(), b.NextDelay());
    }
}
