namespace Pkbx.Agent.Shell.Rules;

public enum OverlayLook { Hidden, Full, Dimmed }

/// <summary>
/// The countdown overlay over the player's game: nothing until 5:00 are left, unless the server has
/// notices to show; then full colour for 6 s and dimmed after; full colour again for 6 s at 1:00 and
/// whenever the notices change. It never takes input (click-through).
/// </summary>
public static class OverlayPolicy
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LastMinute = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Flash = TimeSpan.FromSeconds(6);

    /// <param name="remaining">Time left on the server clock.</param>
    /// <param name="visibleFor">How long the overlay has been showing in this session.</param>
    public static OverlayLook Decide(TimeSpan remaining, TimeSpan visibleFor) =>
        Decide(remaining, visibleFor, hasNotices: false, sinceNoticesChanged: TimeSpan.MaxValue);

    /// <param name="hasNotices">Whether there are notices to show: the overlay shows them at any time left.</param>
    /// <param name="sinceNoticesChanged">How long since the set of notices last changed.</param>
    public static OverlayLook Decide(TimeSpan remaining, TimeSpan visibleFor, bool hasNotices, TimeSpan sinceNoticesChanged)
    {
        if (remaining <= TimeSpan.Zero) return OverlayLook.Hidden;
        var inWindow = remaining <= Window;
        if (!inWindow && !hasNotices) return OverlayLook.Hidden;
        if (hasNotices && sinceNoticesChanged < Flash) return OverlayLook.Full;
        if (inWindow && visibleFor < Flash) return OverlayLook.Full;
        if (remaining <= LastMinute && remaining > LastMinute - Flash) return OverlayLook.Full;
        return OverlayLook.Dimmed;
    }

    /// <summary><c>m:ss</c>, rounded up so it reads 0:00 only when time is really up.</summary>
    public static string Format(TimeSpan remaining)
    {
        var seconds = remaining <= TimeSpan.Zero ? 0 : (long)Math.Ceiling(remaining.TotalSeconds);
        return $"{seconds / 60}:{seconds % 60:00}";
    }
}
