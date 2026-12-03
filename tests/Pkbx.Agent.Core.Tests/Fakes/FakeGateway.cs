using System.Collections.Concurrent;
using Pkbx.Agent.Core.Dto;
using Pkbx.Agent.Core.Gateway;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests.Fakes;

/// <summary>An in-memory gateway: connections the test can push to, refuse, and close.</summary>
public sealed class FakeGateway : IGatewayConnector
{
    private readonly FakePlatform _platform;

    public FakeGateway(FakePlatform platform) => _platform = platform;

    public List<FakeConnection> Connections { get; } = [];
    public FakeConnection? Current => Connections.LastOrDefault(c => !c.IsClosed);
    public int Attempts { get; private set; }

    /// <summary>Connect error code to refuse with, or null to accept.</summary>
    public Func<string?> Refuse { get; set; } = () => null;

    /// <summary>The state the server answers hello/sync with.</summary>
    public Func<StateResultDto> CurrentState { get; set; } = null!;

    /// <summary>(event, body) → reply JSON; null → default behaviour.</summary>
    public Func<string, string, string?> Override { get; set; } = (_, _) => null;

    public Task<IGatewayConnection> ConnectAsync(Uri gatewayUrl, DeviceCredential credential, CancellationToken ct)
    {
        Attempts++;
        if (Refuse() is { } code) throw new GatewayRefusedException(code);
        var conn = new FakeConnection(this);
        Connections.Add(conn);
        return Task.FromResult<IGatewayConnection>(conn);
    }

    internal string Reply(string name, string body)
    {
        if (Override(name, body) is { } custom) return custom;
        return name switch
        {
            "hello" or "sync" => StateReply(CurrentState()),
            "report" => DeviceJson.Serialize(new SocketReply(true, Results: [.. ReportSeqs(body).Select(s => new ReportResultDto(s, "accepted"))])),
            _ => """{"ok":true}""",
        };
    }

    public string StateReply(StateResultDto state) =>
        DeviceJson.Serialize(new SocketReply(true, Result: EnvelopeDto.From(_platform.Seal(state, EnvelopeType.State))));

    public string StatePush(StateResultDto state, EnvelopeType? signAs = null) =>
        DeviceJson.Serialize(new StateResponse(EnvelopeDto.From(_platform.Seal(state, signAs ?? EnvelopeType.State))));

    private static IEnumerable<long> ReportSeqs(string body) =>
        DeviceJson.Deserialize<ReportsRequest>(body).Reports.Select(e => DeviceJson.Deserialize<ReportPayload>(e.Payload).Seq);
}

public sealed class FakeConnection(FakeGateway gateway) : IGatewayConnection
{
    private readonly TaskCompletionSource<GatewayClose> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentQueue<(string Name, string Body)> Emitted { get; } = new();
    public bool IsClosed => _closed.Task.IsCompleted;

    public event Action<string, string>? ServerEvent;

    public Task<GatewayClose> Closed => _closed.Task;

    public Task<string> EmitAsync(string name, string bodyJson, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (IsClosed) return Task.FromException<string>(new GatewayClosedException("closed"));
        Emitted.Enqueue((name, bodyJson));
        return Task.FromResult(gateway.Reply(name, bodyJson));
    }

    public void Push(string name, string body) => ServerEvent?.Invoke(name, body);

    public void Close(string? closingReason = null)
    {
        if (closingReason is not null) Push("closing", $$"""{"reason":"{{closingReason}}"}""");
        _closed.TrySetResult(new GatewayClose(closingReason, "closed by the test"));
    }

    public ValueTask DisposeAsync()
    {
        _closed.TrySetResult(new GatewayClose(null, "disposed"));
        return ValueTask.CompletedTask;
    }
}
