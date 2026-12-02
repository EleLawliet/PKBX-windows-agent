namespace Pkbx.Protocol.Tests;

// Port of StationStateMachineTest.kt, plus protocol §5 rules 4–6: holds, expired unlocks,
// the device clock ±25 s, the Windows clock changed mid-session, and usage on lock.
public class StationStateMachineTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

    private readonly WallClockTime _time = new(Start);
    private readonly ServerClock _clock;
    private readonly InMemorySessionStore _store = new();
    private readonly List<StationEvent> _events = [];

    public StationStateMachineTests() => _clock = new ServerClock(_time);

    private StationStateMachine Machine(ISessionStore? store = null) =>
        new(_clock, _time, store ?? _store, e => _events.Add(e));

    private StationStateMachine Booted()
    {
        var m = Machine();
        m.Boot();
        return m;
    }

    private Command Unlock(double minutes, string? session = "ses_1", long seq = 1) =>
        new(seq, CommandKind.Unlock, Desired.Unlocked, session, _clock.Now.AddMinutes(minutes), null);

    private static readonly Command LockCmd = new(9, CommandKind.Lock, Desired.Locked, null, null, "staff");

    private void Advance(double minutes) => _time.Advance(TimeSpan.FromMinutes(minutes));
    private void AdvanceMs(long ms) => _time.Advance(TimeSpan.FromMilliseconds(ms));

    private static string Name(StationEvent e) => e switch
    {
        StationEvent.Locked l => $"Locked {l.Reason}",
        StationEvent.Warning w => $"Warning {w.MinutesLeft}",
        StationEvent.Unlocked => "Unlocked",
        StationEvent.Extended => "Extended",
        _ => e.ToString(),
    };

    [Fact]
    public void Boots_locked()
    {
        var m = Booted();
        Assert.Equal(LockState.Locked, m.LockState);
        Assert.Equal(new StationEvent.Locked(LockReason.Boot, null, null), Assert.Single(_events));
    }

    [Fact]
    public void Unlocks_warns_at_5_and_1_minutes_and_locks_itself_at_the_end_time()
    {
        var m = Booted();
        Assert.Equal(ApplyResult.Applied, m.Apply(Unlock(10)));
        Assert.Equal(LockState.Unlocked, m.LockState);

        AdvanceMs(10 * 60_000 - 1);
        Assert.Equal(LockState.Unlocked, m.LockState);
        AdvanceMs(1);
        Assert.Equal(LockState.Locked, m.LockState);

        Assert.Equal(
            ["Locked Boot", "Unlocked", "Warning 5", "Warning 1", "Locked EndTime"],
            _events.Select(Name));
        Assert.Null(_store.Load());
    }

    [Fact]
    public void An_extension_moves_the_end_and_the_old_end_no_longer_locks()
    {
        var m = Booted();
        m.Apply(Unlock(2));
        m.Apply(Unlock(17));
        Assert.IsType<StationEvent.Extended>(_events[^1]);

        Advance(3);
        Assert.Equal(LockState.Unlocked, m.LockState);
        Advance(14);
        Assert.Equal(LockState.Locked, m.LockState);
    }

    [Fact]
    public void A_staff_lock_closes_the_session_and_reports_its_usage()
    {
        var m = Booted();
        var startedAt = _clock.Now;
        m.Apply(Unlock(60));
        Advance(20);

        m.Apply(LockCmd);

        var locked = Assert.IsType<StationEvent.Locked>(_events[^1]);
        Assert.Equal(LockReason.Server, locked.Reason);
        Assert.Equal("ses_1", locked.SessionId);
        Assert.Equal(new Usage("ses_1", startedAt, startedAt.AddMinutes(20)), locked.Usage);
    }

    [Fact]
    public void Moving_to_another_session_closes_the_old_one_and_opens_the_new()
    {
        var m = Booted();
        m.Apply(Unlock(60, "ses_1"));
        m.Apply(Unlock(30, "ses_2", seq: 2));

        Assert.Equal("ses_2", m.Running?.SessionId);
        var closed = Assert.IsType<StationEvent.Locked>(_events[^2]);
        Assert.Equal((LockReason.Server, "ses_1"), (closed.Reason, closed.SessionId));
        Assert.IsType<StationEvent.Unlocked>(_events[^1]);
    }

    [Fact]
    public void A_reboot_mid_session_restores_it_an_expired_one_stays_locked_and_reports_usage()
    {
        var first = Booted();
        var startedAt = _clock.Now;
        first.Apply(Unlock(30));
        first.Dispose(); // the process is gone; its timers with it
        _events.Clear();

        var again = Booted();
        Assert.Equal(LockState.Unlocked, again.LockState);
        Assert.IsType<StationEvent.Unlocked>(Assert.Single(_events));
        again.Dispose();

        Advance(31); // the PC was off past the end
        _events.Clear();
        var later = Booted();

        Assert.Equal(LockState.Locked, later.LockState);
        var locked = Assert.IsType<StationEvent.Locked>(Assert.Single(_events));
        Assert.Equal(LockReason.Boot, locked.Reason);
        Assert.Equal(new Usage("ses_1", startedAt, startedAt.AddMinutes(30)), locked.Usage);
        Assert.Null(_store.Load());
    }

    [Fact]
    public void Uses_server_time_not_the_pc_clock()
    {
        var m = Booted();
        _clock.Learn(_time.GetUtcNow().AddMinutes(10)); // PC clock 10 minutes behind the server
        m.Apply(Unlock(30));

        Advance(30);
        Assert.Equal(LockState.Locked, m.LockState);
    }

    [Theory]
    [InlineData(25)]
    [InlineData(-25)]
    public void Locks_exactly_at_ends_at_with_the_pc_clock_25_seconds_off(int skewSeconds)
    {
        var serverNow = _time.GetUtcNow();
        _time.ShiftWallClock(TimeSpan.FromSeconds(skewSeconds));
        _clock.Learn(serverNow);
        var m = Booted();
        var endsAt = serverNow.AddMinutes(10);
        m.Apply(new Command(1, CommandKind.Unlock, Desired.Unlocked, "ses_1", endsAt, null));

        AdvanceMs(10 * 60_000 - 1);
        Assert.Equal(LockState.Unlocked, m.LockState);
        AdvanceMs(1);
        Assert.Equal(LockState.Locked, m.LockState);
        Assert.Equal(endsAt, Assert.IsType<StationEvent.Locked>(_events[^1]).Usage?.EndedAt);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void Changing_the_windows_clock_mid_session_does_not_move_the_lock(int hours)
    {
        var serverNow = _time.GetUtcNow();
        _clock.Learn(serverNow);
        var m = Booted();
        var endsAt = serverNow.AddMinutes(30);
        m.Apply(new Command(1, CommandKind.Unlock, Desired.Unlocked, "ses_1", endsAt, null));

        Advance(10);
        _time.ShiftWallClock(TimeSpan.FromHours(hours)); // someone changes the Windows clock
        Assert.Equal(LockState.Unlocked, m.LockState);

        Advance(5);
        _clock.Learn(serverNow.AddMinutes(15)); // next state: offset re-learnt from the server
        m.Apply(new Command(1, CommandKind.Unlock, Desired.Unlocked, "ses_1", endsAt, null));
        Assert.Equal(LockState.Unlocked, m.LockState);

        AdvanceMs(15 * 60_000 - 1);
        Assert.Equal(LockState.Unlocked, m.LockState);
        AdvanceMs(1);
        Assert.Equal(LockState.Locked, m.LockState);
    }

    [Fact]
    public void A_server_clock_correction_that_moves_the_end_later_re_arms_instead_of_locking_early()
    {
        var m = Booted();
        m.Apply(Unlock(10));
        Advance(5);
        _clock.Learn(_clock.Now.AddMinutes(-1)); // server is a minute behind what we thought

        Advance(5);
        Assert.Equal(LockState.Unlocked, m.LockState);
        Advance(1);
        Assert.Equal(LockState.Locked, m.LockState);
    }

    [Fact]
    public void Revocation_locks_and_forgets_the_session()
    {
        var m = Booted();
        m.Apply(Unlock(30));
        m.LockNow(LockReason.Unpaired);

        var locked = Assert.IsType<StationEvent.Locked>(_events[^1]);
        Assert.Equal((LockReason.Unpaired, "ses_1"), (locked.Reason, locked.SessionId));
        Assert.Null(_store.Load());
        Assert.Equal(LockState.Locked, m.LockState);
    }

    [Fact]
    public void LockNow_while_locked_changes_nothing()
    {
        var m = Booted();
        _events.Clear();
        m.LockNow(LockReason.SeeStaff);
        Assert.Empty(_events);
    }

    [Fact]
    public void A_hold_unlocks_without_a_session_and_reports_no_usage()
    {
        var m = Booted();
        Assert.Equal(ApplyResult.Applied, m.Apply(Unlock(20, session: null)));
        Assert.Equal(LockState.Unlocked, m.LockState);
        Assert.Null(m.Running?.SessionId);

        Advance(20);
        var locked = Assert.IsType<StationEvent.Locked>(_events[^1]);
        Assert.Equal(LockReason.EndTime, locked.Reason);
        Assert.Null(locked.Usage);
    }

    [Fact]
    public void A_hold_turning_into_a_session_closes_the_hold_first()
    {
        var m = Booted();
        m.Apply(Unlock(20, session: null));
        m.Apply(Unlock(60, "ses_7", seq: 2));

        Assert.Equal("ses_7", m.Running?.SessionId);
        Assert.Null(Assert.IsType<StationEvent.Locked>(_events[^2]).Usage);
    }

    [Fact]
    public void An_unlock_whose_end_has_passed_is_not_performed()
    {
        var m = Booted();
        Assert.Equal(ApplyResult.Expired, m.Apply(Unlock(-1)));
        Assert.Equal(LockState.Locked, m.LockState);
        Assert.Null(_store.Load());
    }

    [Fact]
    public void An_unlock_whose_end_has_passed_closes_the_running_session()
    {
        var m = Booted();
        m.Apply(Unlock(30));
        Assert.Equal(ApplyResult.Expired, m.Apply(Unlock(-1)));
        Assert.Equal(LockReason.EndTime, Assert.IsType<StationEvent.Locked>(_events[^1]).Reason);
    }

    [Fact]
    public void An_unlock_without_an_end_fails_closed()
    {
        var m = Booted();
        var cmd = new Command(1, CommandKind.Unlock, Desired.Unlocked, "ses_1", null, null);
        Assert.Equal(ApplyResult.Expired, m.Apply(cmd));
        Assert.Equal(LockState.Locked, m.LockState);
    }

    [Fact]
    public void Warnings_fire_only_when_crossing_the_line()
    {
        var m = Booted();
        m.Apply(Unlock(3)); // already under 5 minutes: only the 1-minute warning
        Advance(3);
        Assert.Equal(["Locked Boot", "Unlocked", "Warning 1", "Locked EndTime"], _events.Select(Name));
    }

    [Fact]
    public void The_same_state_applied_again_changes_nothing()
    {
        var m = Booted();
        var cmd = Unlock(30);
        m.Apply(cmd);
        _events.Clear();

        Assert.Equal(ApplyResult.Applied, m.Apply(cmd));
        Assert.Empty(_events);
    }

    private sealed class FailingStore : ISessionStore
    {
        public RunningSession? Load() => null;
        public void Save(RunningSession? session) => throw new IOException("disk full");
    }

    [Fact]
    public void A_store_that_cannot_save_never_stops_a_lock_an_unlock_or_the_end_timer()
    {
        var errors = new List<Exception>();
        var m = new StationStateMachine(_clock, _time, new FailingStore(), e => _events.Add(e), onStoreError: errors.Add);
        m.Boot();

        Assert.Equal(ApplyResult.Applied, m.Apply(Unlock(10)));
        Assert.Equal(LockState.Unlocked, m.LockState);
        Assert.Contains(_events, e => e is StationEvent.Unlocked);

        Advance(10); // the end timer was armed despite the failed save
        Assert.Equal(LockState.Locked, m.LockState);
        Assert.Contains(_events, e => e is StationEvent.Locked { Reason: LockReason.EndTime });

        m.Apply(Unlock(10, seq: 2));
        m.Apply(LockCmd); // a staff lock still locks and is told
        Assert.Equal(LockState.Locked, m.LockState);
        Assert.Equal(2, _events.Count(e => e is StationEvent.Locked { Reason: LockReason.Server }) + _events.Count(e => e is StationEvent.Locked { Reason: LockReason.EndTime }));
        Assert.NotEmpty(errors);
    }
}
