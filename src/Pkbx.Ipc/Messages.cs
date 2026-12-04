using System.Text.Json.Serialization;

namespace Pkbx.Ipc;

/// <summary>One line on the pipe between the service and the shell, tagged by <c>type</c>.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(UiState), "ui_state")]
[JsonDerivedType(typeof(Heartbeat), "heartbeat")]
[JsonDerivedType(typeof(UiStateRequest), "ui_state_request")]
[JsonDerivedType(typeof(LaunchedGame), "launched_game")]
[JsonDerivedType(typeof(StopRequest), "stop_request")]
public abstract record IpcMessage;

// ---------------------------------------------------------------- service → shell

/// <summary>
/// Everything the shell draws, with texts already resolved by the service. The shell holds no
/// protocol logic: it renders the latest <see cref="UiState"/> and counts down to <see cref="EndsAt"/>
/// on the server clock (device clock + <see cref="OffsetMs"/>).
/// </summary>
public sealed record UiState(
    string Mode,
    bool Locked,
    string? Title,
    string? Body,
    string? StationLabel,
    string? PairingCode,
    BrandInfo? Brand,
    QrInfo? Qr,
    string? SessionId,
    DateTimeOffset? EndsAt,
    long OffsetMs,
    IReadOnlyList<GameItem> Games,
    IReadOnlyList<NoticeItem> Notices,
    bool SeeStaff,
    bool Online) : IpcMessage;

/// <summary>
/// A server notice, already rendered: <see cref="Level"/> is <c>info</c> or <c>warning</c> (shown more
/// prominently), <see cref="Hint"/> an optional second line. Plain text: the shell never parses it.
/// </summary>
public sealed record NoticeItem(string Id, string Level, string Text, string? Hint);

public sealed record BrandInfo(
    string Name,
    string? LogoUrl,
    string Background,
    string Foreground,
    string Brand,
    string BrandForeground,
    string Header,
    string HeaderForeground,
    string? Font);

/// <summary>The QR to draw: <see cref="Url"/> when the service has a check-in URL template, else the bare token.</summary>
public sealed record QrInfo(string Token, DateTimeOffset ExpiresAt, string? Url = null);

/// <summary>
/// A game the launcher shows, with how to start it from the arena's catalog (<c>games.json</c>, which
/// only the service can read): an absolute executable path or a store URI, and for store games the
/// executables to close on lock.
/// </summary>
public sealed record GameItem(
    string Id,
    string Name,
    string? Launch = null,
    string? Args = null,
    string? WorkingDir = null,
    IReadOnlyList<string>? CloseOnLock = null);

// ---------------------------------------------------------------- shell → service

/// <summary>Sent by the shell every 2 s; more than 10 s without one is a <c>kiosk_removed</c> tamper.</summary>
public sealed record Heartbeat : IpcMessage;

/// <summary>Asks the service to send the current <see cref="UiState"/> again.</summary>
public sealed record UiStateRequest : IpcMessage;

public sealed record LaunchedGame(string GameId) : IpcMessage;

public sealed record StopRequest : IpcMessage;
