using System.Text.Json;
using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

// Shapes from protocol.md §2, §4, §7 and schemas.ts (device-sim).
public class DtoTests
{
    private static readonly DateTimeOffset SentAt = DateTimeOffset.Parse("2026-11-23T18:00:00.000Z");

    [Fact]
    public void A_hello_payload_serialises_to_the_exact_text_of_the_cross_vector()
    {
        var payload = new SyncPayload("dev_1", "st_1", 7, SentAt, "0.1.0", "locked", Platform: "windows");

        Assert.Equal(
            """{"deviceId":"dev_1","stationId":"st_1","seq":7,"sentAt":"2026-11-23T18:00:00.000Z","agentVersion":"0.1.0","platform":"windows","lockState":"locked"}""",
            DeviceJson.Serialize(payload));
    }

    [Fact]
    public void Sync_payload_carries_applied_cmd_seq_after_lock_state()
    {
        var payload = new SyncPayload("dev_1", "st_1", 8, SentAt, "0.1.0", "locked", Platform: "windows",
            AppliedCmdSeq: 7, StringsEtag: "s1");

        Assert.Contains("\"lockState\":\"locked\",\"appliedCmdSeq\":7,\"stringsEtag\":\"s1\"", DeviceJson.Serialize(payload));
    }

    [Fact]
    public void Optional_etags_are_sent_only_when_held()
    {
        var sync = new SyncPayload("dev_1", "st_1", 8, SentAt, "0.1.0", "unlocked",
            StringsEtag: "s1", KeysetEtag: null, BrandEtag: "b1", GamesEtag: "g1");

        Assert.Equal(
            """{"deviceId":"dev_1","stationId":"st_1","seq":8,"sentAt":"2026-11-23T18:00:00.000Z","agentVersion":"0.1.0","lockState":"unlocked","stringsEtag":"s1","brandEtag":"b1","gamesEtag":"g1"}""",
            DeviceJson.Serialize(sync));
    }

    [Fact]
    public void Ack_payload_carries_reason_only_when_rejected()
    {
        Assert.Equal(
            """{"deviceId":"d","stationId":"s","seq":3,"sentAt":"2026-11-23T18:00:00.000Z","cmdSeq":2,"result":"applied","lockState":"unlocked"}""",
            DeviceJson.Serialize(new AckPayload("d", "s", 3, SentAt, 2, "applied", "unlocked")));
        Assert.Equal(
            """{"deviceId":"d","stationId":"s","seq":4,"sentAt":"2026-11-23T18:00:00.000Z","cmdSeq":2,"result":"rejected","reason":"expired","lockState":"locked"}""",
            DeviceJson.Serialize(new AckPayload("d", "s", 4, SentAt, 2, "rejected", "locked", Reason: "expired")));
    }

    public static TheoryData<ReportBody, string> Bodies => new()
    {
        { new UsageBody("ses_1", SentAt, SentAt.AddMinutes(30), false),
          """{"kind":"usage","sessionId":"ses_1","startedAt":"2026-11-23T18:00:00.000Z","endedAt":"2026-11-23T18:30:00.000Z","offline":false}""" },
        { new StopBody("ses_1"), """{"kind":"stop","sessionId":"ses_1"}""" },
        { new TamperBody(TamperSignal.KioskRemoved), """{"kind":"tamper","signal":"kiosk_removed"}""" },
        { new TamperBody(TamperSignal.HeartbeatGap, 12000), """{"kind":"tamper","signal":"heartbeat_gap","gapMs":12000}""" },
        { new VersionBody("0.1.0", "Windows 10.0.26300"), """{"kind":"version","agentVersion":"0.1.0","os":"Windows 10.0.26300"}""" },
        { new GameLaunchedBody("ses_1", "g_9"), """{"kind":"game_launched","sessionId":"ses_1","gameId":"g_9"}""" },
    };

    [Theory]
    [MemberData(nameof(Bodies))]
    public void Report_bodies_carry_their_kind_first_and_round_trip(ReportBody body, string json)
    {
        var report = new ReportPayload("d", "s", 5, SentAt, SentAt, body);
        var text = DeviceJson.Serialize(report);

        Assert.Equal(
            $$"""{"deviceId":"d","stationId":"s","seq":5,"sentAt":"2026-11-23T18:00:00.000Z","occurredAt":"2026-11-23T18:00:00.000Z","body":{{json}}}""",
            text);
        Assert.Equal(report, DeviceJson.Deserialize<ReportPayload>(text));
    }

