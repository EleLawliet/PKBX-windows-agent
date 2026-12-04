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
    public void An_unlocked_session_carries_its_countdown()
    {
        var view = View(AgentMode.Unlocked, LockState.Unlocked, S(ScreenMode.Unlocked, "screen.unlocked", ("name", "Ana")), Es) with
        {
            SessionId = "ses_1", EndsAt = T.AddHours(1), OffsetMs = 25_000,
            Qr = new Qr("tok", T),
            Games = [new Game("g_1", "Assetto Corsa")],
        };

        var ui = UiStateBuilder.Build(view);

        Assert.Equal(("unlocked", "Sesión de Ana", "ses_1", 25_000L), (ui.Mode, ui.Title, ui.SessionId, ui.OffsetMs));
        Assert.Null(ui.Qr); // never a QR on an unlocked screen
        Assert.Equal([new GameItem("g_1", "Assetto Corsa")], ui.Games);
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

    private static readonly Strings NoticeStrings = new("es-EC", "s2", new Dictionary<string, string>
    {
        ["notice.time_left_5"] = "Quedan menos de {minutes} min",
        ["notice.next_booking"] = "Próxima reserva a las {time}",
        ["notice.open_until"] = "Tu saldo alcanza hasta las {time}",
        ["notice.extend_from_phone"] = "Extiende desde tu teléfono",
        ["notice.open_top_up"] = "Recarga desde tu teléfono",
        ["notice.staff"] = "{text}",
    });

    private static Notice Notice(string id, string key, NoticeLevel level, params (string, string)[] ps) =>
        new(id, key, ps.ToDictionary(p => p.Item1, p => p.Item2), level, T.AddMinutes(5));

    private static UiState WithNotices(params Notice[] notices) =>
        UiStateBuilder.Build(View(AgentMode.Unlocked, LockState.Unlocked, strings: NoticeStrings) with
        {
            SessionId = "ses_1", EndsAt = T.AddMinutes(5), Notices = notices,
        });

    [Fact]
    public void Notices_are_rendered_warnings_first()
    {
        var ui = WithNotices(
            Notice("next-ses_1", "notice.next_booking", NoticeLevel.Info, ("time", "19:00")),
            Notice("time-ses_1", "notice.time_left_5", NoticeLevel.Warning, ("minutes", "5"), ("canExtend", "1")));

        Assert.Equal(
            [
                new NoticeItem("time-ses_1", "warning", "Quedan menos de 5 min", "Extiende desde tu teléfono"),
                new NoticeItem("next-ses_1", "info", "Próxima reserva a las 19:00", null),
            ],
            ui.Notices);
    }

    [Fact]
    public void Top_up_adds_its_hint_and_cannot_extend_adds_none()
    {
        var ui = WithNotices(
            Notice("balance-ses_1", "notice.open_until", NoticeLevel.Info, ("time", "21:30"), ("topUp", "1")),
            Notice("time-ses_1", "notice.time_left_5", NoticeLevel.Warning, ("minutes", "5"), ("canExtend", "0")));

        Assert.Equal("Recarga desde tu teléfono", ui.Notices.Single(n => n.Id == "balance-ses_1").Hint);
        Assert.Null(ui.Notices.Single(n => n.Id == "time-ses_1").Hint);
    }

    [Fact]
    public void A_notice_whose_key_is_not_in_the_strings_is_not_shown()
    {
        var ui = WithNotices(
            Notice("x-1", "notice.new_thing", NoticeLevel.Warning),
            Notice("staff-1", "notice.staff", NoticeLevel.Info, ("text", "Hola")));

        Assert.Equal(["staff-1"], ui.Notices.Select(n => n.Id));
    }

    [Fact]
    public void Staff_text_is_passed_as_written()
    {
        var ui = WithNotices(Notice("staff-1", "notice.staff", NoticeLevel.Info, ("text", "<b>Hola</b> https://x.test")));

        Assert.Equal("<b>Hola</b> https://x.test", ui.Notices.Single().Text);
    }

    [Fact]
    public void Without_strings_no_notice_is_shown()
    {
        var ui = UiStateBuilder.Build(View(AgentMode.Unlocked, LockState.Unlocked) with
        {
            Notices = [Notice("staff-1", "notice.staff", NoticeLevel.Info, ("text", "Hola"))],
        });

        Assert.Empty(ui.Notices);
    }

}
