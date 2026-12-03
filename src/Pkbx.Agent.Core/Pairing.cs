using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>The code staff type in Devices → Link.</summary>
public sealed record PairingCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>
/// Pairing over HTTP (protocol §2): key and credential saved first, a code shown, <c>pair_status</c>
/// polled every <c>pollMs</c>; on <c>paired</c> a self-signed keyset is trusted on first use, the
/// <c>pair_result</c> must verify with it, the clock is learnt and everything is stored.
/// Anything that does not verify starts again with a new code.
/// </summary>
public sealed class Pairing(
    IDeviceApi api,
    AgentStore store,
    ServerClock clock,
    KeysetTrust trust,
    TimeProvider time,
    ILogger log,
    Random? random = null)
{
    private static readonly TimeSpan DefaultRateLimitWait = TimeSpan.FromSeconds(60);
    private readonly ReconnectPolicy _backoff = new(random ?? Random.Shared);

    public event Action<PairingCode>? CodeShown;

    public async Task<PairedIdentity> RunAsync(CancellationToken ct)
    {
        var (credential, key) = EnsureSecrets();
        while (true)
        {
            var start = await StartAsync(credential, key, ct).ConfigureAwait(false);
            log.LogInformation("Pairing code {Code} (pairing {PairingId})", start.Code, start.PairingId);
            CodeShown?.Invoke(new PairingCode(start.Code, start.ExpiresAt));

            var paired = await PollUntilAnsweredAsync(start, key, ct).ConfigureAwait(false);
            if (paired is not null) return paired;
        }
    }

    private (DeviceCredential, DeviceKey) EnsureSecrets()
    {
        if (store.Credential is { } c && store.Key is { } k) return (c, k);
        var credential = DeviceCredential.Generate();
        var key = DeviceKey.Generate();
        store.SetSecrets(credential, key); // on disk before the server ever sees them
        return (credential, key);
    }

    private async Task<PairStartResponse> StartAsync(DeviceCredential credential, DeviceKey key, CancellationToken ct)
    {
        var request = new PairStartRequest(key.PublicKey, credential.HashHex, AgentInfo.Platform, AgentInfo.Version);
        while (true)
        {
            switch (await api.PairAsync(request, ct).ConfigureAwait(false))
            {
                case ApiResult<PairStartResponse>.Ok ok:
                    _backoff.Reset();
                    return ok.Value;
                case ApiResult<PairStartResponse>.RateLimited limited:
                    log.LogWarning("Pairing start rate limited");
                    await Task.Delay(limited.RetryAfter ?? DefaultRateLimitWait, time, ct).ConfigureAwait(false);
                    break;
                case var other:
                    log.LogWarning("Pairing start failed: {Result}", other);
                    await Task.Delay(_backoff.NextDelay(), time, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    /// <returns>The identity once paired; null when this code is over (expired or refused).</returns>
    private async Task<PairedIdentity?> PollUntilAnsweredAsync(PairStartResponse start, DeviceKey key, CancellationToken ct)
    {
        var signer = new EnvelopeSigner(key);
        var pollEvery = TimeSpan.FromMilliseconds(Math.Max(1000, start.PollMs));
        while (true)
        {
            await Task.Delay(pollEvery, time, ct).ConfigureAwait(false);
            var payload = DeviceJson.Serialize(new PairStatusPayload(start.PairingId, clock.DeviceNow));
            var envelope = signer.Seal(EnvelopeType.PairStatus, start.PairingId, payload);

            switch (await api.PairStatusAsync(envelope, ct).ConfigureAwait(false))
            {
                case ApiResult<PairStatusResponse>.Ok { Value.Status: "pending" }:
                    continue;
                case ApiResult<PairStatusResponse>.Ok { Value.Status: "expired" }:
                    log.LogInformation("Pairing code {Code} expired; asking for a new one", start.Code);
                    return null;
                case ApiResult<PairStatusResponse>.Ok { Value: { Status: "paired", Result: { } result, Keyset: { } keyset } }:
                    var paired = Accept(result, keyset);
                    if (paired is null) await Task.Delay(pollEvery, time, ct).ConfigureAwait(false);
                    return paired;
                case var other:
                    log.LogWarning("Pairing status failed: {Result}", other);
                    continue;
            }
        }
    }

    private PairedIdentity? Accept(EnvelopeDto result, SignedKeysetDto keyset)
    {
        TrustedKeys? candidate;
        try
        {
            var keys = DeviceJson.Deserialize<KeysetPayloadDto>(keyset.Payload).ToKeyMap();
            candidate = trust.Candidate(keys, keyset.Payload, keyset.ToSignatures(), etag: null);
        }
        catch (JsonException e)
        {
            log.LogError(e, "Pairing refused: keyset payload malformed");
            return null;
        }
        if (candidate is null)
        {
            log.LogError("Pairing refused: keyset is not self-signed");
            return null;
        }

        var envelope = result.ToEnvelope();
        if (!trust.Verify(envelope, EnvelopeType.PairResult, candidate))
        {
            log.LogError("Pairing refused: pair_result does not verify with the keyset (kid {Kid})", envelope.Kid);
            return null;
        }

        PairResultDto pr;
        try
        {
            pr = DeviceJson.Deserialize<PairResultDto>(envelope.Payload);
        }
        catch (JsonException e)
        {
            log.LogError(e, "Pairing refused: pair_result payload malformed");
            return null;
        }

        clock.Learn(pr.ServerTime);
        var identity = new PairedIdentity(pr.DeviceId, pr.StationId, pr.ArenaId, pr.StationLabel);
        var version = new BufferedReport(clock.Now, new VersionBody(AgentInfo.Version, OsDescription()));
        store.Update(s => s with
        {
            Paired = identity,
            GatewayUrl = pr.GatewayUrl,
            TrustedKeys = candidate.Keys,
            KeysetEtag = candidate.Etag,
            OffsetMs = clock.OffsetMs,
            LastAppliedRev = 0,
            LastAppliedCmdSeq = 0,
            ConfirmedCmdSeq = 0,
            Reports = [.. s.Reports, version],
        });
        trust.Commit(candidate);
        log.LogInformation("Paired as {StationLabel} ({StationId}, device {DeviceId})",
            identity.StationLabel, identity.StationId, identity.DeviceId);
        return identity;
    }

    private static string OsDescription()
    {
        var os = RuntimeInformation.OSDescription.Trim();
        return os.Length <= 64 ? os : os[..64];
    }
}