    private const string StateJson = """
        {"stationId":"st_1","deviceId":"dev_1","kid":"k1",
         "issuedAt":"2026-11-23T18:00:00.000Z","expiresAt":"2026-11-23T18:00:30.000Z","nonce":"bm9uY2U",
         "serverTime":"2026-11-23T18:00:00.000Z",
         "command":{"seq":4,"kind":"unlock","desired":"unlocked","sessionId":"ses_1","endsAt":"2026-11-23T19:00:00.000Z","reason":null},
         "qr":null,
         "screen":{"mode":"hold","key":"hold.title","params":{"label":"Final","minutes":45,"endsAt":"2026-11-23T19:00:00.000Z"}},
         "strings":{"locale":"es-EC","etag":"s1","messages":{"hold.title":"Torneo {label}"}},
         "brand":{"etag":"b1","name":"Arena","logoUrl":null,"colors":{"background":"#000000","foreground":"#ffffff","brand":"#ff0066","brandForeground":"#ffffff","header":"#111111","headerForeground":"#eeeeee"},"font":"Inter"},
         "games":{"etag":"g1","items":[{"id":"g_1","name":"Assetto Corsa"}],"complete":true},
         "notices":[{"id":"time-ses_1","key":"notice.time_left_5","params":{"minutes":5,"canExtend":1},"level":"warning","expiresAt":"2026-11-23T19:00:00.000Z"},
                    {"id":"staff-7","key":"notice.staff","params":{"text":"Hola {minutes}"},"level":"info","expiresAt":"2026-11-23T18:02:00.000Z"}],
         "activeKids":["k1"],"rev":12,"gatewayUrl":"https://devices.pkbx.land"}
        """;

    [Fact]
    public void A_state_payload_parses_into_the_protocol_model()
    {
        var r = DeviceJson.ParseStateResult(StateJson);

        Assert.Equal(("st_1", "dev_1", "k1", 12L), (r.StationId, r.DeviceId, r.Kid, r.Rev));
        Assert.Equal(DateTimeOffset.Parse("2026-11-23T18:00:30Z"), r.ExpiresAt);
        Assert.Equal(new Command(4, CommandKind.Unlock, Desired.Unlocked, "ses_1",
            DateTimeOffset.Parse("2026-11-23T19:00:00Z"), null), r.Command);
        Assert.Null(r.Qr);
        Assert.Equal(ScreenMode.Hold, r.Screen.Mode);
        Assert.Equal("45", r.Screen.Params["minutes"]);
        Assert.Equal("Torneo Final", r.Strings!.Render("hold.title", r.Screen.Params));
        Assert.Equal("#ff0066", r.Brand!.Colors.Brand);
        Assert.Equal(new Game("g_1", "Assetto Corsa"), Assert.Single(r.Games!.Items));
        Assert.Equal("https://devices.pkbx.land", r.GatewayUrl);
    }

    [Fact]
    public void A_state_from_todays_server_parses()
    {
        // today's StateResult (device-sim.mjs schema): no nextPollMs, no extendOffer, notices with numeric params
        var r = DeviceJson.ParseStateResult(StateJson);

        Assert.Equal(2, r.Notices.Count);
        var time = r.Notices[0];
        Assert.Equal(("time-ses_1", "notice.time_left_5", NoticeLevel.Warning), (time.Id, time.Key, time.Level));
        Assert.Equal(("5", "1"), (time.Params["minutes"], time.Params["canExtend"]));
        Assert.Equal(DateTimeOffset.Parse("2026-11-23T19:00:00Z"), time.ExpiresAt);
        Assert.Equal(("staff-7", NoticeLevel.Info, "Hola {minutes}"), (r.Notices[1].Id, r.Notices[1].Level, r.Notices[1].Params["text"]));
    }

    [Fact]
    public void A_state_without_notices_has_none()
    {
        var start = StateJson.IndexOf("\"notices\":", StringComparison.Ordinal);
        var end = StateJson.IndexOf("\"activeKids\"", StringComparison.Ordinal);
        var r = DeviceJson.ParseStateResult(StateJson.Remove(start, end - start));
        Assert.NotNull(r.Notices);
        Assert.Empty(r.Notices);
    }

    [Fact]
    public void An_unknown_notice_level_reads_as_info()
    {
        // one odd notice must not reject the whole state and leave the player locked
        var r = DeviceJson.ParseStateResult(StateJson.Replace("\"level\":\"warning\"", "\"level\":\"urgent\""));
        Assert.Equal(NoticeLevel.Info, r.Notices[0].Level);
    }

    [Fact]
    public void Absent_strings_brand_and_games_read_as_null()
    {
        var json = StateJson
            .Replace("\"strings\":{\"locale\":\"es-EC\",\"etag\":\"s1\",\"messages\":{\"hold.title\":\"Torneo {label}\"}},", "")
            .Replace("\"games\":{\"etag\":\"g1\",\"items\":[{\"id\":\"g_1\",\"name\":\"Assetto Corsa\"}],\"complete\":true},", "");
        var r = DeviceJson.ParseStateResult(json);
        Assert.Null(r.Strings);
        Assert.Null(r.Games);
    }

    [Theory]
    [InlineData("\"nonce\":\"bm9uY2U\",", "")]                 // required field missing
    [InlineData("\"deviceId\":\"dev_1\",", "\"deviceId\":null,")] // non-nullable null
    [InlineData("\"rev\":12", "\"rev\":\"12\"")]            // wrong type
    public void A_payload_of_the_wrong_shape_does_not_parse(string from, string to)
    {
        Assert.ThrowsAny<JsonException>(() => DeviceJson.ParseStateResult(StateJson.Replace(from, to)));
    }

