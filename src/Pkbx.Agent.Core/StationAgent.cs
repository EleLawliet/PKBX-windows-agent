using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Pkbx.Agent.Core.Dto;
using Pkbx.Agent.Core.Gateway;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>
/// The station agent's loop (protocol §3–§7): pairs when needed, holds the gateway socket
/// (hello first, reconnect policy), applies every verified state in arrival order, acks each new
/// command once, polls over HTTP every <c>nextPollMs</c>, syncs for the QR, every 5 minutes and
/// after uncommanded lock changes, and sends buffered reports. One device message is in flight at
/// a time across both transports, in <c>seq</c> order.
/// </summary>
public sealed class StationAgent : IAsyncDisposable
{
    private static readonly TimeSpan SyncMaxInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QrLead = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QrRetryMax = TimeSpan.FromSeconds(30);
    private const int MaxReportsPerBatch = 50;
    private const long DefaultPollMs = 600_000;

    /// <summary>How far <c>seq</c> jumps after <c>stale_seq</c>; see <see cref="RecoverFromStaleSeq"/>.</summary>
    public const long StaleSeqJump = 100_000;

    [ThreadStatic] private static bool t_commanded;

    private readonly IDeviceApi _api;
    private readonly IGatewayConnector _connector;
    private readonly AgentStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Random _random;
    private readonly ServerClock _clock;
    private readonly SeqCounter _seq;
    private readonly KeysetTrust _trust;
    private readonly StationStateMachine _machine;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly AsyncSignal _syncSignal = new();
    private readonly AsyncSignal _flushSignal = new();
    private readonly AsyncSignal _pollSignal = new();
    private readonly AsyncSignal _gatewaySignal = new();
    private readonly Lock _gate = new();
    private readonly HashSet<(string SessionId, string GameId)> _launched = [];

    private StateVerifier _verifier;
    private Channel<Incoming> _inbox = Channel.CreateUnbounded<Incoming>();
    private CancellationTokenSource? _session;
    private volatile IGatewayConnection? _socket;
    private volatile bool _helloAccepted;
    private volatile bool _replaced;
    private volatile bool _seeStaff;
    private volatile bool _unpairRequested;
    private volatile bool _lockChangePending;
    private volatile bool _httpOk;
    private volatile bool _booting;
    private DeviceCredential _credential;
    private DeviceKey? _key;
    private PairingCode? _code;
    private StateResult? _last;
    private Strings? _strings;
    private Brand? _brand;
    private Games? _games;
    private long _nextPollMs = DefaultPollMs;
    private long _confirmedCmdSeq;
    private long _lastSyncTimestamp;
    private DateTimeOffset? _qrRefreshAt;
    private TimeSpan _qrRetry;
    private AgentView _view = AgentView.Initial;

    public StationAgent(
        IDeviceApi api, IGatewayConnector connector, AgentStore store, TimeProvider time, ILogger log, Random? random = null)
    {
        _api = api;
        _connector = connector;
        _store = store;
        _time = time;
        _log = log;
        _random = random ?? Random.Shared;
        var s = store.State;
        _clock = new ServerClock(time, s.OffsetMs);
        _seq = new SeqCounter(store);
        _trust = new KeysetTrust(Ed25519Verifier.Instance, s.TrustedKeys, s.KeysetEtag);
        _verifier = new StateVerifier(Ed25519Verifier.Instance, s.LastAppliedRev, s.LastAppliedCmdSeq);
        _machine = new StationStateMachine(_clock, time, store, OnStationEvent,
            onStoreError: e => _log.LogError(e, "Saving the running session failed; carrying on from memory"));
        _strings = s.Strings.ToModel();
        _brand = s.Brand.ToModel();
        _games = s.Games.ToModel();
        _confirmedCmdSeq = s.ConfirmedCmdSeq;
        _lastSyncTimestamp = time.GetTimestamp();
    }

    /// <summary>Raised on every change of <see cref="View"/>.</summary>
    public event Action<AgentView>? Changed;

    public AgentView View => Volatile.Read(ref _view);

    /// <summary>serverNow − deviceNow right now (the view's copy is from its last change).</summary>
    public long OffsetMs => _clock.OffsetMs;
    public LockState LockState => _machine.LockState;

