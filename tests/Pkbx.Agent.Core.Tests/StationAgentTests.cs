using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Pkbx.Agent.Core.Dto;
using Pkbx.Agent.Core.Tests.Fakes;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public sealed class StationAgentTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pkbx-agent-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-11-23T18:00:00Z"));
    private readonly FakePlatform _platform = new();
    private readonly FakeDeviceApi _api = new();
    private readonly FakeGateway _gateway;
    private readonly AgentStore _store;
    private readonly StationAgent _agent;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<long> _seqs = new(); // every seq, in the order it left
    private StateResultDto _serverState;
    private Task? _run;

    public StationAgentTests()
    {
        _platform.Time = _time;
        _platform.SkewMs = 25_000; // the PC clock is 25 s slow
        _gateway = new FakeGateway(_platform);
        _serverState = _platform.State();
        _gateway.CurrentState = () => _serverState with { Nonce = Guid.NewGuid().ToString("N"), ServerTime = _platform.Now, IssuedAt = _platform.Now, ExpiresAt = _platform.Now.AddSeconds(30) };
        _gateway.Override = (name, body) => { LogSeqs(name, body); return null; };

        _store = new AgentStore(Path.Combine(_dir, "state.json"), new IdentityProtector());
        _store.SetSecrets(DeviceCredential.Generate(), DeviceKey.Generate());
        _store.Update(s => s with
        {
            Paired = new PairedIdentity(FakePlatform.DeviceId, FakePlatform.StationId, "ar_1", "PC 3"),
            GatewayUrl = "https://devices.pkbx.test",
            TrustedKeys = new Dictionary<string, string> { [_platform.Kid] = _platform.Key.PublicKey },
            KeysetEtag = "e1",
            ConfirmedCmdSeq = 0, // as pairing leaves it
        });
        _agent =new StationAgent(_api, _gateway, _store, _time, NullLogger.Instance, new Random(1));
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_run is not null) await Task.WhenAny(_run, Task.Delay(5_000));
        await _agent.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private void LogSeqs(string name, string body)
    {
        if (name == "report")
        {
            foreach (var e in DeviceJson.Deserialize<ReportsRequest>(body).Reports)
                _seqs.Enqueue(DeviceJson.Deserialize<ReportPayload>(e.Payload).Seq);
            return;
        }
        var env = DeviceJson.Deserialize<EnvelopeDto>(body);
        using var doc = System.Text.Json.JsonDocument.Parse(env.Payload);
        _seqs.Enqueue(doc.RootElement.GetProperty("seq").GetInt64());
    }

    private StateResultDto Unlock(long cmdSeq, double minutes, string? sessionId = "ses_1", long? rev = null) =>
        _platform.State(cmdSeq, "unlock", "unlocked", sessionId, _platform.Now.AddMinutes(minutes),
            screen: sessionId is null ? "hold" : "unlocked", rev: rev ?? cmdSeq + 1);

    private async Task Start()
    {
        _run = _agent.RunAsync(_stop.Token);
        await Until(() => _gateway.Current is { } c && c.Emitted.Any(e => e.Name == "hello"));
    }

    /// <summary>Waits in real time (fake time frozen) for a condition reached without any timer.</summary>
    private static async Task Until(Func<bool> condition, int timeoutMs = 3_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("condition not reached");
            await Task.Delay(5);
        }
    }

    /// <summary>Moves fake time forward in small steps, letting the agent's loops run between them.</summary>
    private async Task Advance(TimeSpan by, TimeSpan? step = null)
    {
        var end = _time.GetUtcNow() + by;
        var s = step ?? TimeSpan.FromMilliseconds(250);
        while (_time.GetUtcNow() < end)
        {
            var next = _time.GetUtcNow() + s > end ? end - _time.GetUtcNow() : s;
            _time.Advance(next);
            await Task.Delay(2);
        }
    }

    private void Push(StateResultDto state, EnvelopeType? signAs = null)
    {
        _serverState = state;
        _gateway.Current!.Push("state", _gateway.StatePush(state, signAs));
    }

    private IEnumerable<AckPayload> Acks() =>
        _gateway.Connections.SelectMany(c => c.Emitted).Where(e => e.Name == "ack")
            .Select(e => DeviceJson.Deserialize<AckPayload>(DeviceJson.Deserialize<EnvelopeDto>(e.Body).Payload));

    private IEnumerable<ReportBody> SentReports() =>
        _gateway.Connections.SelectMany(c => c.Emitted).Where(e => e.Name == "report")
            .SelectMany(e => DeviceJson.Deserialize<ReportsRequest>(e.Body).Reports)
            .Select(e => DeviceJson.Deserialize<ReportPayload>(e.Payload).Body);

    [Fact]
    public async Task Hello_is_the_first_message_and_carries_the_lock_state()
    {
        await Start();
        var first = _gateway.Current!.Emitted.First();
        Assert.Equal("hello", first.Name);
        var hello = DeviceJson.Deserialize<SyncPayload>(DeviceJson.Deserialize<EnvelopeDto>(first.Body).Payload);
        Assert.Equal(("windows", "locked", "e1"), (hello.Platform, hello.LockState, hello.KeysetEtag));
    }

    [Fact]
    public async Task A_pushed_unlock_opens_the_station_within_a_second_and_is_acked_once()
    {
        await Start();
        await Until(() => _agent.View.Online);

        var pushedAt = Environment.TickCount64;
        Push(Unlock(cmdSeq: 1, minutes: 60));
        await Until(() => _agent.LockState == LockState.Unlocked, timeoutMs: 1_000);
        Assert.True(Environment.TickCount64 - pushedAt < 1_000);

        await Until(() => Acks().Any());
        Push(_platform.State(1, "unlock", "unlocked", "ses_1", _serverState.Command.EndsAt, screen: "unlocked", rev: 2)); // same command again
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var ack = Assert.Single(Acks());
        Assert.Equal((1L, "applied", "unlocked", (string?)null), (ack.CmdSeq, ack.Result, ack.LockState, ack.Reason));
    }

    [Fact]
    public async Task The_station_locks_at_ends_at_with_no_network_and_reports_usage_offline_later()
    {
        await Start();
        await Until(() => _agent.View.Online);
        var endsAt = _platform.Now.AddMinutes(30);
        Push(_platform.State(1, "unlock", "unlocked", "ses_1", endsAt, screen: "unlocked", rev: 2));
        await Until(() => _agent.LockState == LockState.Unlocked);

        // the network goes away: socket closed, gateway unreachable
        _gateway.Refuse = () => throw new TimeoutException("unreachable");
        _gateway.Current!.Close();

        var lockAt = endsAt.AddMilliseconds(-_platform.SkewMs); // endsAt on the device clock
        await Advance(lockAt - _time.GetUtcNow() - TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
        Assert.Equal(LockState.Unlocked, _agent.LockState);
        await Advance(TimeSpan.FromMilliseconds(500));
        Assert.Equal(LockState.Locked, _agent.LockState);

        var usage = Assert.IsType<UsageBody>(Assert.Single(_store.State.Reports, r => r.Body is UsageBody).Body);
        Assert.True(usage.Offline);
        Assert.Equal(endsAt, usage.EndedAt);

        // the network comes back: the usage report goes out
        _gateway.Refuse = () => null;
        await Advance(TimeSpan.FromSeconds(30));
        await Until(() => SentReports().OfType<UsageBody>().Any());
        Assert.DoesNotContain(_store.State.Reports, r => r.Body is UsageBody);
    }

    [Fact]
    public async Task With_the_socket_down_a_lock_change_waits_for_the_next_hello()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 1));
        await Until(() => _agent.LockState == LockState.Unlocked);
        _gateway.Refuse = () => "internal";
        _gateway.Current!.Close();
        var syncs = Sent("sync").Count();

        await Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1)); // locks at endsAt: a lock change to tell
        var attempts = _gateway.Attempts;
        await Advance(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1));
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.Equal(LockState.Locked, _agent.LockState);
        Assert.Equal(syncs, Sent("sync").Count()); // nothing to send with the socket down
        Assert.Empty(_api.Calls);                  // and no HTTP after pairing
        Assert.InRange(_gateway.Attempts - attempts, 3, 10); // backoff: ... 8, 10, 10 s

        // the gateway comes back: the hello tells the lock, then the usage report follows
        var before = _gateway.Connections.Count;
        _gateway.Refuse = () => null;
        await Advance(TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(250));
        await Until(() => Sent("hello", _gateway.Connections.Skip(before)).Any());
        Assert.Equal("locked", Sent("hello", _gateway.Connections.Skip(before)).First().LockState);
        await Until(() => SentReports().OfType<UsageBody>().Any());
        Assert.True(SentReports().OfType<UsageBody>().Single().Offline);
    }

    [Fact]
    public async Task Closing_replaced_never_reconnects_and_keeps_the_end_time_lock()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 2));
        await Until(() => _agent.LockState == LockState.Unlocked);
        _gateway.Current!.Close("replaced");

        await Advance(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(1));

        Assert.Equal(1, _gateway.Attempts);
        Assert.Equal(LockState.Locked, _agent.LockState);
        Assert.Empty(_api.Calls);
        Assert.False(_agent.View.Online);
    }

    [Fact]
    public async Task A_socket_revoked_followed_by_an_accepted_hello_keeps_the_credential()
    {
        await Start();
        await Until(() => _agent.View.Online);
        var credential = _store.Credential;
        Push(Unlock(1, 60));
        await Until(() => _agent.LockState == LockState.Unlocked);

        _gateway.Current!.Close("revoked"); // not signed: lock and confirm by connecting again
        await Until(() => _agent.View.Mode == AgentMode.SeeStaff);
        Assert.Equal(LockState.Locked, _agent.LockState);

        await Advance(TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100));
        await Until(() => _gateway.Connections.Count >= 2 && _agent.View.Online);

        Assert.NotEqual(AgentMode.SeeStaff, _agent.View.Mode); // an ordinary disconnect after all
        Assert.Equal(credential, _store.Credential);
        Assert.NotNull(_store.State.Paired);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task A_socket_revoked_confirmed_by_the_handshake_wipes_the_credential_and_pairs_again()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 60));
        await Until(() => _agent.LockState == LockState.Unlocked);
        _gateway.Refuse = () => "revoked"; // the handshake reads the credential afresh: final on its own
        _api.OnPair = _ => new ApiResult<PairStartResponse>.Ok(new PairStartResponse("pr_9", "WXYZ-2345", _platform.Now.AddMinutes(10), 3000));

        _gateway.Current!.Close("revoked");
        await Advance(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));
        await Until(() => _api.Bodies<PairStartRequest>("pair").Any());

        Assert.Equal(LockState.Locked, _agent.LockState);
        Assert.Null(_store.State.Paired);
        Assert.Null(_store.State.TrustedKeys);
        Assert.Equal("WXYZ-2345", _agent.View.PairingCode?.Code);
        Assert.All(_api.Calls, c => Assert.StartsWith("pair", c.Call));
    }

    [Fact]
    public async Task Seq_strictly_increases_across_reconnects()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 20));
        await Until(() => Acks().Any());
        _agent.ReportGameLaunched("g_1");
        _agent.RequestStop();
        _gateway.Current!.Close();
        await Advance(TimeSpan.FromMinutes(11), TimeSpan.FromSeconds(1)); // reconnect, syncs, the lock at endsAt

        var seqs = _seqs.ToArray();
        Assert.True(_gateway.Connections.Count >= 2);
        Assert.True(seqs.Length >= 6, $"only {seqs.Length} messages");
        Assert.Equal(seqs.OrderBy(s => s), seqs);
        Assert.Equal(seqs.Length, seqs.Distinct().Count());
        Assert.Equal(seqs.Max(), _store.State.Seq);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task A_forged_state_does_not_change_the_lock_and_is_acked_rejected()
    {
        await Start();
        await Until(() => _agent.View.Online);

        var forged = Unlock(5, 60);
        _gateway.Current!.Push("state", DeviceJson.Serialize(new StateResponse(
            EnvelopeDto.From(_platform.Seal(forged, EnvelopeType.State, signWith: DeviceKey.Generate())))));
        await Until(() => Acks().Any());

        Assert.Equal(LockState.Locked, _agent.LockState);
        var ack = Assert.Single(Acks());
        Assert.Equal((0L, "rejected", "bad_signature", "locked"), (ack.CmdSeq, ack.Result, ack.Reason, ack.LockState));
    }

    private IEnumerable<SyncPayload> Sent(string name, IEnumerable<FakeConnection>? on = null) =>
        (on ?? _gateway.Connections).SelectMany(c => c.Emitted).Where(e => e.Name == name)
            .Select(e => DeviceJson.Deserialize<SyncPayload>(DeviceJson.Deserialize<EnvelopeDto>(e.Body).Payload));

    [Fact]
    public async Task Hello_and_sync_carry_the_last_applied_command_never_a_rejected_one()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Assert.Equal(0L, Sent("hello").First().AppliedCmdSeq);

        Push(Unlock(cmdSeq: 5, minutes: 60));
        await Until(() => Acks().Any());
        await Advance(TimeSpan.FromMinutes(5.5), TimeSpan.FromSeconds(5));
        await Until(() => Sent("sync").Any());
        Assert.Equal(5L, Sent("sync").Last().AppliedCmdSeq);

        // an unlock already past its end is rejected: it never counts as applied
        Push(_platform.State(6, "unlock", "unlocked", "ses_2", _platform.Now.AddMinutes(-1), screen: "unlocked", rev: 8));
        await Until(() => Acks().Count() == 2);
        Assert.Equal("rejected", Acks().Last().Result);
        var syncs = Sent("sync").Count();
        await Advance(TimeSpan.FromMinutes(5.5), TimeSpan.FromSeconds(5));
        await Until(() => Sent("sync").Count() > syncs);
        Assert.Equal(5L, Sent("sync").Last().AppliedCmdSeq);
    }

    [Fact]
    public async Task A_command_in_the_hello_reply_is_acked_on_that_socket()
    {
        _serverState = Unlock(cmdSeq: 1, minutes: 60); // extended from the phone while the station was offline
        await Start();
        await Until(() => _agent.LockState == LockState.Unlocked);
        await Until(() => Acks().Any());

        var ack = Assert.Single(Acks());
        Assert.Equal((1L, "applied", "unlocked"), (ack.CmdSeq, ack.Result, ack.LockState));
    }

    [Fact]
    public async Task A_station_upgraded_from_0_1_0_omits_applied_cmd_seq_until_it_applies_a_command()
    {
        // state.json written by 0.1.0: no confirmedCmdSeq, but commands were applied
        _store.Update(s => s with { ConfirmedCmdSeq = null, LastAppliedCmdSeq = 40 });
        await using var upgraded = new StationAgent(_api, _gateway, _store, _time, NullLogger.Instance, new Random(3));
        var run = upgraded.RunAsync(_stop.Token);
        await Until(() => Sent("hello").Any());
        Assert.Null(Sent("hello").First().AppliedCmdSeq); // unknown, not 0: settled by acks alone

        Push(Unlock(cmdSeq: 41, minutes: 60));
        await Until(() => Acks().Any());
        await Advance(TimeSpan.FromMinutes(5.5), TimeSpan.FromSeconds(5));
        await Until(() => Sent("sync").Any());
        Assert.Equal(41L, Sent("sync").Last().AppliedCmdSeq);
        _stop.Cancel();
        await Task.WhenAny(run, Task.Delay(5_000, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_restart_keeps_the_applied_command_seq_for_the_next_hello()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(cmdSeq: 5, minutes: 60));
        await Until(() => Acks().Any());

        _stop.Cancel();
        await Task.WhenAny(_run!, Task.Delay(5_000, TestContext.Current.CancellationToken));
        await _agent.DisposeAsync();
        var before = _gateway.Connections.Count;

        using var stop = new CancellationTokenSource();
        await using var again = new StationAgent(_api, _gateway, _store, _time, NullLogger.Instance, new Random(2));
        var run = again.RunAsync(stop.Token);
        try
        {
            await Until(() => Sent("hello", _gateway.Connections.Skip(before)).Any());
            Assert.Equal(5L, Sent("hello", _gateway.Connections.Skip(before)).First().AppliedCmdSeq);
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAny(run, Task.Delay(5_000, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task An_unlock_already_past_its_end_is_acked_rejected_expired()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(_platform.State(3, "unlock", "unlocked", "ses_1", _platform.Now.AddSeconds(-1), screen: "unlocked", rev: 4));
        await Until(() => Acks().Any());

        Assert.Equal(LockState.Locked, _agent.LockState);
        var ack = Assert.Single(Acks());
        Assert.Equal((3L, "rejected", "expired"), (ack.CmdSeq, ack.Result, ack.Reason));
    }

    [Fact]
    public async Task A_hold_unlocks_sends_no_usage_and_refuses_game_reports()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 10, sessionId: null));
        await Until(() => _agent.LockState == LockState.Unlocked);
        _agent.ReportGameLaunched("g_1");

        await Advance(TimeSpan.FromMinutes(11), TimeSpan.FromSeconds(1));

        Assert.Equal(LockState.Locked, _agent.LockState);
        Assert.Empty(SentReports().OfType<UsageBody>());
        Assert.Empty(SentReports().OfType<GameLaunchedBody>());
    }

    [Fact]
    public async Task Game_launched_is_reported_once_per_game_and_session()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 60));
        await Until(() => _agent.LockState == LockState.Unlocked);

        _agent.ReportGameLaunched("g_1");
        _agent.ReportGameLaunched("g_1");
        _agent.ReportGameLaunched("g_2");
        await Until(() => SentReports().OfType<GameLaunchedBody>().Count() >= 2);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(
            [new GameLaunchedBody("ses_1", "g_1"), new GameLaunchedBody("ses_1", "g_2")],
            SentReports().OfType<GameLaunchedBody>());
    }

    [Fact]
    public async Task The_lock_at_ends_at_is_told_by_a_sync_and_usage_follows()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 2));
        await Until(() => _agent.LockState == LockState.Unlocked);
        var syncsBefore = _gateway.Current!.Emitted.Count(e => e.Name == "sync");

        await Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        await Until(() => _gateway.Current!.Emitted.Count(e => e.Name == "sync") > syncsBefore);

        var sync = _gateway.Current!.Emitted.Last(e => e.Name == "sync");
        Assert.Equal("locked", DeviceJson.Deserialize<SyncPayload>(DeviceJson.Deserialize<EnvelopeDto>(sync.Body).Payload).LockState);
        await Until(() => SentReports().OfType<UsageBody>().Any());
        Assert.False(SentReports().OfType<UsageBody>().Single().Offline);
    }

    [Fact]
    public async Task A_dropped_socket_reconnects_and_says_hello_again()
    {
        await Start();
        await Until(() => _agent.View.Online);
        _gateway.Current!.Close();

        await Advance(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(50));
        await Until(() => _gateway.Connections.Count == 2 && _gateway.Connections[1].Emitted.Any());

        Assert.Equal("hello", _gateway.Connections[1].Emitted.First().Name);
    }

    [Fact]
    public async Task An_emit_that_times_out_drops_the_socket_and_reconnects()
    {
        await Start();
        await Until(() => _agent.View.Online);
        var log = _gateway.Override;
        _gateway.Override = (name, body) => name == "ack" ? throw new TimeoutException("no ack") : log(name, body);

        Push(Unlock(1, 60));
        await Until(() => _agent.LockState == LockState.Unlocked);
        await Advance(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(50));

        await Until(() => _gateway.Connections.Count >= 2 && _gateway.Connections[^1].Emitted.Any(e => e.Name == "hello"));
        Assert.True(_gateway.Connections[0].IsClosed);
        Assert.Empty(_api.Calls); // the lost ack is not retried over HTTP: the next hello confirms the command
        await Until(() => Sent("hello", _gateway.Connections.Skip(1)).Any());
        Assert.Equal(1L, Sent("hello", _gateway.Connections.Skip(1)).First().AppliedCmdSeq);
    }

    [Fact]
    public async Task A_batch_the_socket_refuses_as_malformed_is_dropped_and_does_not_block_the_queue()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 60));
        await Until(() => _agent.LockState == LockState.Unlocked);

        var log = _gateway.Override;
        var refusedOnce = false;
        _gateway.Override = (name, body) =>
        {
            if (name != "report" || refusedOnce) return log(name, body);
            refusedOnce = true;
            return """{"ok":false,"error":"malformed"}""";
        };

        _agent.ReportGameLaunched("g_bad");
        await Until(() => refusedOnce && _store.State.Reports.Count == 0);
        _agent.RequestStop();
        await Advance(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));

        await Until(() => SentReports().OfType<StopBody>().Any());
        Assert.Empty(_store.State.Reports);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task Busy_and_rate_limited_handshakes_keep_backing_off()
    {
        await Start();
        await Until(() => _agent.View.Online);
        var credential = _store.Credential;
        var codes = new Queue<string>(["busy", "rate_limited"]);
        _gateway.Refuse = () => codes.Count > 0 ? codes.Dequeue() : null;
        _gateway.Current!.Close();

        await Advance(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100));
        await Until(() => _gateway.Connections.Count == 2 && _agent.View.Online);

        Assert.Equal(4, _gateway.Attempts); // first connect, busy, rate_limited, accepted
        Assert.Equal(credential, _store.Credential);
        Assert.NotEqual(AgentMode.SeeStaff, _agent.View.Mode);
    }

    [Fact]
    public async Task A_report_is_never_sent_before_the_hello_is_accepted()
    {
        await Start();
        await Until(() => _agent.View.Online);
        Push(Unlock(1, 60));
        await Until(() => _agent.LockState == LockState.Unlocked);
        _gateway.Refuse = () => "internal";
        _gateway.Current!.Close();

        _agent.RequestStop(); // buffered as data while disconnected
        await Advance(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
        Assert.Empty(SentReports().OfType<StopBody>());
        Assert.Empty(_api.Calls);

        _gateway.Refuse = () => null;
        await Advance(TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(250));
        await Until(() => SentReports().OfType<StopBody>().Any());

        var last = _gateway.Connections[^1].Emitted.ToArray();
        Assert.Equal("hello", last[0].Name);
        long SeqOf(string body) => DeviceJson.Deserialize<ReportPayload>(DeviceJson.Deserialize<ReportsRequest>(body).Reports[0].Payload).Seq;
        var hello = Sent("hello", [_gateway.Connections[^1]]).Single();
        Assert.True(SeqOf(last.First(e => e.Name == "report").Body) > hello.Seq);
    }

    [Fact]
    public async Task A_socket_stale_seq_also_jumps_ahead()
    {
        await Start();
        await Until(() => _agent.View.Online);
        var log = _gateway.Override;
        var stale = true;
        _gateway.Override = (name, body) =>
        {
            if (name == "ack" && stale) { stale = false; return """{"ok":false,"error":"stale_seq"}"""; }
            return log(name, body);
        };
        var before = _store.State.Seq;

        Push(Unlock(1, 60));
        await Until(() => !stale);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.True(_store.State.Seq >= before + StationAgent.StaleSeqJump);
    }

    [Fact]
    public async Task A_notice_disappears_at_its_expiry_with_no_new_state()
    {
        await Start();
        await Until(() => _agent.View.Online);
        NoticeDto Staff(string id, double seconds) => new(id, "notice.staff",
            new Dictionary<string, System.Text.Json.JsonElement> { ["text"] = System.Text.Json.JsonSerializer.SerializeToElement(id) },
            "info", _platform.Now.AddSeconds(seconds));
        Push(_platform.State(0, "none", "locked", notices: [Staff("staff-1", 3), Staff("staff-2", 60)], rev: 2));
        await Until(() => _agent.View.Notices.Count == 2);

        var changes = 0;
        _agent.Changed += _ => Interlocked.Increment(ref changes);
        await Advance(TimeSpan.FromSeconds(3) + TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        await Until(() => _agent.View.Notices.Count == 1);

        Assert.Equal("staff-2", _agent.View.Notices.Single().Id);
        Assert.True(changes > 0);

        Push(_platform.State(0, "none", "locked", rev: 3)); // the whole list, now empty
        await Until(() => _agent.View.Notices.Count == 0);
    }

}
