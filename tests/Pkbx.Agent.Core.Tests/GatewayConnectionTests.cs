using Microsoft.Extensions.Logging.Abstractions;
using Pkbx.Agent.Core.Gateway;
using Pkbx.Agent.Core.Tests.Fakes;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public sealed class GatewayConnectionTests : IAsyncLifetime
{
    private static readonly DeviceCredential Credential = new("cred-1");
    private FakeGatewayServer _server = null!;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _server = await FakeGatewayServer.StartAsync();

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    private Task<GatewayConnection> Connect(TimeSpan? connectTimeout = null) =>
        GatewayConnection.ConnectAsync(_server.Url, Credential, NullLogger.Instance, Ct, connectTimeout);

    [Fact]
    public async Task Handshake_is_websocket_only_eio_4_with_the_plain_credential()
    {
        await using var conn = await Connect();

        Assert.Equal("?EIO=4&transport=websocket", _server.Query);
        Assert.Equal("""{"credential":"cred-1"}""", _server.Auth);
    }

    [Theory]
    [InlineData("unauthorized")]
    [InlineData("revoked")]
    [InlineData("repair_required")]
    [InlineData("busy")]          // new in 2026-12-02: keep the reconnect policy, like rate_limited
    [InlineData("rate_limited")]
    public async Task A_refused_handshake_throws_with_its_code_and_does_not_hang(string code)
    {
        _server.Refuse = _ => code;
        var refused = await Assert.ThrowsAsync<GatewayRefusedException>(() => Connect().WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(code, refused.Code);
    }

    [Fact]
    public async Task A_handshake_that_never_completes_times_out()
    {
        _server.AnswerConnect = false;
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Connect(TimeSpan.FromMilliseconds(300)).WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task Server_pings_are_answered_with_pongs()
    {
        await using var conn = await Connect();
        await _server.SendAsync("2");
        Assert.Equal("3", await _server.NextAsync(f => f == "3"));
    }

    [Fact]
    public async Task Emit_returns_the_ack_body()
    {
        _server.OnEvent = (name, body) => $$"""{"ok":true,"echo":"{{name}}","len":{{body.Length}}}""";
        await using var conn = await Connect();

        var reply = await conn.EmitAsync("hello", """{"v":1}""", Ct);

        Assert.Equal("""{"ok":true,"echo":"hello","len":7}""", reply);
        Assert.Equal("""421["hello",{"v":1}]""", await _server.NextAsync(f => f.StartsWith("42")));
    }

    [Fact]
    public async Task Acks_answered_out_of_order_reach_their_own_emit()
    {
        _server.OnEvent = (name, _) => name == "first" ? null : """{"ok":"second"}""";
        await using var conn = await Connect();

        var first = conn.EmitAsync("first", "{}", Ct);
        var second = await conn.EmitAsync("second", "{}", Ct);
        var firstFrame = await _server.NextAsync(f => f.Contains("\"first\""));
        await _server.SendAsync($"43{firstFrame[2..firstFrame.IndexOf('[')]}[{{\"ok\":\"first\"}}]");

        Assert.Equal("""{"ok":"second"}""", second);
        Assert.Equal("""{"ok":"first"}""", await first);
    }

    [Fact]
    public async Task An_emit_without_an_ack_times_out()
    {
        _server.OnEvent = (_, _) => null;
        await using var conn = await Connect();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            conn.EmitAsync("sync", "{}", Ct, TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task A_pushed_state_reaches_the_listener_as_exact_text()
    {
        await using var conn = await Connect();
        var got = new TaskCompletionSource<(string, string)>();
        conn.ServerEvent += (name, body) => got.TrySetResult((name, body));

        await _server.PushAsync("state", """{"result":{"payload":"{\"x\": 1}"}}""");

        Assert.Equal(("state", """{"result":{"payload":"{\"x\": 1}"}}"""), await got.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task Closing_then_close_ends_the_connection_with_the_reason_and_fails_pending_emits()
    {
        _server.OnEvent = (_, _) => null;
        await using var conn = await Connect();
        var pending = conn.EmitAsync("sync", "{}", Ct);

        await _server.PushAsync("closing", """{"reason":"replaced"}""");
        await _server.CloseAsync();

        var closed = await conn.Closed.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("replaced", closed.ClosingReason);
        await Assert.ThrowsAsync<GatewayClosedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task Emitting_after_close_fails_at_once()
    {
        var conn = await Connect();
        await _server.CloseAsync();
        await conn.Closed.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await Assert.ThrowsAsync<GatewayClosedException>(() => conn.EmitAsync("sync", "{}", Ct));
        await conn.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_closes_the_websocket()
    {
        var conn = await Connect();
        await conn.DisposeAsync();
        await _server.ClientClosed.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(conn.Closed.IsCompleted);
    }

    [Fact]
    public async Task A_server_that_stops_pinging_is_dropped_after_ping_interval_plus_timeout()
    {
        _server.OpenPacket = """0{"sid":"eio1","upgrades":[],"pingInterval":200,"pingTimeout":200,"maxPayload":65536}""";
        await using var conn = await Connect();

        var closed = await conn.Closed.WaitAsync(TimeSpan.FromSeconds(3), Ct); // a half-open path: no ping, no RST
        Assert.Contains("ping", closed.Detail);
    }

    [Fact]
    public async Task Regular_pings_keep_the_connection_alive()
    {
        _server.OpenPacket = """0{"sid":"eio1","upgrades":[],"pingInterval":200,"pingTimeout":200,"maxPayload":65536}""";
        await using var conn = await Connect();
        for (var i = 0; i < 10; i++)
        {
            await _server.SendAsync("2");
            await Task.Delay(100, Ct);
        }
        Assert.False(conn.Closed.IsCompleted);
    }
}
