namespace Pkbx.Agent.Shell.Rules;

public enum OverlayLook { Hidden, Full, Dimmed }

/// <summary>
/// The countdown overlay over the player's game: nothing until 5:00 are left; then full colour for
/// 6 s and dimmed after; full colour again for 6 s at 1:00. It never takes input (click-through).
/// </summary>
public static class OverlayPolicy
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LastMinute = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Flash = TimeSpan.FromSeconds(6);

    /// <param name="remaining">Time left on the server clock.</param>
    /// <param name="visibleFor">How long the overlay has been showing in this session.</param>
    public static OverlayLook Decide(TimeSpan remaining, TimeSpan visibleFor)
    {
        if (remaining <= TimeSpan.Zero || remaining > Window) return OverlayLook.Hidden;
        if (visibleFor < Flash) return OverlayLook.Full;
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
