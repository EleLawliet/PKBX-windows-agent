using System.Text.Json;
using System.Text.Json.Serialization;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Dto;

// Wire shapes of the device API (protocol.md §2, §4, §7; schemas.ts in pkbx).
// Optional fields are omitted when null; fields the schema marks nullable-but-present
// carry JsonIgnore(Never) so a null is written as null.

public static class AgentInfo
{
    public const string Platform = "windows";
    public const string Version = "0.1.0";
}

public sealed record EnvelopeDto(int V, string Kid, string Payload, string Sig)
{
    public static EnvelopeDto From(Envelope e) => new(e.V, e.Kid, e.Payload, e.Sig);
    public Envelope ToEnvelope() => new(V, Kid, Payload, Sig);
}

// ---- pairing ----

public sealed record PairStartRequest(string PublicKey, string CredentialHash, string Platform, string AgentVersion);

public sealed record PairStartResponse(string PairingId, string Code, DateTimeOffset ExpiresAt, long PollMs);

public sealed record PairStatusPayload(string PairingId, DateTimeOffset SentAt);

public sealed record KeysetSignatureDto(string Kid, string Sig);

public sealed record SignedKeysetDto(string Payload, IReadOnlyList<KeysetSignatureDto> Sigs)
{
    public IReadOnlyList<KeysetSignature> ToSignatures() => [.. Sigs.Select(s => new KeysetSignature(s.Kid, s.Sig))];
}

public sealed record KeysetKeyDto(
    string Kid,
    string PublicKey,
    DateTimeOffset SigningFrom,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? RetiresAt);

public sealed record KeysetPayloadDto(DateTimeOffset IssuedAt, IReadOnlyList<KeysetKeyDto> Keys)
{
    public IReadOnlyDictionary<string, string> ToKeyMap() => Keys.ToDictionary(k => k.Kid, k => k.PublicKey);
}

/// <summary><c>{ status: "pending", expiresAt } | { status: "expired" } | { status: "paired", result, keyset }</c>.</summary>
public sealed record PairStatusResponse(
    string Status,
    DateTimeOffset? ExpiresAt = null,
    EnvelopeDto? Result = null,
    SignedKeysetDto? Keyset = null);

public sealed record PairResultDto(
    string DeviceId,
    string StationId,
    string ArenaId,
    string StationLabel,
    DateTimeOffset ServerTime,
    string Nonce,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? GatewayUrl);

// ---- device → server payloads ----

public sealed record SyncPayload(
    string DeviceId,
    string StationId,
    long Seq,
    DateTimeOffset SentAt,
    string AgentVersion,
    string LockState,
    string? Platform = null,
    long? AppliedCmdSeq = null,
    string? StringsEtag = null,
    string? KeysetEtag = null,
    string? BrandEtag = null,
    string? GamesEtag = null)
{
    // Property order on the wire: platform sits before lockState, as the reference agent sends it.
    [JsonPropertyOrder(-1)] public string DeviceId { get; init; } = DeviceId;
    [JsonPropertyOrder(-1)] public string StationId { get; init; } = StationId;
    [JsonPropertyOrder(-1)] public long Seq { get; init; } = Seq;
    [JsonPropertyOrder(-1)] public DateTimeOffset SentAt { get; init; } = SentAt;
    [JsonPropertyOrder(-1)] public string AgentVersion { get; init; } = AgentVersion;
    [JsonPropertyOrder(-1)] public string? Platform { get; init; } = Platform;
}

public sealed record PollPayload(
    string DeviceId,
    string StationId,
    long Seq,
    DateTimeOffset SentAt,
    string AgentVersion,
    string LockState,
    string? StringsEtag = null,
    string? KeysetEtag = null,
    string? BrandEtag = null,
    string? GamesEtag = null);

public sealed record AckPayload(
    string DeviceId,
    string StationId,
    long Seq,
    DateTimeOffset SentAt,
    long CmdSeq,
    string Result,
    string LockState,
    string? Reason = null)
{
    // reason goes before lockState on the wire, as in AckPayload of schemas.ts.
    [JsonPropertyOrder(1)] public string LockState { get; init; } = LockState;
}

public sealed record ReportPayload(
    string DeviceId,
    string StationId,
    long Seq,
    DateTimeOffset SentAt,
    DateTimeOffset OccurredAt,
    ReportBody Body);

public static class TamperSignal
{
    public const string HeartbeatGap = "heartbeat_gap";
    public const string ClockSkew = "clock_skew";
    public const string UnlockedWithoutSession = "unlocked_without_session";
    public const string TvInputChanged = "tv_input_changed";
    public const string KioskRemoved = "kiosk_removed";
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(UsageBody), "usage")]
[JsonDerivedType(typeof(StopBody), "stop")]
[JsonDerivedType(typeof(TamperBody), "tamper")]
[JsonDerivedType(typeof(VersionBody), "version")]
[JsonDerivedType(typeof(GameLaunchedBody), "game_launched")]
public abstract record ReportBody;

