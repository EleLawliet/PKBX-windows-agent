namespace Pkbx.Agent.Shell.Rules;

/// <summary>
/// Time left in a session, as the shell counts it. It reads the Windows clock once, when a state
/// arrives (with the service's fresh server offset), and from then on only the monotonic clock: a
/// clock step by w32time or by hand never locks the station early or late.
/// </summary>
public sealed class Countdown
{
    private readonly TimeSpan _remainingAtStart;
    private readonly long _startTimestamp;
    private readonly long _frequency;

    private Countdown(TimeSpan remainingAtStart, long startTimestamp, long frequency) =>
        (_remainingAtStart, _startTimestamp, _frequency) = (remainingAtStart, startTimestamp, frequency);

    /// <param name="timestamp">A monotonic timestamp (Stopwatch.GetTimestamp) taken with <paramref name="wallNow"/>.</param>
    public static Countdown Start(DateTimeOffset endsAt, long offsetMs, DateTimeOffset wallNow, long timestamp, long frequency) =>
        new(endsAt - wallNow.AddMilliseconds(offsetMs), timestamp, frequency);

    public TimeSpan Remaining(long timestampNow) =>
        _remainingAtStart - TimeSpan.FromSeconds((timestampNow - _startTimestamp) / (double)_frequency);
}
