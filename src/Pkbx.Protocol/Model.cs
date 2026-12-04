namespace Pkbx.Protocol;

// Domain view of a verified state (`StateResult`, protocol §4). Agent.Core maps the wire JSON
// into these types; nothing here depends on a JSON library. Port of core-protocol Model.kt.

public enum LockState { Locked, Unlocked, Unknown }

public enum CommandKind { None, Unlock, Extend, Lock, MoveIn, MoveOut, Revoke }

public enum Desired { Locked, Unlocked }

public sealed record Command(
    long Seq,
    CommandKind Kind,
    Desired Desired,
    string? SessionId,
    DateTimeOffset? EndsAt,
    string? Reason);

public enum ScreenMode { Locked, Pending, Unlocked, Hold, SeeStaff, UpdateRequired }

/// <summary>What the station shows: a mode plus a message key into <see cref="Strings"/> with its parameters.</summary>
public sealed record Screen(ScreenMode Mode, string Key, IReadOnlyDictionary<string, string> Params);

public sealed partial record Strings(string Locale, string Etag, IReadOnlyDictionary<string, string> Messages)
{
    /// <summary>
    /// Resolves <paramref name="key"/>, filling <c>{name}</c> placeholders in one pass: a value is
    /// never read again for placeholders (a staff message shows as written). Unknown names stay as
    /// they are. Falls back to the key itself.
    /// </summary>
    public string Render(string key, IReadOnlyDictionary<string, string>? parameters = null)
    {
        if (!Messages.TryGetValue(key, out var text)) return key;
        if (parameters is null) return text;
        return Placeholder().Replace(text, m => parameters.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\{(\w+)\}")]
    private static partial System.Text.RegularExpressions.Regex Placeholder();
}

public sealed record BrandColors(
    string Background,
    string Foreground,
    string Brand,
    string BrandForeground,
    string Header,
    string HeaderForeground);

public sealed record Brand(string Etag, string Name, string? LogoUrl, BrandColors Colors, string Font);

public sealed record Qr(string Token, DateTimeOffset ExpiresAt);

public sealed record Game(string Id, string Name);

public sealed record Games(string Etag, IReadOnlyList<Game> Items, bool Complete);

public enum NoticeLevel { Info, Warning }

/// <summary>
/// Something to show over the session (time running out, a short balance, the next booking, a staff
/// message): <see cref="Key"/> names a string in <see cref="Strings"/>, filled with <see cref="Params"/>.
/// Hidden at <see cref="ExpiresAt"/> on the server clock; no state comes then (protocol §5 rule 11).
/// </summary>
public sealed record Notice(
    string Id, string Key, IReadOnlyDictionary<string, string> Params, NoticeLevel Level, DateTimeOffset ExpiresAt);

public sealed record StateResult(
    string StationId,
    string DeviceId,
    string Kid,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string Nonce,
    DateTimeOffset ServerTime,
    Command Command,
    Qr? Qr,
    Screen Screen,
    Strings? Strings,
    Brand? Brand,
    Games? Games,
    IReadOnlyList<Notice> Notices,
    IReadOnlyList<string> ActiveKids,
    long Rev,
    string? GatewayUrl);

/// <summary>Who this device is once paired (from the signed <c>pair_result</c>).</summary>
public sealed record Identity(string DeviceId, string StationId);

/// <summary>Ack rejection reasons, as <c>AckPayload.reason</c>.</summary>
public enum RejectReason { Expired, Replayed, WrongStation, UnknownKey, BadSignature, StaleSeq }

/// <summary>Device auth failures (<c>error</c>) that mean "this device may no longer be paired".</summary>
public enum DeviceAuthError { Unauthorized, Revoked, RepairRequired, Malformed }

/// <summary>Protocol names of the model's enums. Unknown values read fail-closed.</summary>
public static class Wire
{
    public static string Of(LockState s) => s switch
    {
        LockState.Locked => "locked",
        LockState.Unlocked => "unlocked",
        _ => "unknown",
    };

    public static string Of(CommandKind k) => k switch
    {
        CommandKind.Unlock => "unlock",
        CommandKind.Extend => "extend",
        CommandKind.Lock => "lock",
        CommandKind.MoveIn => "move_in",
        CommandKind.MoveOut => "move_out",
        CommandKind.Revoke => "revoke",
        _ => "none",
    };

    public static string Of(ScreenMode m) => m switch
    {
        ScreenMode.Pending => "pending",
        ScreenMode.Unlocked => "unlocked",
        ScreenMode.Hold => "hold",
        ScreenMode.SeeStaff => "see_staff",
        ScreenMode.UpdateRequired => "update_required",
        _ => "locked",
    };

    public static string Of(RejectReason r) => r switch
    {
        RejectReason.Expired => "expired",
        RejectReason.Replayed => "replayed",
        RejectReason.WrongStation => "wrong_station",
        RejectReason.UnknownKey => "unknown_key",
        RejectReason.BadSignature => "bad_signature",
        _ => "stale_seq",
    };

    public static string Of(DeviceAuthError e) => e switch
    {
        DeviceAuthError.Revoked => "revoked",
        DeviceAuthError.RepairRequired => "repair_required",
        DeviceAuthError.Malformed => "malformed",
        _ => "unauthorized",
    };

    /// <summary>Unknown kinds read as <c>none</c>: they change nothing and are never acked as applied.</summary>
    public static CommandKind CommandKindOf(string? wire) => wire switch
    {
        "unlock" => CommandKind.Unlock,
        "extend" => CommandKind.Extend,
        "lock" => CommandKind.Lock,
        "move_in" => CommandKind.MoveIn,
        "move_out" => CommandKind.MoveOut,
        "revoke" => CommandKind.Revoke,
        _ => CommandKind.None,
    };

    /// <summary>Anything but <c>unlocked</c> means locked (fail closed).</summary>
    public static Desired DesiredOf(string? wire) => wire == "unlocked" ? Desired.Unlocked : Desired.Locked;

    /// <summary>Unknown modes read as <c>locked</c> (fail closed).</summary>
    public static ScreenMode ScreenModeOf(string? wire) => wire switch
    {
        "pending" => ScreenMode.Pending,
        "unlocked" => ScreenMode.Unlocked,
        "hold" => ScreenMode.Hold,
        "see_staff" => ScreenMode.SeeStaff,
        "update_required" => ScreenMode.UpdateRequired,
        _ => ScreenMode.Locked,
    };

    /// <summary>Unknown errors read as <c>unauthorized</c> (fail closed, keep reconnecting).</summary>
    public static DeviceAuthError AuthErrorOf(string? wire) => wire switch
    {
        "revoked" => DeviceAuthError.Revoked,
        "repair_required" => DeviceAuthError.RepairRequired,
        "malformed" => DeviceAuthError.Malformed,
        _ => DeviceAuthError.Unauthorized,
    };

    /// <summary><c>revoked</c> and <c>repair_required</c> mean pair again (once confirmed, §6).</summary>
    public static bool NeedsRepair(this DeviceAuthError e) =>
        e is DeviceAuthError.Revoked or DeviceAuthError.RepairRequired;
}
