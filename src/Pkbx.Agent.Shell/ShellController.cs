using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.Win32;
using Pkbx.Agent.Shell.Rules;
using Pkbx.Ipc;
using Forms = System.Windows.Forms;

namespace Pkbx.Agent.Shell;

/// <summary>
/// Turns the latest <see cref="UiState"/> into windows: a <see cref="LockWindow"/> per monitor while
/// locked (re-armed when monitors change), the countdown overlay while unlocked. Fails closed: it
/// starts locked, and if the service goes quiet it still locks at <c>endsAt</c> on its own.
/// </summary>
internal sealed class ShellController : IDisposable
{
    private static readonly UiState Starting = new("starting", true, "Iniciando…", null, null, null, null, null, null,
        null, 0, [], [], false, false);

    private readonly PipeClient _pipe;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _tick;
    private readonly List<LockWindow> _locks = [];
    private readonly OverlayWindow _overlay = new();
    private readonly LauncherWindow _launcher = new();
    private readonly GameJob _games = new();
    private bool _wasLocked = true;
    private UiState _state = Starting;
    private Look _look = Look.From(null);
    private DateTime? _overlayShownAt;
    private string _noticeIds = "";
    private DateTime _noticesChangedAt = DateTime.MinValue;
    private Countdown? _countdown;

    public ShellController(PipeClient pipe, Dispatcher ui)
    {
        _pipe = pipe;
        _ui = ui;
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Tick(), ui);
    }

    /// <summary>Raised on the UI thread after every render, with whether the screen is locked.</summary>
    public event Action<UiState, bool>? Rendered;

    public UiState State => _state;

    public void Start()
    {
        _pipe.StateReceived += state => _ui.BeginInvoke(() => Apply(state));
        _launcher.GamePicked += game =>
        {
            if (_games.Launch(game)) _ = _pipe.SendAsync(new LaunchedGame(game.Id), CancellationToken.None);
        };
        _launcher.StopPicked += () => _ = _pipe.SendAsync(new StopRequest(), CancellationToken.None);
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        RebuildLocks();
        Render();
        _tick.Start();
    }

    private void Apply(UiState state)
    {
        if (state.SessionId != _state.SessionId || state.EndsAt != _state.EndsAt) _overlayShownAt = null;
        var ids = string.Join("\n", state.Notices.Select(n => n.Id));
        if (ids != _noticeIds)
        {
            _noticeIds = ids;
            _noticesChangedAt = DateTime.UtcNow; // a new or gone notice flashes the overlay
        }
        _state = state;
        // read the wall clock once, now, with the service's fresh offset; then count on the monotonic clock
        _countdown = state.EndsAt is { } endsAt
            ? Countdown.Start(endsAt, state.OffsetMs, DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), Stopwatch.Frequency)
            : null;
        _look = Look.From(state.Brand);
        Render();
    }

    /// <summary>Locked by the service, or locally because <c>endsAt</c> passed (the service may be down).</summary>
    private bool LockedNow =>
        _state.Locked || _countdown is null || Remaining() <= TimeSpan.Zero;

    private TimeSpan Remaining() => _countdown?.Remaining(Stopwatch.GetTimestamp()) ?? TimeSpan.Zero;

    private void Render()
    {
        var locked = LockedNow;
        var shown = locked && !_state.Locked
            ? _state with { Mode = "locked", Locked = true, Title = "Tiempo terminado", Body = null, Qr = null }
            : _state;

        // cover the screens first; only then close the games: the lock never waits for a game
        foreach (var w in _locks)
        {
            if (locked) w.Show(shown, _look);
            else if (w.IsVisible) w.Hide();
        }
        if (locked)
        {
            if (_launcher.IsVisible) _launcher.Hide();
            if (!_wasLocked) _ = _games.CloseAllAsync();
        }
        else
        {
            _launcher.Show(shown, _look);
        }
        _wasLocked = locked;
        UpdateOverlay(locked);
        Rendered?.Invoke(shown, locked);
    }

    private void Tick()
    {
        var locked = LockedNow;
        if (locked != _locks.Any(w => w.IsVisible))
        {
            Render();
            return;
        }
        if (locked)
            foreach (var w in _locks) Native.KeepOnTop(w);
        UpdateOverlay(locked);
    }

    private void UpdateOverlay(bool locked)
    {
        if (locked || _countdown is null)
        {
            _overlay.Update(OverlayLook.Hidden, TimeSpan.Zero, "", _look, []);
            _overlayShownAt = null;
            return;
        }
        var remaining = Remaining();
        var now = DateTime.UtcNow;
        var shownAt = _overlayShownAt ?? now;
        var look = OverlayPolicy.Decide(remaining, now - shownAt, _state.Notices.Count > 0, now - _noticesChangedAt);
        _overlayShownAt = look == OverlayLook.Hidden ? null : shownAt;
        // whenever it shows, it shows the countdown too
        _overlay.Update(look, remaining, "Tiempo restante", _look, _state.Notices);
    }

    private void OnDisplaysChanged(object? sender, EventArgs e) => _ui.BeginInvoke(() =>
    {
        RebuildLocks();
        Render();
    });

    private void RebuildLocks()
    {
        foreach (var w in _locks) w.Retire();
        _locks.Clear();
        foreach (var screen in Forms.Screen.AllScreens.OrderByDescending(s => s.Primary))
            _locks.Add(new LockWindow(screen.Bounds, screen.Primary));
    }

    public void Dispose()
    {
        _tick.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        foreach (var w in _locks) w.Retire();
        _overlay.Retire();
        _launcher.Retire();
        _games.Dispose();
    }
}