    /// <summary>
    /// A Random per loop: <see cref="System.Random"/> is not thread-safe, and one shared by the
    /// loops gets corrupted and returns 0 forever, which turns every backoff into a busy loop.
    /// </summary>
    private Random NewRandom()
    {
        lock (_gate) return new Random(_random.Next());
    }

    private bool IsOnline => _helloAccepted || _httpOk;

    private bool IsPaired =>
        _store.State.Paired is not null && _store.Credential is not null && _store.Key is not null && !_trust.IsEmpty;

    private Identity Me => _store.State.Paired!.ToIdentity();

    // ------------------------------------------------------------------ lifecycle

    public async Task RunAsync(CancellationToken ct)
    {
        _booting = true;
        _machine.Boot();
        _booting = false;
        Publish();

        while (!ct.IsCancellationRequested)
        {
            if (!IsPaired)
            {
                _machine.LockNow(LockReason.Unpaired);
                await PairAsync(ct).ConfigureAwait(false);
            }

            _credential = _store.Credential!.Value;
            _key = _store.Key!;
            _inbox = Channel.CreateUnbounded<Incoming>(new UnboundedChannelOptions { SingleReader = true });
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _session = session;
            var loops = new[]
            {
                Loop("state", StateLoopAsync, session.Token),
                Loop("socket", SocketLoopAsync, session.Token),
                Loop("poll", PollLoopAsync, session.Token),
                Loop("sync", SyncLoopAsync, session.Token),
                Loop("reports", FlushLoopAsync, session.Token),
            };
            await Task.WhenAll(loops).ConfigureAwait(false);

            if (_unpairRequested) Wipe();
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task Loop(string name, Func<CancellationToken, Task> body, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await body(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _log.LogError(e, "Agent {Loop} loop failed; restarting it", name);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task PairAsync(CancellationToken ct)
    {
        var pairing = new Pairing(_api, _store, _clock, _trust, _time, _log, NewRandom());
        pairing.CodeShown += code =>
        {
            _code = code;
            Publish();
        };
        await pairing.RunAsync(ct).ConfigureAwait(false);
        _code = null;
        _seeStaff = false;
        _verifier = new StateVerifier(Ed25519Verifier.Instance);
        _confirmedCmdSeq = 0;
        _flushSignal.Set(); // the version report
        Publish();
    }

    /// <summary>Revoked / repair required, confirmed over HTTP: forget the pairing and pair again.</summary>
    private void RequestUnpair()
    {
        _log.LogWarning("Device unpaired by the server (confirmed); wiping the credential and pairing again");
        _machine.LockNow(LockReason.Unpaired);
        _unpairRequested = true;
        _session?.Cancel();
    }

    private void Wipe()
    {
        _unpairRequested = false;
        _socket = null;
        _helloAccepted = false;
        _replaced = false;
        _store.Unpair();
        _trust.Clear();
        _verifier = new StateVerifier(Ed25519Verifier.Instance);
        _last = null;
        _qrRefreshAt = null;
        lock (_gate) _launched.Clear();
        Publish();
    }

    public async ValueTask DisposeAsync()
    {
        _machine.Dispose();
        if (_socket is { } s) await s.DisposeAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ shell requests

    /// <summary>The player launched a game from the launcher: report it once per game and session (§5 rule 10).</summary>
    public void ReportGameLaunched(string gameId)
    {
        if (_machine.Running?.SessionId is not { } sessionId)
        {
            _log.LogInformation("Game {GameId} launched outside a session; not reported", gameId);
            return;
        }
        lock (_gate)
            if (!_launched.Add((sessionId, gameId))) return;
        Buffer(new GameLaunchedBody(sessionId, gameId));
    }

    public void RequestStop()
    {
        if (_machine.Running?.SessionId is not { } sessionId) return;
        Buffer(new StopBody(sessionId));
    }

    public void ReportTamper(string signal, long? gapMs = null) => Buffer(new TamperBody(signal, gapMs));

    private void Buffer(ReportBody body, DateTimeOffset? occurredAt = null)
    {
        var report = new BufferedReport(occurredAt ?? _clock.Now, body);
        try
        {
            _store.Update(s => s with { Reports = [.. s.Reports, report] });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // never let a full disk stop a lock (this runs on the end timer too); the report is lost
            _log.LogError(e, "Could not buffer the {Kind} report", body.GetType().Name);
            return;
        }
        _flushSignal.Set();
    }

    // ------------------------------------------------------------------ station events

    private void OnStationEvent(StationEvent e)
    {
        switch (e)
        {
            case StationEvent.Locked locked:
                if (locked.Usage is { } u)
                    Buffer(new UsageBody(u.SessionId, u.StartedAt, u.EndedAt, Offline: !IsOnline), u.EndedAt);
                lock (_gate) _launched.Clear();
                if (!t_commanded && !_booting) MarkLockChange();
                _log.LogInformation("Locked ({Reason}, session {SessionId})", locked.Reason, locked.SessionId);
                break;
            case StationEvent.Unlocked unlocked:
                if (!t_commanded && !_booting) MarkLockChange();
                _log.LogInformation("Unlocked (session {SessionId} until {EndsAt:o})", unlocked.SessionId, unlocked.EndsAt);
                break;
        }
        _flushSignal.Set();
        Publish();
    }

    private void MarkLockChange()
    {
        _lockChangePending = true;
        _syncSignal.Set();
    }

    // ------------------------------------------------------------------ states

    private sealed record Incoming(
        EnvelopeDto Result, SignedKeysetDto? Keyset, string? KeysetEtag, EnvelopeType Type, string Via,
        TaskCompletionSource<bool> Done);

    private async Task<bool> EnqueueAsync(EnvelopeDto result, SignedKeysetDto? keyset, string? etag, EnvelopeType type, string via, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _inbox.Writer.WriteAsync(new Incoming(result, keyset, etag, type, via, done), ct).ConfigureAwait(false);
        return await done.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task StateLoopAsync(CancellationToken ct)
    {
        await foreach (var item in _inbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                item.Done.TrySetResult(await HandleStateAsync(item, ct).ConfigureAwait(false));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogError(e, "Handling a state ({Via}) failed", item.Via);
                item.Done.TrySetResult(false);
            }
        }
    }

    /// <returns>True when the state verified (applied, or stale).</returns>
    private async Task<bool> HandleStateAsync(Incoming item, CancellationToken ct)
    {
        TrustedKeys? candidate = null;
        if (item.Keyset is { } keyset)
        {
            try
            {
                var keys = DeviceJson.Deserialize<KeysetPayloadDto>(keyset.Payload).ToKeyMap();
                candidate = _trust.Candidate(keys, keyset.Payload, keyset.ToSignatures(), item.KeysetEtag);
            }
            catch (JsonException e)
            {
                _log.LogWarning(e, "Keyset payload malformed");
            }
            if (candidate is null)
            {
                _log.LogWarning("State ({Via}) refused: its keyset is not co-signed by a trusted key", item.Via);
                return false;
            }
        }

        var outcome = _verifier.Verify(item.Result.ToEnvelope(), item.Type, candidate ?? _trust.Current,
            DeviceJson.ParseStateResult, Me, _clock.DeviceNowMs, _clock.OffsetMs);

        switch (outcome)
        {
            case VerifyOutcome.Rejected rejected:
                _log.LogWarning("State ({Via}) rejected: {Failure}", item.Via, rejected.Failure);
                if (rejected.Failure.ToRejectReason() is { } reason)
                    await SendAckAsync(_verifier.LastAppliedCmdSeq, "rejected", Wire.Of(reason), ct).ConfigureAwait(false);
                return false;

            case VerifyOutcome.Stale stale:
                _log.LogDebug("State ({Via}) stale: rev {Rev} below {Last}", item.Via, stale.Rev, _verifier.LastAppliedRev);
                return true;

            case VerifyOutcome.Accepted accepted:
                var r = accepted.Result;
                if (item.Via == "poll" && _helloAccepted && r.Rev <= _verifier.LastAppliedRev)
                {
                    _log.LogDebug("Poll state rev {Rev} verified, not used (socket up)", r.Rev);
                    return true;
                }
                await ApplyAsync(accepted, candidate, ct).ConfigureAwait(false);
                return true;
        }
        return false;
    }

    private async Task ApplyAsync(VerifyOutcome.Accepted accepted, TrustedKeys? candidate, CancellationToken ct)
    {
        var r = accepted.Result;
        _clock.Learn(r.ServerTime);

        var applied = ApplyResult.Applied;
        if (!accepted.StaleCommand)
        {
            t_commanded = accepted.FreshCommand;
            try
            {
                applied = _machine.Apply(r.Command);
            }
            finally
            {
                t_commanded = false;
            }
        }

        if (candidate is not null) _trust.Commit(candidate);
        _verifier.MarkApplied(r);
        // appliedCmdSeq: only a command actually applied, never a rejected one (§4); kept in memory too,
        // so a failed save still confirms it on the next hello or sync of this run
        if (accepted.FreshCommand && applied == ApplyResult.Applied) _confirmedCmdSeq = r.Command.Seq;
        var gatewayChanged = r.GatewayUrl != _store.State.GatewayUrl;
        try
        {
            _store.Update(s => s with
            {
                GatewayUrl = r.GatewayUrl,
                OffsetMs = _clock.OffsetMs,
                LastAppliedRev = _verifier.LastAppliedRev,
                LastAppliedCmdSeq = _verifier.LastAppliedCmdSeq,
                ConfirmedCmdSeq = _confirmedCmdSeq,
                TrustedKeys = candidate?.Keys ?? s.TrustedKeys,
                KeysetEtag = candidate is null ? s.KeysetEtag : candidate.Etag,
                Strings = r.Strings?.ToDto() ?? s.Strings,
                Brand = r.Brand?.ToDto() ?? s.Brand,
                Games = r.Games?.ToDto() ?? s.Games,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogError(e, "Saving the applied state failed; carrying on from memory");
        }

        _last = r;
        _seeStaff = false;
        if (r.Strings is not null) _strings = r.Strings;
        if (r.Brand is not null) _brand = r.Brand;
        if (r.Games is not null) _games = r.Games;
        if (r.Qr is null) _qrRefreshAt = null;
        else if (_view.Qr?.Token != r.Qr.Token)
        {
            _qrRefreshAt = r.Qr.ExpiresAt - QrLead;
            _qrRetry = TimeSpan.Zero;
        }
        if (gatewayChanged) _gatewaySignal.Set();
        _syncSignal.Set();
        Publish();

        if (accepted.FreshCommand)
        {
            var ok = applied == ApplyResult.Applied;
            await SendAckAsync(r.Command.Seq, ok ? "applied" : "rejected", ok ? null : Wire.Of(RejectReason.Expired), ct)
                .ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ sending (one in flight, both transports)

    private Envelope Seal(EnvelopeType type, string payload) =>
        new EnvelopeSigner(_key!).Seal(type, Me.DeviceId, payload);

    private string LockStateWire => Wire.Of(_machine.LockState);

    private async Task<T> Exclusive<T>(Func<Task<T>> body, CancellationToken ct)
    {
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await body().ConfigureAwait(false);
        }
        finally
        {
            _send.Release();
        }
    }

    /// <summary>Emits over the socket; null when the socket is not usable (the caller falls back to HTTP).</summary>
    private async Task<SocketReply?> TryEmitAsync(IGatewayConnection socket, string name, string body, CancellationToken ct)
    {
        try
        {
            var reply = DeviceJson.Deserialize<SocketReply>(await socket.EmitAsync(name, body, ct).ConfigureAwait(false));
            if (!reply.Ok) HandleSocketError(reply.Error);
            return reply;
        }
        catch (Exception e) when (e is TimeoutException or GatewayClosedException or JsonException)
        {
            _log.LogWarning("Socket {Event} failed: {Error}", name, e.Message);
            if (e is TimeoutException)
            {
                // no answer: treat the path as dead (half-open) and let the socket loop reconnect
                _log.LogWarning("Dropping the gateway connection after an unanswered {Event}", name);
                _ = socket.DisposeAsync().AsTask();
            }
            return null;
        }
    }

    /// <summary>
    /// The server has seen a higher <c>seq</c> than ours: <c>state.json</c> went back in time (a
    /// restored disk image, Deep Freeze, a backup). Climbing one by one would take hours with the
    /// station offline, so jump far ahead in one step; <c>seq</c> only has to keep increasing.
    /// </summary>
    private void RecoverFromStaleSeq(string via)
    {
        var from = _store.State.Seq;
        _seq.AtLeast(from + StaleSeqJump);
        _log.LogWarning("stale_seq from the server ({Via}): seq {From} was behind; jumped to {To}", via, from, _store.State.Seq);
    }

    private void HandleSocketError(string? error)
    {
        _log.LogWarning("Gateway answered ok:false {Error}", error);
        if (error == "stale_seq") RecoverFromStaleSeq("socket");
        if (error == "unauthorized") LockSeeStaff();
    }

    private void LockSeeStaff()
    {
        _seeStaff = true;
        _machine.LockNow(LockReason.SeeStaff);
        Publish();
    }

    private Task SendAckAsync(long cmdSeq, string result, string? reason, CancellationToken ct) => Exclusive(async () =>
    {
        string Payload() => DeviceJson.Serialize(new AckPayload(Me.DeviceId, Me.StationId, _seq.Next(), _clock.DeviceNow,
            cmdSeq, result, LockStateWire, reason));

        if (_helloAccepted && _socket is { } socket)
        {
            var reply = await TryEmitAsync(socket, "ack", DeviceJson.Serialize(EnvelopeDto.From(Seal(EnvelopeType.Ack, Payload()))), ct)
                .ConfigureAwait(false);
            if (reply is not null) return true;
        }
        var http = await _api.AckAsync(_credential, Seal(EnvelopeType.Ack, Payload()), ct).ConfigureAwait(false);
        return Note(http);
    }, ct);

    private async Task<bool> FlushReportsAsync(CancellationToken ct)
    {
        var pending = _store.State.Reports.Take(MaxReportsPerBatch).ToList();
        if (pending.Count == 0) return true;

        var delivered = await Exclusive(async () =>
        {
            IReadOnlyList<Envelope> Seal() => [.. pending.Select(p => this.Seal(EnvelopeType.Report, DeviceJson.Serialize(
                new ReportPayload(Me.DeviceId, Me.StationId, _seq.Next(), _clock.DeviceNow, p.OccurredAt, p.Body))))];

            if (_helloAccepted && _socket is { } socket)
            {
                var body = DeviceJson.Serialize(new ReportsRequest([.. Seal().Select(EnvelopeDto.From)]));
                if (await TryEmitAsync(socket, "report", body, ct).ConfigureAwait(false) is { Ok: true } reply)
                {
                    LogReportResults(reply.Results);
                    return true;
                }
            }
            var http = await _api.ReportsAsync(_credential, Seal(), ct).ConfigureAwait(false);
            if (http is ApiResult<ReportsResponse>.Ok ok) LogReportResults(ok.Value.Results);
            if (http is ApiResult<ReportsResponse>.Failed { Status: >= 400 and < 500 and not 408 } refused)
            {
                // the server will never take this batch (malformed, validation, too large): retrying it
                // forever would block every later usage/stop/extension report, so drop it and say so
                _log.LogError("Server refused {Count} reports ({Status} {Error}); dropping them: {Kinds}",
                    pending.Count, refused.Status, refused.Error, string.Join(", ", pending.Select(p => p.Body.GetType().Name)));
                _httpOk = true;
                return true;
            }
            return Note(http);
        }, ct).ConfigureAwait(false);

        if (delivered) _store.Update(s => s with { Reports = [.. s.Reports.Skip(pending.Count)] });
        return delivered;
    }

    private void LogReportResults(IReadOnlyList<ReportResultDto>? results)
    {
        if ((results ?? []).Any(r => r.Status == "stale_seq" || r.Reason == "stale_seq")) RecoverFromStaleSeq("report");
        foreach (var r in results ?? [])
            if (r.Status != "accepted")
                _log.LogWarning("Report seq {Seq}: {Status} {Reason}", r.Seq, r.Status, r.Reason);
    }

    /// <summary>Records what an HTTP answer says about the network and auth; true for Ok.</summary>
    private bool Note<T>(ApiResult<T> result)
    {
        switch (result)
        {
            case ApiResult<T>.Ok:
                _httpOk = true;
                return true;
            case ApiResult<T>.Auth auth:
                _httpOk = true;
                if (auth.Error.NeedsRepair()) RequestUnpair();
                else LockSeeStaff();
                return false;
            case ApiResult<T>.StaleSeq:
                _httpOk = true;
                RecoverFromStaleSeq("http");
                return false;
            default:
                _httpOk = false;
                _log.LogWarning("HTTP call failed: {Result}", result);
                return false;
        }
    }

    // ------------------------------------------------------------------ socket

    private async Task SocketLoopAsync(CancellationToken ct)
    {
        var policy = new ReconnectPolicy(NewRandom());
        while (!ct.IsCancellationRequested)
        {
            if (_replaced || _store.State.GatewayUrl is not { } url)
            {
                if (!_replaced) _log.LogInformation("No gateway URL: running on the HTTP poll alone");
                await _gatewaySignal.WaitAsync(Timeout.InfiniteTimeSpan, _time, ct).ConfigureAwait(false);
                continue;
            }

            IGatewayConnection connection;
            try
            {
                connection = await _connector.ConnectAsync(new Uri(url), _credential, ct).ConfigureAwait(false);
            }
            catch (GatewayRefusedException refused)
            {
                _log.LogWarning("Gateway refused the handshake: {Code}", refused.Code);
                if (refused.Code is "revoked" or "repair_required") await SuspectAuthAsync(refused.Code, ct).ConfigureAwait(false);
                else if (refused.Code == "unauthorized") LockSeeStaff();
                await Task.Delay(policy.NextDelay(), _time, ct).ConfigureAwait(false);
                continue;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning("Gateway connection failed: {Error}", e.Message);
                await Task.Delay(policy.NextDelay(), _time, ct).ConfigureAwait(false);
                continue;
            }

            await using (connection.ConfigureAwait(false))
            {
                connection.ServerEvent += (name, body) => OnServerEvent(connection, name, body, ct);
                _socket = connection;
                if (await HelloAsync(connection, ct).ConfigureAwait(false))
                {
                    policy.Reset();
                    _helloAccepted = true;
                    _lastSyncTimestamp = _time.GetTimestamp();
                    Publish();
                    _flushSignal.Set();
                    _syncSignal.Set();

                    var closed = await connection.Closed.WaitAsync(ct).ConfigureAwait(false);
                    _log.LogInformation("Gateway connection closed: {Reason} ({Detail})", closed.ClosingReason, closed.Detail);
                    _helloAccepted = false;
                    _socket = null;
                    Publish();

                    switch (closed.ClosingReason)
                    {
                        case "replaced":
                            _log.LogWarning("Another connection with this credential took over (closing replaced): not reconnecting; HTTP poll continues");
                            _replaced = true;
                            Publish();
                            continue;
                        case "revoked" or "repair_required":
                            await SuspectAuthAsync(closed.ClosingReason, ct).ConfigureAwait(false);
                            break;
                        case "unauthorized":
                            LockSeeStaff();
                            break;
                    }
                }
                else
                {
                    _socket = null;
                }
            }
            await Task.Delay(policy.NextDelay(), _time, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> HelloAsync(IGatewayConnection connection, CancellationToken ct)
    {
        var reply = await Exclusive(() =>
        {
            var payload = DeviceJson.Serialize(SyncPayload());
            return TryEmitAsync(connection, "hello", DeviceJson.Serialize(EnvelopeDto.From(Seal(EnvelopeType.Hello, payload))), ct);
        }, ct).ConfigureAwait(false);

        if (reply is not { Ok: true, Result: { } result })
        {
            _log.LogWarning("Hello failed: {Error}", reply?.Error ?? "no answer");
            if (reply?.Error is "revoked" or "repair_required") await SuspectAuthAsync(reply.Error, ct).ConfigureAwait(false);
            return false;
        }
        return await EnqueueAsync(result, reply.Keyset, reply.KeysetEtag, EnvelopeType.State, "hello", ct).ConfigureAwait(false);
    }

    private SyncPayload SyncPayload()
    {
        var s = _store.State;
        return new SyncPayload(Me.DeviceId, Me.StationId, _seq.Next(), _clock.DeviceNow, AgentInfo.Version, LockStateWire,
            Platform: AgentInfo.Platform, AppliedCmdSeq: _confirmedCmdSeq, StringsEtag: s.Strings?.Etag, KeysetEtag: _trust.Etag,
            BrandEtag: s.Brand?.Etag, GamesEtag: s.Games?.Etag);
    }

    private void OnServerEvent(IGatewayConnection connection, string name, string body, CancellationToken ct)
    {
        if (name != "state" || !ReferenceEquals(connection, _socket)) return;
        try
        {
            var push = DeviceJson.Deserialize<StateResponse>(body);
            _ = EnqueueAsync(push.Result, push.Keyset, push.KeysetEtag, EnvelopeType.State, "push", ct);
        }
        catch (JsonException e)
        {
            _log.LogWarning(e, "Pushed state malformed");
        }
    }

    /// <summary>
    /// A socket said <c>revoked</c>/<c>repair_required</c>: not signed, so lock and confirm with one
    /// authenticated poll, retried with backoff while it cannot be made (protocol §6).
    /// </summary>
    private async Task SuspectAuthAsync(string code, CancellationToken ct)
    {
        _log.LogWarning("Gateway said {Code}; locking and confirming over HTTP", code);
        LockSeeStaff();
        var backoff = new ReconnectPolicy(NewRandom());
        while (true)
        {
            switch (await PollOnceAsync(ct).ConfigureAwait(false))
            {
                case ApiResult<StateResponse>.Ok:
                    _log.LogInformation("{Code} not confirmed: an ordinary disconnect", code);
                    return;
                case ApiResult<StateResponse>.Auth:
                    return; // handled by PollOnceAsync (unpair, or see staff)
                default:
                    await Task.Delay(backoff.NextDelay(), _time, ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    // ------------------------------------------------------------------ HTTP poll

    private async Task PollLoopAsync(CancellationToken ct)
    {
        if (_store.State.GatewayUrl is null) await PollOnceAsync(ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            await _pollSignal.WaitAsync(TimeSpan.FromMilliseconds(_nextPollMs), _time, ct).ConfigureAwait(false);
            await PollOnceAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<ApiResult<StateResponse>> PollOnceAsync(CancellationToken ct)
    {
        var result = await Exclusive(() =>
        {
            var s = _store.State;
            var payload = DeviceJson.Serialize(new PollPayload(Me.DeviceId, Me.StationId, _seq.Next(), _clock.DeviceNow,
                AgentInfo.Version, LockStateWire, s.Strings?.Etag, _trust.Etag, s.Brand?.Etag, s.Games?.Etag));
            return _api.PollAsync(_credential, Seal(EnvelopeType.Poll, payload), ct);
        }, ct).ConfigureAwait(false);

        if (Note(result) && result is ApiResult<StateResponse>.Ok ok)
        {
            _lockChangePending = false;
            await EnqueueAsync(ok.Value.Result, ok.Value.Keyset, ok.Value.KeysetEtag, EnvelopeType.PollResult, "poll", ct)
                .ConfigureAwait(false);
        }
        return result;
    }

    // ------------------------------------------------------------------ sync (QR, 5 min, lock changes)

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        var retry = new ReconnectPolicy(NewRandom());
        var wait = Timeout.InfiniteTimeSpan;
        while (!ct.IsCancellationRequested)
        {
            await _syncSignal.WaitAsync(Min(wait, NextSyncDue()), _time, ct).ConfigureAwait(false);
            wait = Timeout.InfiniteTimeSpan;

            var qrDue = _qrRefreshAt is { } at && _clock.Now >= at;
            var periodic = _helloAccepted && _time.GetElapsedTime(_lastSyncTimestamp) >= SyncMaxInterval;
            if (!_lockChangePending && !qrDue && !periodic) continue;

            var tokenBefore = _last?.Qr?.Token;
            bool delivered;
            if (_helloAccepted && _socket is { } socket) delivered = await SyncAsync(socket, ct).ConfigureAwait(false);
            else if (_lockChangePending || qrDue) delivered = await PollOnceAsync(ct).ConfigureAwait(false) is ApiResult<StateResponse>.Ok;
            else continue;

            if (!delivered)
            {
                wait = retry.NextDelay();
                continue;
            }
            retry.Reset();
            _lockChangePending = false;
            if (qrDue) ScheduleQrRetry(tokenBefore);
        }
    }

    private async Task<bool> SyncAsync(IGatewayConnection socket, CancellationToken ct)
    {
        var reply = await Exclusive(() =>
        {
            var payload = DeviceJson.Serialize(SyncPayload());
            return TryEmitAsync(socket, "sync", DeviceJson.Serialize(EnvelopeDto.From(Seal(EnvelopeType.Sync, payload))), ct);
        }, ct).ConfigureAwait(false);
        _lastSyncTimestamp = _time.GetTimestamp();
        if (reply is not { Ok: true, Result: { } result }) return false;
        return await EnqueueAsync(result, reply.Keyset, reply.KeysetEtag, EnvelopeType.State, "sync", ct).ConfigureAwait(false);
    }

    /// <summary>Same token back: retry after 1, 2, 4 ... s (at most 30 s) until it expires (§5 rule 8).</summary>
    private void ScheduleQrRetry(string? tokenBefore)
    {
        if (_last?.Qr is not { } qr) { _qrRefreshAt = null; return; }
        if (qr.Token != tokenBefore) return; // a fresh token: ApplyAsync scheduled its refresh
        _qrRetry = _qrRetry == TimeSpan.Zero ? TimeSpan.FromSeconds(1) : Min(_qrRetry * 2, QrRetryMax);
        var next = _clock.Now + _qrRetry;
        _qrRefreshAt = next < qr.ExpiresAt ? next : null;
    }

    private TimeSpan NextSyncDue()
    {
        var due = Timeout.InfiniteTimeSpan;
        if (_helloAccepted) due = Min(due, SyncMaxInterval - _time.GetElapsedTime(_lastSyncTimestamp));
        if (_qrRefreshAt is { } at) due = Min(due, at - _clock.Now);
        // a pending lock change wakes the loop through _syncSignal; after a failed delivery the
        // retry backoff decides when to try again. InfiniteTimeSpan is -1 ms: never clamp it to zero.
        if (due == Timeout.InfiniteTimeSpan) return due;
        return due < TimeSpan.Zero ? TimeSpan.Zero : due;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) =>
        a == Timeout.InfiniteTimeSpan ? b : b == Timeout.InfiniteTimeSpan ? a : a < b ? a : b;

    // ------------------------------------------------------------------ reports

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        var backoff = new ReconnectPolicy(NewRandom());
        while (!ct.IsCancellationRequested)
        {
            if (_store.State.Reports.Count == 0)
            {
                await _flushSignal.WaitAsync(Timeout.InfiniteTimeSpan, _time, ct).ConfigureAwait(false);
                continue;
            }
            if (await FlushReportsAsync(ct).ConfigureAwait(false)) backoff.Reset();
            else await Task.Delay(backoff.NextDelay(), _time, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ view

    private void Publish()
    {
        var running = _machine.Running;
        var paired = _store.State.Paired;
        var mode =
            _code is not null ? AgentMode.Pairing
            : paired is null ? AgentMode.Starting
            : _seeStaff ? AgentMode.SeeStaff
            : _last?.Screen.Mode == ScreenMode.UpdateRequired ? AgentMode.UpdateRequired
            : running is not null ? AgentMode.Unlocked
            : AgentMode.Locked;

        var view = new AgentView(mode, running is null ? LockState.Locked : LockState.Unlocked, _code,
            paired?.StationLabel, _last?.Screen, _strings, _brand, _last?.Qr, running?.SessionId, running?.EndsAt,
            _clock.OffsetMs, _games?.Items ?? [], _helloAccepted, _replaced);
        Volatile.Write(ref _view, view);
        try
        {
            Changed?.Invoke(view);
        }
        catch (Exception e)
        {
            _log.LogError(e, "View listener failed");
        }
    }
}

/// <summary>A wake-up flag: <see cref="Set"/> wakes one waiter (or the next one), never queues more than one.</summary>
internal sealed class AsyncSignal
{
    private readonly SemaphoreSlim _sem = new(0, 1);

    public void Set()
    {
        try
        {
            _sem.Release();
        }
        catch (SemaphoreFullException)
        {
            // already set
        }
    }

    /// <summary>Waits for <see cref="Set"/> or <paramref name="timeout"/> on <paramref name="time"/>, whichever comes first.</summary>
    public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        if (timeout == TimeSpan.Zero)
        {
            _sem.Wait(0, CancellationToken.None);
            return;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signal = _sem.WaitAsync(cts.Token);
        var delay = timeout == Timeout.InfiniteTimeSpan
            ? Task.Delay(Timeout.Infinite, cts.Token)
            : Task.Delay(timeout, time, cts.Token);
        await Task.WhenAny(signal, delay).ConfigureAwait(false);
        cts.Cancel();
        try
        {
            await Task.WhenAll(signal, delay).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the loser was cancelled
        }
        ct.ThrowIfCancellationRequested();
    }
}
