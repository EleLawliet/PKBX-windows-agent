using System.Security.Cryptography;
using BcEd25519 = Org.BouncyCastle.Math.EC.Rfc8032.Ed25519;

namespace Pkbx.Protocol;

/// <summary>
/// The device's own Ed25519 signing key. The public half is registered at pairing; the
/// 32-byte seed is what gets stored (encrypted with DPAPI by the service).
/// </summary>
public sealed class DeviceKey
{
    public const int SeedSize = 32;

    private readonly byte[] _seed;
    private readonly byte[] _publicKey;

    private DeviceKey(byte[] seed)
    {
        _seed = seed;
        _publicKey = new byte[BcEd25519.PublicKeySize];
        BcEd25519.GeneratePublicKey(_seed, 0, _publicKey, 0);
        PublicKey = Base64Url.Encode(_publicKey);
    }

    public static DeviceKey Generate() => new(RandomNumberGenerator.GetBytes(SeedSize));

    /// <summary>Restores a key from the 32-byte seed saved with <see cref="Seed"/>.</summary>
    public static DeviceKey FromSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
            throw new ArgumentException($"An Ed25519 seed is {SeedSize} bytes, got {seed.Length}.", nameof(seed));
        return new DeviceKey(seed.ToArray());
    }

    /// <summary>Raw 32-byte public key in base64url (43 chars), as <c>PairStartRequest.publicKey</c>.</summary>
    public string PublicKey { get; }

    /// <summary>A copy of the 32-byte seed, to be stored encrypted.</summary>
    public byte[] Seed => (byte[])_seed.Clone();

    public byte[] Sign(byte[] message)
    {
        var sig = new byte[BcEd25519.SignatureSize];
        BcEd25519.Sign(_seed, 0, _publicKey, 0, message, 0, message.Length, sig, 0);
        return sig;
    }
}

/// <summary>Verifies server signatures (pair results, keysets, states).</summary>
public interface ISignatureVerifier
{
    /// <summary>True only for a valid signature; false for anything else, never throws.</summary>
    bool Verify(string publicKey, byte[] message, string signature);
}

/// <summary>Ed25519 (RFC 8032) through BouncyCastle's low-level API.</summary>
public sealed class Ed25519Verifier : ISignatureVerifier
{
    public static Ed25519Verifier Instance { get; } = new();

    private Ed25519Verifier() { }

    public bool Verify(string publicKey, byte[] message, string signature)
    {
        try
        {
            var pk = Base64Url.Decode(publicKey);
            var sig = Base64Url.Decode(signature);
            if (pk.Length != BcEd25519.PublicKeySize || sig.Length != BcEd25519.SignatureSize)
                return false;
            return BcEd25519.Verify(sig, 0, pk, 0, message, 0, message.Length);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}
