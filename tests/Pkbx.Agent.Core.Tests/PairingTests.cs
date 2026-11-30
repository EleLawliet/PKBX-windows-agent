using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Pkbx.Agent.Core.Dto;
using Pkbx.Agent.Core.Tests.Fakes;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public sealed class PairingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pkbx-pair-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-11-23T17:59:35Z")); // PC 25 s slow
    private readonly FakePlatform _platform = new();
    private readonly FakeDeviceApi _api = new();
    private readonly AgentStore _store;
    private readonly ServerClock _clock;
    private readonly KeysetTrust _trust = new(Ed25519Verifier.Instance);
    private readonly List<PairingCode> _codes = [];
    private int _codesIssued;

    public PairingTests()
    {
        _store = new AgentStore(Path.Combine(_dir, "state.json"), new IdentityProtector());
        _clock = new ServerClock(_time);
        _api.OnPair = _ => new ApiResult<PairStartResponse>.Ok(new PairStartResponse(
            $"pr_{++_codesIssued}", $"ABCD-{2344 + _codesIssued}", _platform.Now.AddMinutes(10), 3000));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private Pairing NewPairing()
    {
        var p = new Pairing(_api, _store, _clock, _trust, _time, NullLogger.Instance, new Random(1));
        p.CodeShown += c => _codes.Add(c);
        return p;
    }

    private ApiResult<PairStatusResponse>.Ok Paired(SignedKeysetDto? keyset = null, EnvelopeDto? result = null) =>
        new(new PairStatusResponse("paired", Result: result ?? _platform.PairResult(), Keyset: keyset ?? _platform.Keyset()));

    private static ApiResult<PairStatusResponse>.Ok Pending() => new(new PairStatusResponse("pending", DateTimeOffset.UnixEpoch));

    /// <summary>Moves fake time until <paramref name="until"/> holds or the task ends.</summary>
    private async Task Drive(Task task, Func<bool>? until = null, int maxSteps = 2_000)
    {
        for (var i = 0; i < maxSteps && !task.IsCompleted && !(until?.Invoke() ?? false); i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Code_then_pending_then_paired()
    {
        DeviceCredential? credentialAtPair = null;
        var onPair = _api.OnPair;
        _api.OnPair = r => { credentialAtPair = _store.Credential; return onPair(r); };
        var statusCalls = 0;
        _api.OnPairStatus = _ => ++statusCalls < 3 ? Pending() : Paired();

        var run = NewPairing().RunAsync(TestContext.Current.CancellationToken);
        await Drive(run);
        var identity = await run;

        Assert.Equal(new PairedIdentity("dev_1", "st_1", "ar_1", "PC 3"), identity);
        Assert.Equal(new PairingCode("ABCD-2345", _platform.Now.AddMinutes(10)), Assert.Single(_codes));

        // key and credential were saved before the server ever saw them
        Assert.NotNull(credentialAtPair);
        var start = Assert.Single(_api.Bodies<PairStartRequest>("pair"));
        Assert.Equal(credentialAtPair.Value.HashHex, start.CredentialHash);
        Assert.Equal(_store.Key!.PublicKey, start.PublicKey);
        Assert.Equal(("windows", AgentInfo.Version), (start.Platform, start.AgentVersion));

        var s = _store.State;
        Assert.Equal(identity, s.Paired);
        Assert.Equal("https://devices.pkbx.test", s.GatewayUrl);
        Assert.Equal(_platform.Key.PublicKey, s.TrustedKeys!["k1"]);
        Assert.True(_trust.Knows("k1"));
        // learnt from serverTime: offset = serverTime − device clock at the moment it was learnt
        Assert.Equal((long)(_platform.Now - _time.GetUtcNow()).TotalMilliseconds, s.OffsetMs);
        Assert.Equal(_platform.Now, _clock.Now);
        var version = Assert.IsType<VersionBody>(Assert.Single(s.Reports).Body);
        Assert.Equal(AgentInfo.Version, version.AgentVersion);
        Assert.False(string.IsNullOrEmpty(version.Os));
    }

    [Fact]
    public async Task Pair_status_is_signed_by_the_device_with_the_pairing_id_as_kid()
    {
        _api.OnPairStatus = _ => Paired();

        var run = NewPairing().RunAsync(TestContext.Current.CancellationToken);
        await Drive(run);
        await run;

        var env = Assert.Single(_api.Bodies<Envelope>("pair_status"));
        Assert.Equal("pr_1", env.Kid);
        Assert.True(Ed25519Verifier.Instance.Verify(_store.Key!.PublicKey,
            SigningInput.Of(EnvelopeType.PairStatus, env.Payload), env.Sig));
        var payload = DeviceJson.Deserialize<PairStatusPayload>(env.Payload);
        Assert.Equal("pr_1", payload.PairingId);
    }

    [Fact]
    public async Task Pair_status_is_polled_every_poll_ms()
    {
        _api.OnPairStatus = _ => Pending();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = NewPairing().RunAsync(cts.Token);
        await Drive(run, () => _api.Bodies<Envelope>("pair_status").Count() >= 1);
        var first = _time.GetUtcNow();
        await Drive(run, () => _api.Bodies<Envelope>("pair_status").Count() >= 2);

        Assert.InRange((_time.GetUtcNow() - first).TotalMilliseconds, 3000, 3500);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task An_expired_code_is_replaced_by_a_new_one_with_the_same_key()
    {
        var statusCalls = 0;
        _api.OnPairStatus = _ => ++statusCalls == 1
            ? new ApiResult<PairStatusResponse>.Ok(new PairStatusResponse("expired"))
            : Paired();

        var run = NewPairing().RunAsync(TestContext.Current.CancellationToken);
        await Drive(run);
        await run;

        Assert.Equal(["ABCD-2345", "ABCD-2346"], _codes.Select(c => c.Code));
        var starts = _api.Bodies<PairStartRequest>("pair").ToList();
        Assert.Equal(starts[0].PublicKey, starts[1].PublicKey);
    }

    [Fact]
    public async Task A_keyset_that_is_not_self_signed_does_not_pair()
    {
        var rogue = new FakePlatform("k1");
        _api.OnPairStatus = _ => _codesIssued == 1 ? Paired(keyset: _platform.Keyset(rogue)) : Pending();

        var run = NewPairing().RunAsync(TestContext.Current.CancellationToken);
        await Drive(run, () => _codesIssued >= 2);

        Assert.False(run.IsCompleted);
        Assert.Null(_store.State.Paired);
        Assert.True(_trust.IsEmpty);
        Assert.Equal(2, _codes.Count); // starts again with a new code
    }

    [Theory]
    [InlineData("other key")]
    [InlineData("other type")]
    public async Task A_pair_result_that_does_not_verify_does_not_pair(string how)
    {
        var bad = how == "other key"
            ? _platform.PairResult(signWith: DeviceKey.Generate())
            : _platform.PairResult(signAs: EnvelopeType.State);
        _api.OnPairStatus = _ => _codesIssued == 1 ? Paired(result: bad) : Pending();

        var run = NewPairing().RunAsync(TestContext.Current.CancellationToken);
        await Drive(run, () => _codesIssued >= 2);

        Assert.False(run.IsCompleted);
        Assert.Null(_store.State.Paired);
        Assert.Null(_store.State.TrustedKeys);
        Assert.True(_trust.IsEmpty);
    }

    [Fact]
    public async Task Existing_secrets_are_kept()
    {
        var credential = DeviceCredential.Generate();
        var key = DeviceKey.Generate();
        _store.SetSecrets(credential, key);
        _api.OnPairStatus = _ => Paired();

        var run = NewPairing().RunAsync(TestContext.Current.CancellationToken);
        await Drive(run);
        await run;

        Assert.Equal(credential.HashHex, Assert.Single(_api.Bodies<PairStartRequest>("pair")).CredentialHash);
        Assert.Equal(key.PublicKey, _store.Key!.PublicKey);
    }

    [Fact]
    public async Task A_rate_limited_start_waits_retry_after()
    {
        var calls = 0;
        var ok = _api.OnPair;
        _api.OnPair = r => ++calls == 1 ? new ApiResult<PairStartResponse>.RateLimited(TimeSpan.FromSeconds(30)) : ok(r);
        _api.OnPairStatus = _ => Paired();
        var started = _time.GetUtcNow();

        var run = NewPairing().RunAsync(TestContext.Current.CancellationToken);
        await Drive(run);
        await run;

        Assert.Equal(2, calls);
        Assert.True(_time.GetUtcNow() - started >= TimeSpan.FromSeconds(30));
    }
}
