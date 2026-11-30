namespace Pkbx.Protocol;

/// <summary>
/// Socket reconnect backoff (protocol §6): the first retry waits a uniformly random 0–1000 ms
/// (so a fleet does not reconnect in the same instant), then 1, 2, 4, 8 s and 10 s for every
/// retry after that, each multiplied by a random factor in [0.8, 1.2]. Reset only when a
/// <c>hello</c> is accepted.
/// </summary>
public sealed class ReconnectPolicy(Random random)
{
    private static readonly long[] StepsMs = [1_000, 2_000, 4_000, 8_000];
    private const long CapMs = 10_000;
    private const long FirstMaxMs = 1_000;
    private const double JitterMin = 0.8;
    private const double JitterSpan = 0.4;

    private readonly Lock _gate = new();
    private int _attempts;

    public ReconnectPolicy() : this(Random.Shared) { }

    /// <summary>Retries handed out since the last <see cref="Reset"/>.</summary>
    public int Attempts
    {
        get { lock (_gate) return _attempts; }
    }

    public TimeSpan NextDelay()
    {
        lock (_gate)
        {
            var n = _attempts++;
            if (n == 0)
                return TimeSpan.FromMilliseconds(random.NextDouble() * FirstMaxMs);

            var baseMs = n <= StepsMs.Length ? StepsMs[n - 1] : CapMs;
            return TimeSpan.FromMilliseconds(baseMs * (JitterMin + random.NextDouble() * JitterSpan));
        }
    }

    public void Reset()
    {
        lock (_gate) _attempts = 0;
    }
}
