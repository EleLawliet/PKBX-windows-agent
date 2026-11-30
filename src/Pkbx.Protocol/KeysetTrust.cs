using System.Collections.Frozen;

namespace Pkbx.Protocol;

/// <summary>One <c>{ kid, sig }</c> of a signed keyset.</summary>
public sealed record KeysetSignature(string Kid, string Sig);

/// <summary>A set of server keys by kid, with the etag it came with.</summary>
public sealed class TrustedKeys
{
    public static TrustedKeys Empty { get; } = new(FrozenDictionary<string, string>.Empty, null);

    public TrustedKeys(IReadOnlyDictionary<string, string> keys, string? etag)
    {
        Keys = keys.ToFrozenDictionary();
        Etag = etag;
    }

    /// <summary>kid → raw Ed25519 public key (base64url).</summary>
    public IReadOnlyDictionary<string, string> Keys { get; }
    public string? Etag { get; }
    public bool IsEmpty => Keys.Count == 0;
    public bool Knows(string kid) => Keys.ContainsKey(kid);

    /// <summary>True when <paramref name="envelope"/> is signed, as <paramref name="type"/>, by the key its kid names.</summary>
    public bool Verify(Envelope envelope, EnvelopeType type, ISignatureVerifier verifier) =>
        Keys.TryGetValue(envelope.Kid, out var publicKey)
        && verifier.Verify(publicKey, SigningInput.Of(type, envelope.Payload), envelope.Sig);
}

/// <summary>
/// The server keys this device trusts (protocol §2). The first keyset arrives with the
/// <c>pair_result</c> and must be self-signed (trust on first use over TLS). Later ones are
/// accepted only when co-signed by a key trusted now, and stored only once the state they came
/// with has verified and been applied: <see cref="Candidate"/> checks, <see cref="Commit"/> stores.
/// </summary>
public sealed class KeysetTrust(
    ISignatureVerifier verifier,
    IReadOnlyDictionary<string, string>? initial = null,
    string? initialEtag = null)
{
    private volatile TrustedKeys _current =
        initial is { Count: > 0 } ? new TrustedKeys(initial, initialEtag) : TrustedKeys.Empty;

    public TrustedKeys Current => _current;
    public IReadOnlyDictionary<string, string> Keys => _current.Keys;
    public string? Etag => _current.Etag;
    public bool IsEmpty => _current.IsEmpty;
    public bool Knows(string kid) => _current.Knows(kid);

    public bool Verify(Envelope envelope, EnvelopeType type) => _current.Verify(envelope, type, verifier);

    /// <summary>Verifies with other keys, e.g. a <see cref="Candidate"/> not committed yet.</summary>
    public bool Verify(Envelope envelope, EnvelopeType type, TrustedKeys keys) => keys.Verify(envelope, type, verifier);

    /// <summary>
    /// Checks a keyset without changing anything. With no key trusted, some signature must verify
    /// with a key of the keyset itself; otherwise with a key trusted now. Signatures are over
    /// type <c>keyset</c>. Returns the keys to <see cref="Commit"/>, or null when refused.
    /// </summary>
    public TrustedKeys? Candidate(
        IReadOnlyDictionary<string, string> newKeys,
        string payload,
        IReadOnlyList<KeysetSignature> sigs,
        string? etag)
    {
        if (newKeys.Count == 0) return null;
        var current = _current;
        var signers = current.IsEmpty ? newKeys : current.Keys;
        var message = SigningInput.Of(EnvelopeType.Keyset, payload);
        var signed = sigs.Any(s =>
            signers.TryGetValue(s.Kid, out var publicKey) && verifier.Verify(publicKey, message, s.Sig));
        return signed ? new TrustedKeys(newKeys, etag) : null;
    }

    /// <summary>Trust exactly these keys from now on (absent keys are dropped).</summary>
    public void Commit(TrustedKeys keys) => _current = keys;

    public void Commit(IReadOnlyDictionary<string, string> keys, string? etag) => Commit(new TrustedKeys(keys, etag));

    /// <summary>Forget every key (unpaired, or no trusted key left: pair again).</summary>
    public void Clear() => _current = TrustedKeys.Empty;
}
