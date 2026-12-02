using System.Text.Json.Serialization;

namespace Pkbx.Ipc;

/// <summary>One line on the pipe between the service and the shell, tagged by <c>type</c>.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(UiState), "ui_state")]
[JsonDerivedType(typeof(Heartbeat), "heartbeat")]
[JsonDerivedType(typeof(UiStateRequest), "ui_state_request")]
[JsonDerivedType(typeof(LaunchedGame), "launched_game")]
[JsonDerivedType(typeof(ExtendRequest), "extend_request")]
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
    IReadOnlyList<int> ExtendOptions,
    bool SeeStaff,
    bool Online) : IpcMessage;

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

public sealed record GameItem(string Id, string Name);

// ---------------------------------------------------------------- shell → service

/// <summary>Sent by the shell every 2 s; more than 10 s without one is a <c>kiosk_removed</c> tamper.</summary>
public sealed record Heartbeat : IpcMessage;

/// <summary>Asks the service to send the current <see cref="UiState"/> again.</summary>
public sealed record UiStateRequest : IpcMessage;

public sealed record LaunchedGame(string GameId) : IpcMessage;

public sealed record ExtendRequest(int Minutes) : IpcMessage;

public sealed record StopRequest : IpcMessage;
