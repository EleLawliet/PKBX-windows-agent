using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests.Fakes;

/// <summary>Plays pkbx's side of the signatures: a platform key that signs keysets, pair results and states.</summary>
public sealed class FakePlatform
{
    public const string DeviceId = "dev_1";
    public const string StationId = "st_1";

    public FakePlatform(string kid = "k1") => (Kid, Key) = (kid, DeviceKey.Generate());

    public string Kid { get; }
    public DeviceKey Key { get; }
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-11-23T18:00:00Z");

    /// <summary>When set, the server clock follows this time provider (plus <see cref="SkewMs"/>).</summary>
    public TimeProvider? Time { get; set; }
    public long SkewMs { get; set; }

    public DateTimeOffset Now
    {
        get => Time is null ? _now : Time.GetUtcNow().AddMilliseconds(SkewMs);
        set => _now = value;
    }
    public long Rev { get; set; } = 1;
    private int _nonce;

    public SignedKeysetDto Keyset(params FakePlatform[] signers)
    {
        var payload = DeviceJson.Serialize(new KeysetPayloadDto(Now, [new KeysetKeyDto(Kid, Key.PublicKey, Now.AddDays(-1), null)]));
        var by = signers.Length == 0 ? [this] : signers;
        return new SignedKeysetDto(payload,
            [.. by.Select(s => new KeysetSignatureDto(s.Kid, new EnvelopeSigner(s.Key).Seal(EnvelopeType.Keyset, s.Kid, payload).Sig))]);
    }

    public EnvelopeDto PairResult(string? gatewayUrl = "https://devices.pkbx.test", EnvelopeType? signAs = null, DeviceKey? signWith = null)
    {
        var payload = DeviceJson.Serialize(new PairResultDto(DeviceId, StationId, "ar_1", "PC 3", Now, NextNonce(),
            Now, Now.AddSeconds(30), gatewayUrl));
        return EnvelopeDto.From(new EnvelopeSigner(signWith ?? Key).Seal(signAs ?? EnvelopeType.PairResult, Kid, payload));
    }

    /// <summary>A whole state as the server builds it.</summary>
    public StateResultDto State(
        long cmdSeq = 0,
        string kind = "none",
        string desired = "locked",
        string? sessionId = null,
        DateTimeOffset? endsAt = null,
        string screen = "locked",
        QrDto? qr = null,
        GamesDto? games = null,
        IReadOnlyList<NoticeDto>? notices = null,
        string? gatewayUrl = "https://devices.pkbx.test",
        long? rev = null,
        string deviceId = DeviceId) =>
        new(StationId, deviceId, Kid, Now, Now.AddSeconds(30), NextNonce(), Now,
            new CommandDto(cmdSeq, kind, desired, sessionId, endsAt, null),
            qr, new ScreenDto(screen, "screen." + screen, new Dictionary<string, System.Text.Json.JsonElement>()),
            [Kid], rev ?? Rev, gatewayUrl, Games: games, Notices: notices);

    public Envelope Seal(StateResultDto state, EnvelopeType type, DeviceKey? signWith = null) =>
        new EnvelopeSigner(signWith ?? Key).Seal(type, Kid, DeviceJson.Serialize(state));

    private string NextNonce() => Base64Url.Encode(BitConverter.GetBytes(++_nonce));
}