    [Fact]
    public void Unknown_command_kinds_and_screen_modes_fail_closed()
    {
        var json = StateJson.Replace("\"kind\":\"unlock\"", "\"kind\":\"teleport\"")
            .Replace("\"mode\":\"hold\"", "\"mode\":\"party\"");
        var r = DeviceJson.ParseStateResult(json);
        Assert.Equal(CommandKind.None, r.Command.Kind);
        Assert.Equal(ScreenMode.Locked, r.Screen.Mode);
    }

    [Fact]
    public void A_server_state_serialised_by_a_fake_parses_back()
    {
        var dto = DeviceJson.Deserialize<StateResultDto>(StateJson);
        Assert.Equal(DeviceJson.ParseStateResult(StateJson), DeviceJson.ParseStateResult(DeviceJson.Serialize(dto)),
            StateResultComparer.Instance);
    }

    [Fact]
    public void Pair_status_answers_parse_by_status()
    {
        Assert.Equal("pending", DeviceJson.Deserialize<PairStatusResponse>(
            """{"status":"pending","expiresAt":"2026-11-23T18:10:00.000Z"}""").Status);
        Assert.Equal("expired", DeviceJson.Deserialize<PairStatusResponse>("""{"status":"expired"}""").Status);

        var paired = DeviceJson.Deserialize<PairStatusResponse>(
            """{"status":"paired","result":{"v":1,"kid":"k1","payload":"{}","sig":"s"},"keyset":{"payload":"{}","sigs":[{"kid":"k1","sig":"s"}]}}""");
        Assert.Equal(new Envelope("k1", "{}", "s"), paired.Result!.ToEnvelope());
        Assert.Equal(new KeysetSignature("k1", "s"), Assert.Single(paired.Keyset!.ToSignatures()));
    }

    [Fact]
    public void Pair_result_and_keyset_payloads_parse()
    {
        var pr = DeviceJson.Deserialize<PairResultDto>(
            """{"deviceId":"dev_1","stationId":"st_1","arenaId":"ar_1","stationLabel":"PC 3","serverTime":"2026-11-23T18:00:00.000Z","nonce":"bg","issuedAt":"2026-11-23T18:00:00.000Z","expiresAt":"2026-11-23T18:00:30.000Z","gatewayUrl":null}""");
        Assert.Equal(("dev_1", "PC 3"), (pr.DeviceId, pr.StationLabel));
        Assert.Null(pr.GatewayUrl);

        var ks = DeviceJson.Deserialize<KeysetPayloadDto>(
            """{"issuedAt":"2026-11-23T18:00:00.000Z","keys":[{"kid":"k1","publicKey":"pk","signingFrom":"2026-11-01T00:00:00.000Z","retiresAt":null}]}""");
        Assert.Equal(new Dictionary<string, string> { ["k1"] = "pk" }, ks.ToKeyMap());
    }

    [Fact]
    public void Envelopes_serialise_as_v_kid_payload_sig()
    {
        Assert.Equal("""{"v":1,"kid":"dev_1","payload":"{\"a\":1}","sig":"xyz"}""",
            DeviceJson.Serialize(EnvelopeDto.From(new Envelope("dev_1", """{"a":1}""", "xyz"))));
    }

    [Fact]
    public void Pair_start_request_uses_the_windows_platform()
    {
        Assert.Equal(
            """{"publicKey":"pk","credentialHash":"h","platform":"windows","agentVersion":"0.1.0"}""",
            DeviceJson.Serialize(new PairStartRequest("pk", "h", AgentInfo.Platform, "0.1.0")));
    }

    private sealed class StateResultComparer : IEqualityComparer<StateResult>
    {
        public static readonly StateResultComparer Instance = new();
        public bool Equals(StateResult? a, StateResult? b) =>
            a is not null && b is not null && a.Nonce == b.Nonce && a.Rev == b.Rev && a.Command == b.Command
            && a.Screen.Params.SequenceEqual(b.Screen.Params) && a.Games!.Items.SequenceEqual(b.Games!.Items)
            && a.Notices.SequenceEqual(b.Notices, NoticeComparer.Instance) && a.Brand == b.Brand;
        public int GetHashCode(StateResult r) => r.Nonce.GetHashCode();
    }

    private sealed class NoticeComparer : IEqualityComparer<Notice>
    {
        public static readonly NoticeComparer Instance = new();
        public bool Equals(Notice? a, Notice? b) =>
            a is not null && b is not null && (a.Id, a.Key, a.Level, a.ExpiresAt) == (b.Id, b.Key, b.Level, b.ExpiresAt)
            && a.Params.OrderBy(p => p.Key).SequenceEqual(b.Params.OrderBy(p => p.Key));
        public int GetHashCode(Notice n) => n.Id.GetHashCode();
    }

    [Fact]
    public void The_agent_reports_version_0_2_0_for_the_2026_12_02_protocol() => Assert.Equal("0.2.0", AgentInfo.Version);

}
