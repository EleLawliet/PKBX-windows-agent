using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Pkbx.Agent.Core.Gateway;

namespace Pkbx.Agent.Core.Tests.Fakes;

/// <summary>
/// A minimal Socket.IO 4 gateway on loopback (Kestrel): Engine.IO open, CONNECT with auth,
/// connect_error, pings, acks, pushed events and closes, driven by the test.
/// </summary>
public sealed class FakeGatewayServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private WebSocket? _socket;
    private readonly SemaphoreSlim _send = new(1, 1);

    public FakeGatewayServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Map("/socket.io/", Handle);
    }

    public Uri Url { get; private set; } = null!;
    public string? Query { get; private set; }
    public string? Auth { get; private set; }

    /// <summary>Credential → connect_error code, or null to accept.</summary>
    public Func<string, string?> Refuse { get; set; } = _ => null;

    public bool AnswerOpen { get; set; } = true;

    /// <summary>The Engine.IO open packet sent first (pingInterval/pingTimeout drive the client's liveness check).</summary>
    public string OpenPacket { get; set; } = """0{"sid":"eio1","upgrades":[],"pingInterval":10000,"pingTimeout":5000,"maxPayload":65536}""";
    public bool AnswerConnect { get; set; } = true;

    /// <summary>(event name, body) → ack body to send, or null to leave it unanswered.</summary>
    public Func<string, string, string?> OnEvent { get; set; } = (_, _) => """{"ok":true}""";

    public Channel<string> Received { get; } = Channel.CreateUnbounded<string>();
    public TaskCompletionSource<WebSocketCloseStatus?> ClientClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task<FakeGatewayServer> StartAsync()
    {
        var server = new FakeGatewayServer();
        await server._app.StartAsync();
        server.Url = new Uri(server._app.Urls.First());
        return server;
    }

    public Task SendAsync(string frame) => SendCoreAsync(_socket ?? throw new InvalidOperationException("no client"), frame);

    public Task PushAsync(string name, string body) => SendAsync(SocketIoPacket.Event(name, body, null));

    public async Task CloseAsync()
    {
        if (_socket is { State: WebSocketState.Open } s)
            await s.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
    }

    public async Task<string> NextAsync(Func<string, bool> match, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            var frame = await Received.Reader.ReadAsync(cts.Token);
            if (match(frame)) return frame;
        }
    }

    private async Task Handle(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        Query = ctx.Request.QueryString.Value;
        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        _socket = socket;
        if (AnswerOpen)
            await SendCoreAsync(socket, OpenPacket);

        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ctx.RequestAborted);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        ClientClosed.TrySetResult(result.CloseStatus);
                        if (socket.State == WebSocketState.CloseReceived)
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(message.ToArray());
                await Received.Writer.WriteAsync(text);
                await React(socket, text);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
            ClientClosed.TrySetResult(null);
        }
    }

    private async Task React(WebSocket socket, string text)
    {
        switch (SocketIoPacket.Decode(text))
        {
            case Frame.Connected c: // the client's CONNECT carries the auth object
                Auth = c.Json;
                if (!AnswerConnect) return;
                var credential = System.Text.Json.JsonDocument.Parse(c.Json).RootElement.GetProperty("credential").GetString()!;
                if (Refuse(credential) is { } code)
                {
                    await SendCoreAsync(socket, $$"""44{"message":"{{code}}"}""");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                else
                {
                    await SendCoreAsync(socket, """40{"sid":"sio1"}""");
                    Connected.TrySetResult();
                }
                return;
            case Frame.Event { AckId: { } id } e:
                if (OnEvent(e.Name, e.Args.FirstOrDefault() ?? "null") is { } reply)
                    await SendCoreAsync(socket, $"43{id}[{reply}]");
                return;
        }
    }

    private async Task SendCoreAsync(WebSocket socket, string frame)
    {
        await _send.WaitAsync();
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(frame), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            _send.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
