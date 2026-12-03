namespace Pkbx.Protocol;

public enum VerifyFailure
{
    UnknownKey,
    BadSignature,
    /// <summary><c>result.kid</c> differs from the envelope's <c>kid</c>.</summary>
    KidMismatch,
    WrongStation,
    Expired,
    Replayed,
    /// <summary>Signature fine, payload not a state.</summary>
    Malformed,
}

public static class VerifyFailureExtensions
{
    /// <summary>The <c>AckPayload.reason</c> for a rejected state; null when there is none to send.</summary>
    public static RejectReason? ToRejectReason(this VerifyFailure failure) => failure switch
    {
        VerifyFailure.UnknownKey => RejectReason.UnknownKey,
        VerifyFailure.BadSignature or VerifyFailure.KidMismatch => RejectReason.BadSignature,
        VerifyFailure.WrongStation => RejectReason.WrongStation,
        VerifyFailure.Expired => RejectReason.Expired,
        VerifyFailure.Replayed => RejectReason.Replayed,
        _ => null,
    };
}

public abstract record VerifyOutcome
{
    private VerifyOutcome() { }

    /// <summary>Not to be used at all: it never changes the lock.</summary>
    public sealed record Rejected(VerifyFailure Failure) : VerifyOutcome;

    /// <summary>Verified but older than what was applied: ignore silently, no ack.</summary>
    public sealed record Stale(long Rev) : VerifyOutcome;

    /// <summary>
    /// Apply it. <paramref name="StaleCommand"/>: its command is older than the last applied one
    /// (apply the rest, ignore the command). <paramref name="FreshCommand"/>: a new command to ack once.
    /// </summary>
    public sealed record Accepted(StateResult Result, bool StaleCommand, bool FreshCommand) : VerifyOutcome;
}

/// <summary>
/// Verifies every state before any of it is used (protocol §5 rule 3), in this order:
/// unknown kid → bad signature → <c>result.kid</c> → station/device → expired
/// (<c>serverNow &gt; expiresAt + 5 s</c>) → nonce seen in the last 120 s (device clock)
/// → <c>rev</c> below the last applied → <c>command.seq</c> below the last applied.
/// The payload is parsed only after the signature verified, from its exact text.
/// </summary>
public sealed class StateVerifier(ISignatureVerifier verifier, long lastAppliedRev = 0, long lastAppliedCmdSeq = 0)
{
    public const long ExpiryGraceMs = 5_000;
    public const long NonceWindowMs = 120_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _nonces = [];
    private long _lastAppliedRev = lastAppliedRev;
    private long _lastAppliedCmdSeq = lastAppliedCmdSeq;

    public long LastAppliedRev
    {
        get { lock (_gate) return _lastAppliedRev; }
    }

    public long LastAppliedCmdSeq
    {
        get { lock (_gate) return _lastAppliedCmdSeq; }
    }

    /// <param name="type">The envelope type of the transport it came by: <c>state</c> on the socket, <c>poll_result</c> over HTTP.</param>
    /// <param name="trusted">The keys to verify with (the current ones, or a keyset candidate that came with this state).</param>
    /// <param name="parse">Parses the exact payload text; may throw on a malformed payload.</param>
    /// <param name="deviceNowMs">The device clock now.</param>
    /// <param name="offsetMs">Learnt clock offset: <c>serverNow = deviceNow + offset</c>.</param>
    public VerifyOutcome Verify(
        Envelope envelope,
        EnvelopeType type,
        TrustedKeys trusted,
        Func<string, StateResult> parse,
        Identity identity,
        long deviceNowMs,
        long offsetMs)
    {
        if (!trusted.Knows(envelope.Kid)) return Reject(VerifyFailure.UnknownKey);
        if (!trusted.Verify(envelope, type, verifier)) return Reject(VerifyFailure.BadSignature);

        StateResult result;
        try
        {
            result = parse(envelope.Payload);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return Reject(VerifyFailure.Malformed);
        }

        if (result.Kid != envelope.Kid) return Reject(VerifyFailure.KidMismatch);
        if (result.DeviceId != identity.DeviceId || result.StationId != identity.StationId)
            return Reject(VerifyFailure.WrongStation);

        var serverNowMs = deviceNowMs + offsetMs;
        if (serverNowMs > result.ExpiresAt.ToUnixTimeMilliseconds() + ExpiryGraceMs)
            return Reject(VerifyFailure.Expired);

        lock (_gate)
        {
            ForgetNoncesBefore(deviceNowMs - NonceWindowMs);
            if (_nonces.ContainsKey(result.Nonce)) return Reject(VerifyFailure.Replayed);
            _nonces[result.Nonce] = deviceNowMs;

            if (result.Rev < _lastAppliedRev) return new VerifyOutcome.Stale(result.Rev);

            var cmd = result.Command;
            var staleCommand = cmd.Seq < _lastAppliedCmdSeq;
            var freshCommand = cmd.Kind != CommandKind.None && cmd.Seq > _lastAppliedCmdSeq;
            return new VerifyOutcome.Accepted(result, staleCommand, freshCommand);
        }
    }

    /// <summary>Records what was applied, so older revs and commands are recognised. Only moves forward.</summary>
    public void MarkApplied(StateResult result)
    {
        lock (_gate)
        {
            _lastAppliedRev = Math.Max(_lastAppliedRev, result.Rev);
            _lastAppliedCmdSeq = Math.Max(_lastAppliedCmdSeq, result.Command.Seq);
        }
    }

    private static VerifyOutcome.Rejected Reject(VerifyFailure failure) => new(failure);

    private void ForgetNoncesBefore(long cutoffMs)
    {
        // A device clock moved backwards would keep nonces longer, never shorter: still safe.
        List<string>? old = null;
        foreach (var (nonce, seenAt) in _nonces)
            if (seenAt <= cutoffMs) (old ??= []).Add(nonce);
        if (old is null) return;
        foreach (var nonce in old) _nonces.Remove(nonce);
    }
}
