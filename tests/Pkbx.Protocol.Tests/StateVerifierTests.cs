namespace Pkbx.Protocol.Tests;

// Protocol §5 rule 3, plus the validator cases of TrustAndValidationTest.kt that still apply.
// Order: unknown kid → bad signature → result.kid → station → expired (+5 s) → nonce (120 s)
// → stale rev (ignore, no ack) → stale command (apply the rest).
public class StateVerifierTests
{
    private const long T0 = 1_800_000_000_000; // device clock, ms
    private static readonly Identity Me = new("dev_1", "st_1");

    private readonly DeviceKey _k1 = DeviceKey.Generate();
    private readonly DeviceKey _other = DeviceKey.Generate();
    private readonly TrustedKeys _trusted;
    private readonly Dictionary<string, StateResult> _byPayload = [];
    private readonly StateVerifier _verifier = new(Ed25519Verifier.Instance);

    public StateVerifierTests() =>
        _trusted = new TrustedKeys(new Dictionary<string, string> { ["k1"] = _k1.PublicKey }, "e1");

    private static StateResult Result(
        long cmdSeq = 1,
        CommandKind kind = CommandKind.Unlock,
        string? nonce = null,
        long rev = 1,
        long expiresAtMs = T0 + 30_000,
        string deviceId = "dev_1",
        string stationId = "st_1",
        string kid = "k1") =>
        new(
            StationId: stationId, DeviceId: deviceId, Kid: kid,
            IssuedAt: DateTimeOffset.FromUnixTimeMilliseconds(T0),
            ExpiresAt: DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMs),
            Nonce: nonce ?? $"n{cmdSeq}-{rev}",
            ServerTime: DateTimeOffset.FromUnixTimeMilliseconds(T0),
            NextPollMs: 600_000,
            Command: new Command(cmdSeq, kind, Desired.Unlocked, "ses_1",
                DateTimeOffset.FromUnixTimeMilliseconds(T0 + 3_600_000), null),
            ExtendOffer: null, Qr: null,
            Screen: new Screen(ScreenMode.Unlocked, "k", new Dictionary<string, string>()),
            Strings: null, Brand: null, Games: null, ActiveKids: ["k1"], Rev: rev, GatewayUrl: null);

    private Envelope Seal(StateResult r, DeviceKey? key = null, string envKid = "k1", EnvelopeType? type = null)
    {
        var payload = $$"""{"nonce":"{{r.Nonce}}","id":{{_byPayload.Count}}}""";
        _byPayload[payload] = r;
        return new EnvelopeSigner(key ?? _k1).Seal(type ?? EnvelopeType.State, envKid, payload);
    }

    private VerifyOutcome Verify(Envelope env, long deviceNowMs = T0, long offsetMs = 0, EnvelopeType? type = null) =>
        _verifier.Verify(env, type ?? EnvelopeType.State, _trusted, p => _byPayload[p], Me, deviceNowMs, offsetMs);

    private static VerifyFailure Failure(VerifyOutcome o) => Assert.IsType<VerifyOutcome.Rejected>(o).Failure;

    [Fact]
    public void A_good_state_is_accepted_with_a_fresh_command()
    {
        var r = Result(cmdSeq: 5);
        var accepted = Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(r)));

        Assert.Same(r, accepted.Result);
        Assert.True(accepted.FreshCommand);
        Assert.False(accepted.StaleCommand);
    }

    [Fact]
    public void Unknown_kid_is_rejected_first()
    {
        var env = Seal(Result(deviceId: "dev_2", expiresAtMs: 0), _other, envKid: "k9");
        Assert.Equal(VerifyFailure.UnknownKey, Failure(Verify(env)));
    }

    [Fact]
    public void Bad_signature_comes_before_anything_in_the_payload()
    {
        var env = Seal(Result(deviceId: "dev_2", expiresAtMs: 0), _other);
        Assert.Equal(VerifyFailure.BadSignature, Failure(Verify(env)));
    }

    [Fact]
    public void A_poll_result_cannot_be_used_as_a_state_nor_the_other_way()
    {
        Assert.Equal(VerifyFailure.BadSignature, Failure(Verify(Seal(Result(), type: EnvelopeType.PollResult))));
        Assert.Equal(VerifyFailure.BadSignature,
            Failure(Verify(Seal(Result(rev: 2)), type: EnvelopeType.PollResult)));
        Assert.IsType<VerifyOutcome.Accepted>(
            Verify(Seal(Result(rev: 3), type: EnvelopeType.PollResult), type: EnvelopeType.PollResult));
    }

    [Fact]
    public void Result_kid_must_equal_the_envelope_kid()
    {
        Assert.Equal(VerifyFailure.KidMismatch, Failure(Verify(Seal(Result(kid: "k2", deviceId: "dev_2")))));
    }

    [Fact]
    public void Foreign_station_or_device_is_rejected_before_expiry()
    {
        Assert.Equal(VerifyFailure.WrongStation, Failure(Verify(Seal(Result(deviceId: "dev_2", expiresAtMs: 0)))));
        Assert.Equal(VerifyFailure.WrongStation, Failure(Verify(Seal(Result(stationId: "st_2", expiresAtMs: 0)))));
    }

    [Fact]
    public void Expiry_has_a_5_second_grace_on_the_server_clock()
    {
        var expiresAt = T0 + 30_000;
        Assert.IsType<VerifyOutcome.Accepted>(
            Verify(Seal(Result(rev: 1, expiresAtMs: expiresAt)), deviceNowMs: expiresAt + 5_000));
        Assert.Equal(VerifyFailure.Expired,
            Failure(Verify(Seal(Result(rev: 2, expiresAtMs: expiresAt)), deviceNowMs: expiresAt + 5_001)));
    }

    [Theory]
    [InlineData(25_000)]
    [InlineData(-25_000)]
    public void Expiry_follows_the_server_clock_not_the_device_clock(long skewMs)
    {
        // Device clock off by skewMs with the offset learnt: the state is fresh on the server clock.
        var env = Seal(Result(expiresAtMs: T0 + 1_000));
        Assert.IsType<VerifyOutcome.Accepted>(Verify(env, deviceNowMs: T0 + skewMs, offsetMs: -skewMs));
    }

    [Fact]
    public void Expired_is_checked_before_the_nonce()
    {
        var r = Result(nonce: "same");
        Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(r)));
        Assert.Equal(VerifyFailure.Expired, Failure(Verify(Seal(r), deviceNowMs: T0 + 60_000)));
    }

    [Fact]
    public void A_nonce_is_never_accepted_twice_within_120_seconds()
    {
        var r = Result(nonce: "n", expiresAtMs: T0 + 10 * 60_000);
        Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(r)));
        Assert.Equal(VerifyFailure.Replayed, Failure(Verify(Seal(r), deviceNowMs: T0 + 1_000)));
        Assert.Equal(VerifyFailure.Replayed, Failure(Verify(Seal(r), deviceNowMs: T0 + 119_999)));
    }

    [Fact]
    public void A_replay_is_rejected_before_its_rev_is_looked_at()
    {
        var r = Result(rev: 5, nonce: "n");
        Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(r)));
        _verifier.MarkApplied(r);
        Assert.Equal(VerifyFailure.Replayed, Failure(Verify(Seal(Result(rev: 1, nonce: "n")))));
    }

    [Fact]
    public void A_rejected_state_does_not_burn_its_nonce()
    {
        Assert.Equal(VerifyFailure.Expired, Failure(Verify(Seal(Result(nonce: "x", expiresAtMs: 0)))));
        Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(Result(nonce: "x"))));
    }

    [Fact]
    public void A_lower_rev_than_applied_is_stale_and_ignored()
    {
        var applied = Result(rev: 10, cmdSeq: 3);
        Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(applied)));
        _verifier.MarkApplied(applied);

        var stale = Assert.IsType<VerifyOutcome.Stale>(Verify(Seal(Result(rev: 9, cmdSeq: 4))));
        Assert.Equal(9, stale.Rev);
    }

    [Fact]
    public void The_same_rev_twice_is_applied_again_but_its_command_is_not_new()
    {
        var first = Result(rev: 10, cmdSeq: 3, nonce: "a");
        _verifier.MarkApplied(Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(first))).Result);

        var again = Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(Result(rev: 10, cmdSeq: 3, nonce: "b"))));
        Assert.False(again.FreshCommand);
        Assert.False(again.StaleCommand);
    }

    [Fact]
    public void An_old_command_in_a_new_state_applies_the_rest()
    {
        _verifier.MarkApplied(Result(rev: 10, cmdSeq: 5));

        var accepted = Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(Result(rev: 11, cmdSeq: 4))));
        Assert.True(accepted.StaleCommand);
        Assert.False(accepted.FreshCommand);
    }

    [Fact]
    public void A_none_command_is_never_fresh()
    {
        var accepted = Assert.IsType<VerifyOutcome.Accepted>(
            Verify(Seal(Result(cmdSeq: 9, kind: CommandKind.None))));
        Assert.False(accepted.FreshCommand);
        Assert.False(accepted.StaleCommand);
    }

    [Fact]
    public void An_unparseable_payload_is_malformed()
    {
        var env = new EnvelopeSigner(_k1).Seal(EnvelopeType.State, "k1", "not json");
        var outcome = _verifier.Verify(env, EnvelopeType.State, _trusted,
            _ => throw new FormatException("bad"), Me, T0, 0);
        Assert.Equal(VerifyFailure.Malformed, Failure(outcome));
    }

    [Fact]
    public void Verify_alone_never_moves_what_was_applied()
    {
        Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(Result(rev: 50, cmdSeq: 50))));
        Assert.Equal(0, _verifier.LastAppliedRev);
        Assert.Equal(0, _verifier.LastAppliedCmdSeq);
        Assert.IsType<VerifyOutcome.Accepted>(Verify(Seal(Result(rev: 2, cmdSeq: 2))));
    }

    [Fact]
    public void MarkApplied_only_moves_forward_and_can_be_restored()
    {
        _verifier.MarkApplied(Result(rev: 10, cmdSeq: 5));
        _verifier.MarkApplied(Result(rev: 8, cmdSeq: 2));
        Assert.Equal(10, _verifier.LastAppliedRev);
        Assert.Equal(5, _verifier.LastAppliedCmdSeq);

        var restored = new StateVerifier(Ed25519Verifier.Instance, lastAppliedRev: 10, lastAppliedCmdSeq: 5);
        Assert.Equal(10, restored.LastAppliedRev);
        Assert.Equal(5, restored.LastAppliedCmdSeq);
    }

    [Theory]
    [InlineData(VerifyFailure.UnknownKey, RejectReason.UnknownKey)]
    [InlineData(VerifyFailure.BadSignature, RejectReason.BadSignature)]
    [InlineData(VerifyFailure.KidMismatch, RejectReason.BadSignature)] // as verify.ts
    [InlineData(VerifyFailure.WrongStation, RejectReason.WrongStation)]
    [InlineData(VerifyFailure.Expired, RejectReason.Expired)]
    [InlineData(VerifyFailure.Replayed, RejectReason.Replayed)]
    public void Failures_map_to_ack_reasons(VerifyFailure failure, RejectReason reason) =>
        Assert.Equal(reason, failure.ToRejectReason());

    [Fact]
    public void Malformed_has_no_ack_reason() => Assert.Null(VerifyFailure.Malformed.ToRejectReason());
}
