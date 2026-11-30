namespace Pkbx.Protocol.Tests;

// Port of the keyset part of TrustAndValidationTest.kt, adapted to protocol §2:
// a keyset is checked as a candidate and stored only once its state verified and applied.
public class KeysetTrustTests
{
    private static readonly ISignatureVerifier V = Ed25519Verifier.Instance;

    private static KeysetSignature Signed(DeviceKey key, string kid, string payload, EnvelopeType? type = null) =>
        new(kid, new EnvelopeSigner(key).Seal(type ?? EnvelopeType.Keyset, kid, payload).Sig);

    private static Dictionary<string, string> Keys(params (string Kid, DeviceKey Key)[] keys) =>
        keys.ToDictionary(k => k.Kid, k => k.Key.PublicKey);

    [Fact]
    public void First_keyset_must_be_self_signed_rotation_must_be_co_signed_by_a_trusted_key()
    {
        var k1 = DeviceKey.Generate();
        var k2 = DeviceKey.Generate();
        var rogue = DeviceKey.Generate();
        var trust = new KeysetTrust(V);

        const string ks1 = """{"keys":["k1"]}""";
        Assert.Null(trust.Candidate(Keys(("k1", k1)), ks1, [Signed(rogue, "k1", ks1)], "e1"));
        var first = trust.Candidate(Keys(("k1", k1)), ks1, [Signed(k1, "k1", ks1)], "e1");
        Assert.NotNull(first);
        trust.Commit(first);

        const string ks2 = """{"keys":["k1","k2"]}""";
        var newKeys = Keys(("k1", k1), ("k2", k2));
        Assert.Null(trust.Candidate(newKeys, ks2, [Signed(k2, "k2", ks2)], "e2")); // only the new key signed it
        var rotated = trust.Candidate(newKeys, ks2, [Signed(k1, "k1", ks2), Signed(k2, "k2", ks2)], "e2");
        Assert.NotNull(rotated);
        trust.Commit(rotated);
        Assert.Equal("e2", trust.Etag);

        var env = new EnvelopeSigner(k2).Seal(EnvelopeType.State, "k2", "poll");
        Assert.True(trust.Verify(env, EnvelopeType.State));
        Assert.False(trust.Verify(env with { Kid = "k9" }, EnvelopeType.State));
        Assert.False(trust.Verify(env with { Payload = "other" }, EnvelopeType.State));
        Assert.False(trust.Verify(env, EnvelopeType.PollResult));
    }

    [Fact]
    public void A_candidate_changes_nothing_until_committed()
    {
        var k1 = DeviceKey.Generate();
        var trust = new KeysetTrust(V);
        const string ks = """{"keys":["k1"]}""";

        var candidate = trust.Candidate(Keys(("k1", k1)), ks, [Signed(k1, "k1", ks)], "e1");

        Assert.NotNull(candidate);
        Assert.True(trust.IsEmpty);
        Assert.Null(trust.Etag);
        Assert.False(trust.Knows("k1"));
        Assert.Equal("e1", candidate.Etag);
        Assert.True(candidate.Knows("k1"));
    }

    [Fact]
    public void A_message_can_be_verified_with_a_candidate_before_it_is_committed()
    {
        var k1 = DeviceKey.Generate();
        var trust = new KeysetTrust(V);
        const string ks = """{"keys":["k1"]}""";
        var candidate = trust.Candidate(Keys(("k1", k1)), ks, [Signed(k1, "k1", ks)], null)!;
        var env = new EnvelopeSigner(k1).Seal(EnvelopeType.PairResult, "k1", "{}");

        Assert.True(trust.Verify(env, EnvelopeType.PairResult, candidate));
        Assert.False(trust.Verify(env, EnvelopeType.State, candidate));
        Assert.False(trust.Verify(env, EnvelopeType.PairResult));
    }

    [Fact]
    public void A_signature_of_another_type_does_not_count()
    {
        var k1 = DeviceKey.Generate();
        var trust = new KeysetTrust(V);
        const string ks = """{"keys":["k1"]}""";

        Assert.Null(trust.Candidate(Keys(("k1", k1)), ks, [Signed(k1, "k1", ks, EnvelopeType.State)], "e1"));
        Assert.Null(trust.Candidate(Keys(("k1", k1)), ks, [Signed(k1, "k1", ks, EnvelopeType.PollResult)], "e1"));
    }

    [Fact]
    public void Keys_absent_from_a_committed_keyset_are_dropped()
    {
        var k1 = DeviceKey.Generate();
        var k2 = DeviceKey.Generate();
        var trust = new KeysetTrust(V, Keys(("k1", k1), ("k2", k2)), "e1");
        const string ks = """{"keys":["k2"]}""";

        var candidate = trust.Candidate(Keys(("k2", k2)), ks, [Signed(k1, "k1", ks)], "e2");
        Assert.NotNull(candidate);
        trust.Commit(candidate);

        Assert.False(trust.Knows("k1"));
        Assert.False(trust.Verify(new EnvelopeSigner(k1).Seal(EnvelopeType.State, "k1", "x"), EnvelopeType.State));
        Assert.True(trust.Verify(new EnvelopeSigner(k2).Seal(EnvelopeType.State, "k2", "x"), EnvelopeType.State));
    }

    [Fact]
    public void Once_trusted_a_self_signed_keyset_from_strangers_is_refused()
    {
        var k1 = DeviceKey.Generate();
        var rogue = DeviceKey.Generate();
        var trust = new KeysetTrust(V, Keys(("k1", k1)), "e1");
        const string ks = """{"keys":["r"]}""";

        Assert.Null(trust.Candidate(Keys(("r", rogue)), ks, [Signed(rogue, "r", ks)], "evil"));
    }

    [Fact]
    public void Clear_forgets_every_key_and_pairing_starts_from_self_signed_again()
    {
        var k1 = DeviceKey.Generate();
        var trust = new KeysetTrust(V, Keys(("k1", k1)), "e1");

        trust.Clear();

        Assert.True(trust.IsEmpty);
        Assert.Null(trust.Etag);
        var other = DeviceKey.Generate();
        const string ks = """{"keys":["k5"]}""";
        Assert.NotNull(trust.Candidate(Keys(("k5", other)), ks, [Signed(other, "k5", ks)], "e5"));
    }

    [Fact]
    public void Committing_an_empty_keyset_is_refused()
    {
        var trust = new KeysetTrust(V);
        Assert.Null(trust.Candidate(new Dictionary<string, string>(), "{}", [], "e"));
    }
}
