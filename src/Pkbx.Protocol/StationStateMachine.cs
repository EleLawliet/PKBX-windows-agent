namespace Pkbx.Protocol;

/// <summary>
/// The session that is running, persisted so a reboot mid-session restores it.
/// <see cref="SessionId"/> is null for a competition hold.
/// </summary>
public sealed record RunningSession(string? SessionId, DateTimeOffset StartedAt, DateTimeOffset EndsAt);

public interface ISessionStore
{
    RunningSession? Load();
    void Save(RunningSession? session);
}

public sealed class InMemorySessionStore(RunningSession? value = null) : ISessionStore
{
    private RunningSession? _value = value;
    public RunningSession? Load() => Volatile.Read(ref _value);
    public void Save(RunningSession? session) => Volatile.Write(ref _value, session);
}

public enum LockReason
{
    /// <summary>The session reached <c>endsAt</c>.</summary>
    EndTime,
    /// <summary>A verified state said locked (staff lock, move, ...).</summary>
    Server,
    Boot,
    /// <summary><c>revoked</c> / <c>repair_required</c>.</summary>
    Unpaired,
    /// <summary>Auth refused or no trusted key left: lock and show "see staff".</summary>
    SeeStaff,
}

/// <summary>What a real (non-hold) session used, for the <c>usage</c> report. <c>offline</c> is the agent's to add.</summary>
public sealed record Usage(string SessionId, DateTimeOffset StartedAt, DateTimeOffset EndedAt);

public abstract record StationEvent
{
    private StationEvent() { }

    public sealed record Unlocked(string? SessionId, DateTimeOffset EndsAt) : StationEvent;
    public sealed record Extended(string? SessionId, DateTimeOffset EndsAt) : StationEvent;
    /// <summary><paramref name="Usage"/> is set when a real session closed (never for a hold).</summary>
    public sealed record Locked(LockReason Reason, string? SessionId, Usage? Usage) : StationEvent;
    public sealed record Warning(string? SessionId, int MinutesLeft) : StationEvent;
}

public enum ApplyResult
{
    Applied,
    /// <summary>An unlock whose <c>endsAt</c> has passed (or is missing): not performed, ack <c>rejected expired</c>.</summary>
    Expired,
}

/// <summary>
/// Lock / unlock decisions for one station (protocol §5 rules 4–5). Port of StationStateMachine.kt.
/// The station is unlocked iff the last verified state says <c>unlocked</c> with <c>endsAt</c> ahead in
/// server time. It boots locked, a paid session survives losing the network or a reboot, and it
/// locks itself at <c>endsAt</c> on its own timer, whatever the network is doing.
/// </summary>
public sealed class StationStateMachine : IDisposable
{
    private const long EarlyFireToleranceMs = 25;

    private readonly ServerClock _clock;
    private readonly TimeProvider _time;
    private readonly ISessionStore _store;
    private readonly Action<StationEvent> _onEvent;
    private readonly Action<Exception>? _onStoreError;
    private readonly IReadOnlyList<int> _warnAtMinutes;
    private readonly Lock _gate = new();
    private readonly List<ITimer> _timers = [];
    private RunningSession? _running;
    private long _generation;

    public StationStateMachine(
        ServerClock clock,
        TimeProvider time,
        ISessionStore store,
        Action<StationEvent> onEvent,
        IReadOnlyList<int>? warnAtMinutes = null,
        Action<Exception>? onStoreError = null)
    {
        _onStoreError = onStoreError;
        _clock = clock;
        _time = time;
        _store = store;
        _onEvent = onEvent;
        _warnAtMinutes = warnAtMinutes ?? [5, 1];
    }

    public RunningSession? Running
    {
        get { lock (_gate) return _running; }
    }

    public LockState LockState => Running is null ? LockState.Locked : LockState.Unlocked;

    /// <summary>Call once at start: restores a session that has not ended yet, or locks.</summary>
    public void Boot()
    {
        var events = new List<StationEvent>();
        lock (_gate)
        {
            var saved = _store.Load();
            if (saved is not null && saved.EndsAt.ToUnixTimeMilliseconds() > _clock.NowMs)
            {
                Open(saved, events);
            }
            else
            {
                Persist(null);
                events.Add(new StationEvent.Locked(LockReason.Boot, saved?.SessionId, UsageOf(saved)));
            }
        }
        Raise(events);
    }

