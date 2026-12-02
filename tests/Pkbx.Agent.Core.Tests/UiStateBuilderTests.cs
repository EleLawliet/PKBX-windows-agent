using Pkbx.Ipc;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public class UiStateBuilderTests
{
    private static readonly DateTimeOffset T = DateTimeOffset.Parse("2026-11-23T18:00:00Z");

    private static readonly Strings Es = new("es-EC", "s1", new Dictionary<string, string>
    {
        ["screen.locked"] = "Estación bloqueada",
        ["screen.unlocked"] = "Sesión de {name}",
        ["hold.title"] = "Reservada: {label}",
        ["hold.body"] = "Libre en {minutes} min",
    });

    private static readonly Brand Arena = new("b1", "Arena", null,
        new BrandColors("#000000", "#ffffff", "#ff0066", "#ffffff", "#111111", "#eeeeee"), "Inter");

    private static AgentView View(AgentMode mode, LockState lockState, Screen? screen = null, Strings? strings = null) =>
        AgentView.Initial with
        {
            Mode = mode, LockState = lockState, Screen = screen, Strings = strings, StationLabel = "PC 3", Brand = Arena,
        };

    private static Screen S(ScreenMode mode, string key, params (string, string)[] ps) =>
        new(mode, key, ps.ToDictionary(p => p.Item1, p => p.Item2));

    [Fact]
    public void A_locked_station_shows_its_rendered_screen_qr_and_brand()
    {
        var view = View(AgentMode.Locked, LockState.Locked, S(ScreenMode.Locked, "screen.locked"), Es) with
        {
            Qr = new Qr("tok", T.AddMinutes(1)), Online = true,
        };

        var ui = UiStateBuilder.Build(view);

        Assert.Equal(("locked", true, "Estación bloqueada", (string?)null), (ui.Mode, ui.Locked, ui.Title, ui.Body));
        Assert.Equal(new QrInfo("tok", T.AddMinutes(1)), ui.Qr);
        Assert.Equal(new BrandInfo("Arena", null, "#000000", "#ffffff", "#ff0066", "#ffffff", "#111111", "#eeeeee", "Inter"), ui.Brand);
        Assert.Equal("PC 3", ui.StationLabel);
        Assert.True(ui.Online);
    }

    [Fact]
    public void Placeholders_are_filled_and_a_hold_gets_its_second_line()
    {
        var view = View(AgentMode.Unlocked, LockState.Unlocked,
            S(ScreenMode.Hold, "hold.title", ("label", "Final"), ("minutes", "20")), Es) with { EndsAt = T.AddMinutes(20) };

        var ui = UiStateBuilder.Build(view);

        Assert.Equal(("hold", false, "Reservada: Final", "Libre en 20 min"), (ui.Mode, ui.Locked, ui.Title, ui.Body));
        Assert.Equal(T.AddMinutes(20), ui.EndsAt);
    }

    [Fact]
    public void An_unlocked_session_carries_its_countdown_and_the_extend_options_of_that_session_only()
    {
        var view = View(AgentMode.Unlocked, LockState.Unlocked, S(ScreenMode.Unlocked, "screen.unlocked", ("name", "Ana")), Es) with
        {
            SessionId = "ses_1", EndsAt = T.AddHours(1), OffsetMs = 25_000,
            ExtendOffer = new ExtendOffer("ses_1", [30, 60]), Qr = new Qr("tok", T),
            Games = [new Game("g_1", "Assetto Corsa")],
        };

        var ui = UiStateBuilder.Build(view);

        Assert.Equal(("unlocked", "Sesión de Ana", "ses_1", 25_000L), (ui.Mode, ui.Title, ui.SessionId, ui.OffsetMs));
        Assert.Equal([30, 60], ui.ExtendOptions);
        Assert.Null(ui.Qr); // never a QR on an unlocked screen
        Assert.Equal([new GameItem("g_1", "Assetto Corsa")], ui.Games);

        var otherSession = UiStateBuilder.Build(view with { ExtendOffer = new ExtendOffer("ses_0", [30]) });
        Assert.Empty(otherSession.ExtendOptions);
    }

    [Fact]
    public void The_lock_state_wins_over_a_screen_that_says_otherwise()
    {
        // locked at endsAt by the local timer while the last screen still said unlocked
        var ui = UiStateBuilder.Build(View(AgentMode.Locked, LockState.Locked, S(ScreenMode.Unlocked, "screen.unlocked"), Es));
        Assert.Equal(("locked", true), (ui.Mode, ui.Locked));
    }

    [Fact]
    public void Pairing_and_see_staff_have_built_in_texts_when_no_strings_arrived_yet()
    {
        var pairing = UiStateBuilder.Build(View(AgentMode.Pairing, LockState.Locked) with
        {
            PairingCode = new PairingCode("ABCD-2345", T.AddMinutes(10)),
        });
        Assert.Equal(("pairing", true, "ABCD-2345"), (pairing.Mode, pairing.Locked, pairing.PairingCode));
        Assert.False(string.IsNullOrWhiteSpace(pairing.Title));

        var staff = UiStateBuilder.Build(View(AgentMode.SeeStaff, LockState.Locked));
        Assert.Equal(("see_staff", true, true), (staff.Mode, staff.Locked, staff.SeeStaff));
        Assert.False(string.IsNullOrWhiteSpace(staff.Title));
    }

    [Fact]
    public void A_missing_message_never_shows_a_raw_key()
    {
        var ui = UiStateBuilder.Build(View(AgentMode.Locked, LockState.Locked, S(ScreenMode.Locked, "screen.unknown_new_key"), Es));
        Assert.DoesNotContain("screen.", ui.Title);
        Assert.False(string.IsNullOrWhiteSpace(ui.Title));
    }

    [Fact]
    public void Only_games_the_catalog_can_start_are_shown_with_how_to_start_them()
    {
        var view = View(AgentMode.Unlocked, LockState.Unlocked) with
        {
            Games = [new Game("g_1", "A"), new Game("g_2", "B")],
        };
        var ui = UiStateBuilder.Build(view, games: g => g.Id == "g_2" ? new GameItem(g.Id, g.Name, "steam://rungameid/2") : null);
        Assert.Equal([new GameItem("g_2", "B", "steam://rungameid/2")], ui.Games);
    }

    [Fact]
    public void The_qr_carries_the_check_in_url_built_from_its_token()
    {
        var view = View(AgentMode.Locked, LockState.Locked) with { Qr = new Qr("t0k", T) };
        var ui = UiStateBuilder.Build(view, qrUrl: token => "https://pkbx.test/checkin/" + token);
        Assert.Equal(new QrInfo("t0k", T, "https://pkbx.test/checkin/t0k"), ui.Qr);
    }
}
