using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace Pkbx.Ipc.Tests;

public sealed class PipeTests : IAsyncDisposable
{
    private readonly string _name = "pkbx-test-" + Guid.NewGuid().ToString("N");
    private readonly PipeServer _server;
    private readonly ConcurrentQueue<IpcMessage> _fromShell = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public PipeTests()
    {
        _server = new PipeServer(_name);
        _server.MessageReceived += m => _fromShell.Enqueue(m);
        _server.Start();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    private static UiState Ui(string mode) => new(mode, mode != "unlocked", null, null, "PC 3", null, null, null, null,
        null, 0, [], [], false, true);

    private static async Task Until(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_client_gets_the_latest_state_on_connect_and_every_update_after()
    {
        _server.Publish(Ui("locked"));
        var received = new ConcurrentQueue<UiState>();
        await using var client = new PipeClient(_name);
        client.StateReceived += s => received.Enqueue(s);
        client.Start();

        await Until(() => received.Count >= 1);
        _server.Publish(Ui("unlocked"));
        await Until(() => received.Count >= 2);

        Assert.Equal(["locked", "unlocked"], received.Select(s => s.Mode));
    }

    [Fact]
    public async Task Client_messages_reach_the_server()
    {
        await using var client = new PipeClient(_name);
        client.Start();
        await Until(() => client.IsConnected);

        await client.SendAsync(new LaunchedGame("g_1"), Ct);
        await client.SendAsync(new ExtendRequest(60), Ct);

        await Until(() => _fromShell.OfType<LaunchedGame>().Any() && _fromShell.OfType<ExtendRequest>().Any());
        Assert.Equal("g_1", _fromShell.OfType<LaunchedGame>().Single().GameId);
    }

    [Fact]
    public async Task A_client_that_dies_can_be_replaced_by_a_new_one()
    {
        _server.Publish(Ui("locked"));
        var first = new PipeClient(_name);
        first.Start();
        await Until(() => first.IsConnected);
        await first.DisposeAsync();

        var received = new ConcurrentQueue<UiState>();
        await using var second = new PipeClient(_name);
        second.StateReceived += s => received.Enqueue(s);
        second.Start();

        await Until(() => !received.IsEmpty);
        Assert.Equal("locked", received.Single().Mode);
    }

    [Fact]
    public async Task A_client_started_before_the_server_connects_when_it_appears()
    {
        var name = _name + "-late";
        var received = new ConcurrentQueue<UiState>();
        await using var client = new PipeClient(name, retryDelay: TimeSpan.FromMilliseconds(50));
        client.StateReceived += s => received.Enqueue(s);
        client.Start();
        await Task.Delay(200, Ct);

        await using var late = new PipeServer(name);
        late.Publish(Ui("locked"));
        late.Start();

        await Until(() => !received.IsEmpty);
    }

    [Fact]
    public async Task The_shell_heartbeats_every_two_seconds()
    {
        await using var client = new PipeClient(_name, heartbeatEvery: TimeSpan.FromMilliseconds(100));
        client.Start();
        await Until(() => _fromShell.OfType<Heartbeat>().Count() >= 3);
        Assert.Equal(TimeSpan.FromSeconds(2), PipeClient.DefaultHeartbeat);
    }
}

public sealed class PipeTrustTests : IAsyncDisposable
{
    private readonly string _name = "pkbx-test-" + Guid.NewGuid().ToString("N");
    private readonly PipeServer _server;

    public PipeTrustTests()
    {
        _server = new PipeServer(_name);
        _server.Publish(new UiState("unlocked", false, null, null, null, null, null, null, "ses_x",
            DateTimeOffset.UtcNow.AddHours(10), 0, [], [], false, true));
        _server.Start();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task A_server_the_client_does_not_trust_is_never_listened_to()
    {
        var received = 0;
        var checkedServer = 0;
        await using var client = new PipeClient(_name, retryDelay: TimeSpan.FromMilliseconds(50),
            trustServer: _ => { Interlocked.Increment(ref checkedServer); return false; });
        client.StateReceived += _ => Interlocked.Increment(ref received);
        client.Start();

        var deadline = Environment.TickCount64 + 3_000;
        while (Volatile.Read(ref checkedServer) < 3 && Environment.TickCount64 < deadline) await Task.Delay(20, TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        Assert.True(checkedServer >= 3, "the client keeps checking (and refusing) the server");
        Assert.Equal(0, received);
        Assert.False(client.IsConnected);
        Assert.False(await client.SendAsync(new StopRequest(), TestContext.Current.CancellationToken));
    }

    // what the shell asks for (ServiceIdentity) and the service grants the kiosk account (ShellPipeServer.KioskRights)
    private const System.IO.Pipes.PipeAccessRights KioskRights = System.IO.Pipes.PipeAccessRights.ReadData
        | System.IO.Pipes.PipeAccessRights.WriteData | System.IO.Pipes.PipeAccessRights.ReadAttributes
        | System.IO.Pipes.PipeAccessRights.ReadPermissions | System.IO.Pipes.PipeAccessRights.Synchronize;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task With_only_the_kiosk_rights_the_client_talks_both_ways_and_checks_the_pipe_owner(bool ownerIsMe)
    {
        if (!OperatingSystem.IsWindows()) return;
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var expected = ownerIsMe ? me : new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var received = new TaskCompletionSource<UiState>();
        var heard = new TaskCompletionSource<IpcMessage>();
        _server.MessageReceived += m => { if (m is StopRequest) heard.TrySetResult(m); };

        await using var client = new PipeClient(_name, retryDelay: TimeSpan.FromMilliseconds(50),
            trustServer: pipe => System.IO.Pipes.PipesAclExtensions.GetAccessControl(pipe)
                .GetOwner(typeof(System.Security.Principal.SecurityIdentifier)) == expected,
            createPipe: n => new System.IO.Pipes.NamedPipeClientStream(".", n, KioskRights, System.IO.Pipes.PipeOptions.Asynchronous,
                System.Security.Principal.TokenImpersonationLevel.Identification, HandleInheritability.None));
        client.StateReceived += s => received.TrySetResult(s);
        client.Start();

        if (ownerIsMe)
        {
            Assert.Equal("ses_x", (await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).SessionId);
            Assert.True(await client.SendAsync(new StopRequest(), TestContext.Current.CancellationToken));
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        else
        {
            await Task.Delay(500, TestContext.Current.CancellationToken); // a pipe owned by a user is not the service
            Assert.False(received.Task.IsCompleted);
        }
    }

    [Fact]
    public async Task A_trusted_server_is_listened_to()
    {
        var received = new TaskCompletionSource<UiState>();
        await using var client = new PipeClient(_name, trustServer: _ => true);
        client.StateReceived += s => received.TrySetResult(s);
        client.Start();
        Assert.Equal("ses_x", (await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).SessionId);
    }
}

public class HeartbeatWatchdogTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly List<long> _gaps = [];

    private HeartbeatWatchdog Watchdog(Func<bool>? armed = null) =>
        new(_time, TimeSpan.FromSeconds(10), armed ?? (() => true), gap => _gaps.Add((long)gap.TotalMilliseconds));

    [Fact]
    public void No_heartbeat_for_more_than_10_seconds_fires_once_per_outage()
    {
        using var w = Watchdog();
        w.Start();
        w.Beat();

        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(_gaps);
        _time.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Single(_gaps);

        _time.Advance(TimeSpan.FromMinutes(5)); // still dead: not again
        Assert.Single(_gaps);

        w.Beat(); // the shell is back
        _time.Advance(TimeSpan.FromSeconds(12)); // and dies again
        Assert.Equal(2, _gaps.Count);
    }

    [Fact]
    public void Regular_heartbeats_never_fire()
    {
        using var w = Watchdog();
        w.Start();
        for (var i = 0; i < 100; i++)
        {
            w.Beat();
            _time.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Empty(_gaps);
    }

    [Fact]
    public void Nothing_fires_while_disarmed_unpaired()
    {
        var paired = false;
        using var w = Watchdog(() => paired);
        w.Start();
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(_gaps);

        paired = true;
        _time.Advance(TimeSpan.FromSeconds(12));
        Assert.Single(_gaps);
    }

    [Fact]
    public void A_shell_that_never_started_counts_from_the_service_start()
    {
        using var w = Watchdog();
        w.Start();
        _time.Advance(TimeSpan.FromSeconds(11));
        Assert.Single(_gaps);
    }
}
