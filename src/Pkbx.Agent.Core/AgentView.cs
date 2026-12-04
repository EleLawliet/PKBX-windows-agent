using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

public enum AgentMode
{
    Starting,
    /// <summary>Showing a pairing code.</summary>
    Pairing,
    Locked,
    Unlocked,
    /// <summary>Auth refused or no trusted key: locked, "see staff".</summary>
    SeeStaff,
    UpdateRequired,
}

/// <summary>Everything the screens need, published on every change (the shell's UiState is built from it).</summary>
public sealed record AgentView(
    AgentMode Mode,
    LockState LockState,
    PairingCode? PairingCode,
    string? StationLabel,
    Screen? Screen,
    Strings? Strings,
    Brand? Brand,
    Qr? Qr,
    string? SessionId,
    DateTimeOffset? EndsAt,
    long OffsetMs,
    IReadOnlyList<Game> Games,
    /// <summary>The notices to show now, already filtered by <see cref="NoticeBoard.Visible"/>.</summary>
    IReadOnlyList<Notice> Notices,
    bool Online,
    bool Replaced)
{
    public static AgentView Initial { get; } = new(AgentMode.Starting, LockState.Locked, null, null, null, null, null,
        null, null, null, 0, [], [], false, false);
}

internal static class ModelMapping
{
    public static Strings? ToModel(this StringsDto? s) => s is null ? null : new Strings(s.Locale, s.Etag, s.Messages);

    public static Brand? ToModel(this BrandDto? b) => b is null
        ? null
        : new Brand(b.Etag, b.Name, b.LogoUrl,
            new BrandColors(b.Colors.Background, b.Colors.Foreground, b.Colors.Brand, b.Colors.BrandForeground,
                b.Colors.Header, b.Colors.HeaderForeground), b.Font);

    public static Games? ToModel(this GamesDto? g) =>
        g is null ? null : new Games(g.Etag, [.. g.Items.Select(i => new Game(i.Id, i.Name))], g.Complete);

    public static StringsDto ToDto(this Strings s) => new(s.Locale, s.Etag, s.Messages);

    public static BrandDto ToDto(this Brand b) => new(b.Etag, b.Name, b.LogoUrl,
        new BrandColorsDto(b.Colors.Background, b.Colors.Foreground, b.Colors.Brand, b.Colors.BrandForeground,
            b.Colors.Header, b.Colors.HeaderForeground), b.Font);

    public static GamesDto ToDto(this Games g) => new(g.Etag, [.. g.Items.Select(i => new GameDto(i.Id, i.Name))], g.Complete);
}
