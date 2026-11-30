using Pkbx.Agent.Core.Gateway;

namespace Pkbx.Agent.Core.Tests;

// Engine.IO 4 / Socket.IO 5 text framing, namespace "/" (protocol §3).
public class SocketIoPacketTests
{
    [Fact]
    public void Connect_carries_the_auth_object()
    {
        Assert.Equal("""40{"credential":"abc"}""", SocketIoPacket.Connect("""{"credential":"abc"}"""));
    }

    [Fact]
    public void An_event_with_an_ack_id_puts_the_id_before_the_array()
    {
        Assert.Equal("""421["hello",{"v":1}]""", SocketIoPacket.Event("hello", """{"v":1}""", ackId: 1));
        Assert.Equal("""4212["sync",{}]""", SocketIoPacket.Event("sync", "{}", ackId: 12));
        Assert.Equal("""42["x",{}]""", SocketIoPacket.Event("x", "{}", ackId: null));
    }

    [Fact]
    public void Event_names_are_json_strings()
    {
        Assert.Equal("""42["a\"b",{}]""", SocketIoPacket.Event("a\"b", "{}", ackId: null));
    }

    [Fact]
    public void Pong_answers_ping() => Assert.Equal("3", SocketIoPacket.Pong);

    [Fact]
    public void Engine_open_ping_close_and_noop_decode()
    {
        Assert.Equal(new Frame.Open("""{"sid":"x","pingInterval":10000}"""),
            SocketIoPacket.Decode("""0{"sid":"x","pingInterval":10000}"""));
        Assert.Equal(new Frame.Ping(), SocketIoPacket.Decode("2"));
        Assert.Equal(new Frame.Pong(), SocketIoPacket.Decode("3"));
        Assert.Equal(new Frame.Close(), SocketIoPacket.Decode("1"));
        Assert.Equal(new Frame.Noop(), SocketIoPacket.Decode("6"));
    }

    [Fact]
    public void Connect_ok_and_connect_error_decode()
    {
        Assert.Equal(new Frame.Connected("""{"sid":"s1"}"""), SocketIoPacket.Decode("""40{"sid":"s1"}"""));
        Assert.Equal(new Frame.ConnectError("unauthorized"), SocketIoPacket.Decode("""44{"message":"unauthorized"}"""));
        Assert.Equal(new Frame.ConnectError("revoked"), SocketIoPacket.Decode("""44{"message":"revoked","data":null}"""));
        Assert.Equal(new Frame.Disconnect(), SocketIoPacket.Decode("41"));
    }

    [Fact]
    public void A_server_event_keeps_its_body_as_exact_json_text()
    {
        var frame = Assert.IsType<Frame.Event>(SocketIoPacket.Decode(
            """42["state",{"result":{"payload":"{\"a\": 1}"}, "keysetEtag":"e1"}]"""));
        Assert.Equal("state", frame.Name);
        Assert.Null(frame.AckId);
        Assert.Equal("""{"result":{"payload":"{\"a\": 1}"}, "keysetEtag":"e1"}""", Assert.Single(frame.Args));
    }

    [Fact]
    public void An_ack_decodes_its_id_and_arguments()
    {
        var ack = Assert.IsType<Frame.Ack>(SocketIoPacket.Decode("""4312[{"ok":true}]"""));
        Assert.Equal(12, ack.AckId);
        Assert.Equal("""{"ok":true}""", Assert.Single(ack.Args));
    }

    [Fact]
    public void An_event_without_arguments_has_none()
    {
        var frame = Assert.IsType<Frame.Event>(SocketIoPacket.Decode("""42["closing"]"""));
        Assert.Empty(frame.Args);
    }

    [Fact]
    public void Another_namespace_is_ignored()
    {
        Assert.IsType<Frame.Unknown>(SocketIoPacket.Decode("""42/admin,["state",{}]"""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("9")]
    [InlineData("4")]
    [InlineData("42not json")]
    [InlineData("""42{"a":1}""")]
    [InlineData("""42[1,{}]""")]
    [InlineData("45")]
    public void Garbage_decodes_to_unknown_never_throws(string text)
    {
        Assert.IsType<Frame.Unknown>(SocketIoPacket.Decode(text));
    }

    [Theory]
    [InlineData("https://devices.pkbx.land", "wss://devices.pkbx.land/socket.io/?EIO=4&transport=websocket")]
    [InlineData("http://localhost:3001", "ws://localhost:3001/socket.io/?EIO=4&transport=websocket")]
    [InlineData("https://devices.pkbx.land/", "wss://devices.pkbx.land/socket.io/?EIO=4&transport=websocket")]
    public void The_websocket_url_uses_the_default_path_and_eio_4(string gateway, string expected)
    {
        Assert.Equal(expected, SocketIoPacket.WebSocketUri(new Uri(gateway)).ToString());
    }
}