public sealed record UsageBody(string SessionId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, bool Offline) : ReportBody;

public sealed record StopBody(string SessionId) : ReportBody;

public sealed record TamperBody(string Signal, long? GapMs = null) : ReportBody;

public sealed record VersionBody(string AgentVersion, string Os) : ReportBody;

public sealed record GameLaunchedBody(string SessionId, string GameId) : ReportBody;

public sealed record ReportsRequest(IReadOnlyList<EnvelopeDto> Reports);

public sealed record ReportResultDto(long Seq, string Status, string? Reason = null);

public sealed record ReportsResponse(IReadOnlyList<ReportResultDto> Results);

public sealed record OkResponse(bool Ok);

/// <summary>Every socket acknowledgement: <c>{ ok: true, ... }</c> or <c>{ ok: false, error }</c> (protocol §4).</summary>
public sealed record SocketReply(
    bool Ok,
    string? Error = null,
    EnvelopeDto? Result = null,
    SignedKeysetDto? Keyset = null,
    string? KeysetEtag = null,
    IReadOnlyList<ReportResultDto>? Results = null);

/// <summary>Body of the socket <c>closing</c> event.</summary>
public sealed record ClosingDto(string Reason);

public sealed record ErrorResponse(string Error, string? Message = null);

// ---- server → device ----

/// <summary>HTTP poll answer, and the body of a socket <c>state</c> push / <c>hello</c>/<c>sync</c> reply.</summary>
public sealed record StateResponse(EnvelopeDto Result, SignedKeysetDto? Keyset = null, string? KeysetEtag = null);

public sealed record CommandDto(
    long Seq,
    string Kind,
    string Desired,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? SessionId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? EndsAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Reason);

public sealed record QrDto(string Token, DateTimeOffset ExpiresAt);

public sealed record ScreenDto(string Mode, string Key, IReadOnlyDictionary<string, JsonElement> Params);

public sealed record StringsDto(string Locale, string Etag, IReadOnlyDictionary<string, string> Messages);

public sealed record BrandColorsDto(
    string Background, string Foreground, string Brand, string BrandForeground, string Header, string HeaderForeground);

public sealed record BrandDto(
    string Etag,
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LogoUrl,
    BrandColorsDto Colors,
    string Font);

public sealed record GameDto(string Id, string Name);

public sealed record NoticeDto(
    string Id, string Key, IReadOnlyDictionary<string, JsonElement> Params, string Level, DateTimeOffset ExpiresAt);

public sealed record GamesDto(string Etag, IReadOnlyList<GameDto> Items, bool Complete);

public sealed record StateResultDto(
    string StationId,
    string DeviceId,
    string Kid,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string Nonce,
    DateTimeOffset ServerTime,
    CommandDto Command,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] QrDto? Qr,
    ScreenDto Screen,
    IReadOnlyList<string> ActiveKids,
    long Rev,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? GatewayUrl,
    StringsDto? Strings = null,
    BrandDto? Brand = null,
    GamesDto? Games = null,
    IReadOnlyList<NoticeDto>? Notices = null)
{
    public StateResult ToModel() => new(
        StationId, DeviceId, Kid, IssuedAt, ExpiresAt, Nonce, ServerTime,
        new Command(Command.Seq, Wire.CommandKindOf(Command.Kind), Wire.DesiredOf(Command.Desired),
            Command.SessionId, Command.EndsAt, Command.Reason),
        Qr is null ? null : new Qr(Qr.Token, Qr.ExpiresAt),
        new Screen(Wire.ScreenModeOf(Screen.Mode), Screen.Key,
            Screen.Params.ToDictionary(p => p.Key, p => ParamText(p.Value))),
        Strings is null ? null : new Strings(Strings.Locale, Strings.Etag, Strings.Messages),
        Brand is null ? null : new Brand(Brand.Etag, Brand.Name, Brand.LogoUrl,
            new BrandColors(Brand.Colors.Background, Brand.Colors.Foreground, Brand.Colors.Brand,
                Brand.Colors.BrandForeground, Brand.Colors.Header, Brand.Colors.HeaderForeground),
            Brand.Font),
        Games is null ? null : new Games(Games.Etag, [.. Games.Items.Select(g => new Game(g.Id, g.Name))], Games.Complete),
        [.. (Notices ?? []).Select(n => new Notice(n.Id, n.Key, n.Params.ToDictionary(p => p.Key, p => ParamText(p.Value)),
            // an unknown level must not reject the whole state (and keep the player locked): show it plainly
            n.Level == "warning" ? NoticeLevel.Warning : NoticeLevel.Info, n.ExpiresAt))],
        ActiveKids, Rev, GatewayUrl);

    // params values are strings or numbers (schemas.ts); keep numbers as their JSON text.
    private static string ParamText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.GetRawText(),
        _ => throw new JsonException($"params value of kind {value.ValueKind}"),
    };
}