    /// <summary>Becomes what a verified state's command says (protocol §5 rule 4).</summary>
    public ApplyResult Apply(Command command)
    {
        var events = new List<StationEvent>();
        var result = ApplyResult.Applied;
        lock (_gate)
        {
            var endsAt = command.EndsAt;
            var wantsUnlock = command.Desired == Desired.Unlocked;
            var open = wantsUnlock && endsAt is { } e && e.ToUnixTimeMilliseconds() > _clock.NowMs;

            if (!open)
            {
                if (wantsUnlock) result = ApplyResult.Expired;
                if (_running is not null) Close(wantsUnlock ? LockReason.EndTime : LockReason.Server, events);
            }
            else if (_running is null)
            {
                Open(new RunningSession(command.SessionId, _clock.Now, endsAt!.Value), events);
            }
            else if (_running.SessionId != command.SessionId)
            {
                // moved to another session (move_in), or a hold became a session: close the old one first
                Close(LockReason.Server, events);
                Open(new RunningSession(command.SessionId, _clock.Now, endsAt!.Value), events);
            }
            else if (_running.EndsAt != endsAt)
            {
                _running = _running with { EndsAt = endsAt!.Value };
                Persist(_running);
                ArmTimers();
                events.Add(new StationEvent.Extended(_running.SessionId, _running.EndsAt));
            }
            else
            {
                ArmTimers(); // the server clock may have been re-learnt
            }
        }
        Raise(events);
        return result;
    }

    /// <summary>Lock now and forget the session (revoked, auth refused, no trusted key left).</summary>
    public void LockNow(LockReason reason)
    {
        var events = new List<StationEvent>();
        lock (_gate)
        {
            if (_running is not null) Close(reason, events);
            else Persist(null);
        }
        Raise(events);
    }

    public void Dispose()
    {
        lock (_gate) ClearTimers();
    }

    private void Open(RunningSession session, List<StationEvent> events)
    {
        _running = session;
        Persist(session);
        ArmTimers();
        events.Add(new StationEvent.Unlocked(session.SessionId, session.EndsAt));
    }

    private void Close(LockReason reason, List<StationEvent> events)
    {
        var closed = _running;
        _running = null;
        ClearTimers();
        Persist(null);
        events.Add(new StationEvent.Locked(reason, closed?.SessionId, UsageOf(closed)));
    }

    private Usage? UsageOf(RunningSession? session)
    {
        if (session?.SessionId is not { } id) return null;
        var now = _clock.Now;
        return new Usage(id, session.StartedAt, now < session.EndsAt ? now : session.EndsAt);
    }

    private void ArmTimers()
    {
        ClearTimers();
        if (_running is not { } session) return;
        var generation = _generation;
        var nowMs = _clock.NowMs;
        var endMs = session.EndsAt.ToUnixTimeMilliseconds();

        Schedule(Math.Max(0, endMs - nowMs), () => OnEnd(generation));

        foreach (var minutes in _warnAtMinutes)
        {
            var atMs = endMs - minutes * 60_000L;
            if (atMs <= nowMs) continue; // warn only when crossing the line
            Schedule(atMs - nowMs, () =>
            {
                StationEvent? warning = null;
                lock (_gate)
                    if (_generation == generation && _running is not null)
                        warning = new StationEvent.Warning(_running.SessionId, minutes);
                if (warning is not null) _onEvent(warning);
            });
        }
    }

    private void OnEnd(long generation)
    {
        var events = new List<StationEvent>();
        lock (_gate)
        {
            if (_generation != generation || _running is null) return;
            var leftMs = _running.EndsAt.ToUnixTimeMilliseconds() - _clock.NowMs;
            // timers can fire a hair early, or the server clock was re-learnt: re-arm instead of locking early
            if (leftMs > EarlyFireToleranceMs) Schedule(leftMs, () => OnEnd(generation));
            else Close(LockReason.EndTime, events);
        }
        Raise(events);
    }

    private void Schedule(long delayMs, Action action) =>
        _timers.Add(_time.CreateTimer(_ => action(), null, TimeSpan.FromMilliseconds(delayMs), Timeout.InfiniteTimeSpan));

    private void ClearTimers()
    {
        _generation++;
        foreach (var t in _timers) t.Dispose();
        _timers.Clear();
    }

    /// <summary>
    /// Saves the running session, best effort: a full or locked disk must never stop a lock, an
    /// unlock or the end timer. Memory stays the truth; the failure goes to the caller's log.
    /// </summary>
    private void Persist(RunningSession? session)
    {
        try
        {
            _store.Save(session);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _onStoreError?.Invoke(e);
        }
    }

    private void Raise(List<StationEvent> events)
    {
        foreach (var e in events) _onEvent(e);
    }
}
