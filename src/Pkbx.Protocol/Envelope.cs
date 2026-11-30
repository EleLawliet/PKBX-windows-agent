using System.Text;

namespace Pkbx.Protocol;

/// <summary>
/// The signed wrapper every device message travels in: <c>{ v: 1, kid, payload, sig }</c>.
/// <c>payload</c> is the exact JSON text that was signed; <c>sig</c> is Ed25519 in base64url (86 chars).
/// </summary>
public sealed record Envelope(int V, string Kid, string Payload, string Sig)
{
    public Envelope(string kid, string payload, string sig) : this(1, kid, payload, sig) { }
}

/// <summary>
/// The envelope type is not carried in the envelope: each side knows it from where the
/// message travels (protocol §2), and it is part of what gets signed.
/// </summary>
public sealed class EnvelopeType
{
    // server → device
    public static readonly EnvelopeType PairResult = new("pair_result");
    public static readonly EnvelopeType Keyset = new("keyset");
    public static readonly EnvelopeType PollResult = new("poll_result");
    public static readonly EnvelopeType State = new("state");

    // device → server
    public static readonly EnvelopeType PairStatus = new("pair_status");
    public static readonly EnvelopeType Poll = new("poll");
    public static readonly EnvelopeType Hello = new("hello");
    public static readonly EnvelopeType Sync = new("sync");
    public static readonly EnvelopeType Ack = new("ack");
    public static readonly EnvelopeType Report = new("report");

    public static IReadOnlyList<EnvelopeType> All { get; } =
        [PairResult, Keyset, PollResult, State, PairStatus, Poll, Hello, Sync, Ack, Report];

    private EnvelopeType(string wire) => Wire = wire;

    /// <summary>The name as signed and as it appears in the protocol.</summary>
    public string Wire { get; }

    public override string ToString() => Wire;
}

/// <summary>What exactly gets signed: the UTF-8 bytes of <c>pkbx-device-v1\n{type}\n{payload}</c>.</summary>
public static class SigningInput
{
    public const string Domain = "pkbx-device-v1";

    public static byte[] Of(EnvelopeType type, string payload) =>
        Encoding.UTF8.GetBytes($"{Domain}\n{type.Wire}\n{payload}");
}

/// <summary>Base64url without padding; decoding accepts input with or without padding.</summary>
public static class Base64Url
{
    public static string Encode(ReadOnlySpan<byte> bytes) =>
        System.Buffers.Text.Base64Url.EncodeToString(bytes);

    /// <exception cref="FormatException">The text is not base64url.</exception>
    public static byte[] Decode(string text) =>
        System.Buffers.Text.Base64Url.DecodeFromChars(text.TrimEnd('='));
}

/// <summary>Signs payloads with the device key into envelopes.</summary>
public sealed class EnvelopeSigner(DeviceKey key)
{
    public Envelope Seal(EnvelopeType type, string kid, string payload) =>
        new(kid, payload, Base64Url.Encode(key.Sign(SigningInput.Of(type, payload))));
}
