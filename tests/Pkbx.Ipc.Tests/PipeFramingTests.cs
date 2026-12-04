using System.Text;

namespace Pkbx.Ipc.Tests;

public class PipeFramingTests
{
    private static readonly UiState State = new(
        Mode: "unlocked", Locked: false, Title: "Sesión", Body: "Quedan 5 min", StationLabel: "PC 3",
        PairingCode: null, Brand: new BrandInfo("Arena", null, "#000000", "#ffffff", "#ff0066", "#ffffff", "#111111", "#eeeeee", "Inter"),
        Qr: new QrInfo("tok", DateTimeOffset.Parse("2026-11-23T18:05:00Z")),
        SessionId: "ses_1", EndsAt: DateTimeOffset.Parse("2026-11-23T19:00:00Z"), OffsetMs: -25_000,
        Games: [new GameItem("g_1", "Assetto Corsa")],
        Notices: [new NoticeItem("time-ses_1", "warning", "Quedan menos de 5 min", "Extiende desde tu teléfono")],
        SeeStaff: false, Online: true);

    public static TheoryData<IpcMessage> Messages => new()
    {
        State,
        new Heartbeat(),
        new UiStateRequest(),
        new LaunchedGame("g_1"),
        new StopRequest(),
    };

    [Theory]
    [MemberData(nameof(Messages))]
    public async Task Every_message_round_trips_as_one_line(IpcMessage message)
    {
        using var stream = new MemoryStream();
        await PipeFraming.WriteAsync(stream, message, TestContext.Current.CancellationToken);

        var text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.EndsWith("\n", text);
        Assert.DoesNotContain('\n', text[..^1]);

        stream.Position = 0;
        using var reader = new StreamReader(stream);
        var back = await PipeFraming.ReadAsync(reader, TestContext.Current.CancellationToken);
        Assert.Equal(PipeFraming.Serialize(message), PipeFraming.Serialize(back!));
    }

    [Fact]
    public void Messages_carry_their_type()
    {
        Assert.Equal("""{"type":"launched_game","gameId":"g_1"}""", PipeFraming.Serialize(new LaunchedGame("g_1")));
        Assert.Equal("""{"type":"heartbeat"}""", PipeFraming.Serialize(new Heartbeat()));
    }

    [Fact]
    public async Task End_of_stream_reads_null()
    {
        using var reader = new StreamReader(new MemoryStream());
        Assert.Null(await PipeFraming.ReadAsync(reader, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("not json\n")]
    [InlineData("{\"type\":\"teleport\"}\n")]
    [InlineData("{\"type\":\"extend_request\",\"minutes\":\"x\"}\n")]
    public async Task A_bad_line_is_skipped_and_the_next_one_read(string bad)
    {
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(bad + "{\"type\":\"stop_request\"}\n")));
        Assert.IsType<StopRequest>(await PipeFraming.ReadAsync(reader, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_oversized_line_is_refused()
    {
        var huge = "{\"type\":\"launched_game\",\"gameId\":\"" + new string('x', PipeFraming.MaxLineChars) + "\"}\n";
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(huge)));
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFraming.ReadAsync(reader, TestContext.Current.CancellationToken));
    }
}
