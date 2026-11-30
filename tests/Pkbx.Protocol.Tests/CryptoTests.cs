using System.Text;
using System.Text.RegularExpressions;

namespace Pkbx.Protocol.Tests;

// Port of core-protocol CryptoTest.kt, plus the Kotlin/Node/C# cross vector from the plan.
public class CryptoTests
{
    // Cross vector: RFC 8032 test 1 seed, signature computed with Node's crypto (what the server uses).
    private const string VectorSeedHex = "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60";
    private const string VectorPublicKey = "11qYAYKxCrfVS_7TyWQHOg7hcvPapiMlrwIaaPcHURo";
    private const string VectorPayload =
        """{"deviceId":"dev_1","stationId":"st_1","seq":7,"sentAt":"2026-11-23T18:00:00.000Z","agentVersion":"0.1.0","platform":"windows","lockState":"locked"}""";
    private const string VectorSig =
        "itCixzo8ifPlHRBcrWDNzup9sA8VcVIh5ozvB9eKEqSo0G5nMMadPKN71AAGbMQ6tkSW4cDFSGUyeRnqhKiiAQ";

    private static readonly Regex B64Url43 = new("^[A-Za-z0-9_-]{43}$");
    private static readonly Regex B64Url86 = new("^[A-Za-z0-9_-]{86}$");

    [Fact]
    public void Cross_vector_signs_exactly_like_node()
    {
        var key = DeviceKey.FromSeed(Convert.FromHexString(VectorSeedHex));

        Assert.Equal(VectorPublicKey, key.PublicKey);
        var env = new EnvelopeSigner(key).Seal(EnvelopeType.Hello, "dev_1", VectorPayload);
        Assert.Equal(VectorSig, env.Sig);
        Assert.Equal(1, env.V);
        Assert.Equal("dev_1", env.Kid);
        Assert.Equal(VectorPayload, env.Payload);
        Assert.True(Ed25519Verifier.Instance.Verify(
            VectorPublicKey, SigningInput.Of(EnvelopeType.Hello, VectorPayload), VectorSig));
    }

    [Fact]
    public void Signing_input_is_domain_type_and_payload()
    {
        Assert.Equal(
            Encoding.UTF8.GetBytes("pkbx-device-v1\nhello\n{\"a\":\"ñ\"}"),
            SigningInput.Of(EnvelopeType.Hello, "{\"a\":\"ñ\"}"));
    }

    [Fact]
    public void Envelope_types_are_the_ten_of_the_protocol()
    {
        Assert.Equal(
            ["pair_result", "keyset", "poll_result", "state", "pair_status", "poll", "hello", "sync", "ack", "report"],
            EnvelopeType.All.Select(t => t.Wire));
    }

    [Fact]
    public void Public_key_and_signature_have_the_sizes_the_api_expects()
    {
        var key = DeviceKey.Generate();
        Assert.Matches(B64Url43, key.PublicKey);
        var env = new EnvelopeSigner(key).Seal(EnvelopeType.PairStatus, "pr_1", """{"pairingId":"pr_1"}""");
        Assert.Matches(B64Url86, env.Sig);
    }

    [Fact]
    public void Signatures_verify_and_tampering_fails()
    {
        var key = DeviceKey.Generate();
        var env = new EnvelopeSigner(key).Seal(EnvelopeType.Sync, "k1", """{"a":1}""");
        var v = Ed25519Verifier.Instance;

        Assert.True(v.Verify(key.PublicKey, SigningInput.Of(EnvelopeType.Sync, env.Payload), env.Sig));
        Assert.False(v.Verify(key.PublicKey, SigningInput.Of(EnvelopeType.Sync, """{"a":2}"""), env.Sig));
        Assert.False(v.Verify(DeviceKey.Generate().PublicKey, SigningInput.Of(EnvelopeType.Sync, env.Payload), env.Sig));
    }

    [Theory]
    [InlineData("not-a-key", null)]
    [InlineData("", null)]
    [InlineData("!!!!", null)]
    [InlineData(null, "not-a-sig")]
    [InlineData(null, "")]
    [InlineData(null, "AAAA")]
    [InlineData(null, "####")]
    public void Verifier_never_throws_on_garbage(string? publicKey, string? sig)
    {
        var key = DeviceKey.Generate();
        var msg = SigningInput.Of(EnvelopeType.Ack, "x");
        var goodSig = Base64Url.Encode(key.Sign(msg));

        Assert.False(Ed25519Verifier.Instance.Verify(publicKey ?? key.PublicKey, msg, sig ?? goodSig));
    }

    [Fact]
    public void A_signature_of_one_type_never_verifies_as_another()
    {
        var key = DeviceKey.Generate();
        foreach (var signedAs in EnvelopeType.All)
        {
            var env = new EnvelopeSigner(key).Seal(signedAs, "k", """{"a":1}""");
            foreach (var readAs in EnvelopeType.All)
            {
                Assert.Equal(
                    signedAs == readAs,
                    Ed25519Verifier.Instance.Verify(key.PublicKey, SigningInput.Of(readAs, env.Payload), env.Sig));
            }
        }
    }

    [Fact]
    public void A_saved_seed_restores_and_keeps_signing()
    {
        var key = DeviceKey.Generate();
        Assert.Equal(32, key.Seed.Length);

        var back = DeviceKey.FromSeed(key.Seed);
        Assert.Equal(key.PublicKey, back.PublicKey);
        var env = new EnvelopeSigner(back).Seal(EnvelopeType.Report, "k", "x");
        Assert.True(Ed25519Verifier.Instance.Verify(key.PublicKey, SigningInput.Of(EnvelopeType.Report, "x"), env.Sig));
    }

    [Fact]
    public void A_seed_must_be_32_bytes()
    {
        Assert.Throws<ArgumentException>(() => DeviceKey.FromSeed(new byte[31]));
    }

    [Fact]
    public void Credential_is_32_bytes_and_hashes_to_64_hex_chars()
    {
        var c = DeviceCredential.Generate();
        Assert.Equal(32, Base64Url.Decode(c.Value).Length);
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), c.HashHex);
        Assert.Equal($"Device {c.Value}", c.Header);
    }

    [Fact]
    public void Credential_hash_is_sha256_hex_of_the_text()
    {
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            new DeviceCredential("abc").HashHex);
    }

    [Fact]
    public void Base64url_has_no_padding_and_decodes_with_or_without_it()
    {
        Assert.Equal("_-8", Base64Url.Encode([0xff, 0xef]));
        Assert.Equal(new byte[] { 0xff, 0xef }, Base64Url.Decode("_-8"));
        Assert.Equal(new byte[] { 0xff, 0xef }, Base64Url.Decode("_-8="));
    }
}
