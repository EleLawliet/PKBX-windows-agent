using Pkbx.Agent.Core;
using Pkbx.Agent.Core.Dto;
using Pkbx.Agent.Core.Gateway;
using Pkbx.Ipc;

namespace Pkbx.Agent.Service;

public sealed class AgentOptions
{
    /// <summary>PKBX's base URL, set at install time (<c>-BaseUrl</c>).</summary>
    public string BaseUrl { get; set; } = "https://pkbx.land";

    /// <summary>The kiosk account allowed on the pipe, e.g. <c>.\pkbx-kiosk</c>. Empty: current user only (development).</summary>
    public string? KioskAccount { get; set; }

    public string? StatePath { get; set; }

    public string? CatalogPath { get; set; }

    /// <summary>What the lock-screen QR encodes; <c>{baseUrl}</c> and <c>{token}</c> are filled in.</summary>
    public string CheckInUrl { get; set; } = "{baseUrl}/checkin/{token}";

    public string QrUrl(string token) => CheckInUrl
        .Replace("{baseUrl}", BaseUrl.TrimEnd('/'), StringComparison.Ordinal)
        .Replace("{token}", Uri.EscapeDataString(token), StringComparison.Ordinal);
}

/// <summary>
/// The Windows service: runs the <see cref="StationAgent"/>, publishes its view to the shell over
/// the pipe, forwards the shell's requests, and reports <c>kiosk_removed</c> when the shell's
/// heartbeat stops for more than 10 s while paired (once per outage).
/// </summary>
public sealed class AgentWorker(AgentOptions options, ILogger<AgentWorker> log, ILoggerFactory loggers) : BackgroundService
{
    private static readonly TimeSpan HeartbeatLimit = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("PKBX agent {Version} starting against {BaseUrl}", AgentInfo.Version, options.BaseUrl);

        var store = new AgentStore(options.StatePath ?? AgentStore.DefaultPath, new DpapiProtector());
        using var http = new HttpClient();
        var api = new DeviceApi(http, new Uri(options.BaseUrl));
        await using var agent = new StationAgent(api, new GatewayConnector(loggers.CreateLogger<GatewayConnector>()),
            store, TimeProvider.System, loggers.CreateLogger<StationAgent>());
        await using var pipe = CreatePipe();

        using var watchdog = new HeartbeatWatchdog(TimeProvider.System, HeartbeatLimit,
            armed: () => store.State.Paired is not null,
            onGap: gap =>
            {
                log.LogWarning("No heartbeat from the shell for {Gap}: kiosk_removed", gap);
                agent.ReportTamper(TamperSignal.KioskRemoved, (long)gap.TotalMilliseconds);
            });

        var catalog = new CatalogFile(options.CatalogPath ?? GameCatalog.DefaultPath, log);
        // always the current offset: the shell reads the wall clock once, when a state arrives
        UiState Ui(AgentView view) =>
            UiStateBuilder.Build(view with { OffsetMs = agent.OffsetMs }, games: catalog.Current.ItemFor, qrUrl: options.QrUrl);

        string? shownCode = null;
        agent.Changed += view =>
        {
            if (view.PairingCode?.Code is { } code && code != shownCode)
                log.LogInformation("Pairing code {Code} (valid until {ExpiresAt:o})", code, view.PairingCode.ExpiresAt);
            shownCode = view.PairingCode?.Code;
            pipe.Publish(Ui(view));
        };
        pipe.MessageReceived += message =>
        {
            switch (message)
            {
                case Heartbeat: watchdog.Beat(); break;
                case LaunchedGame g: agent.ReportGameLaunched(g.GameId); break;
                case ExtendRequest e: agent.RequestExtension(e.Minutes); break;
                case StopRequest: agent.RequestStop(); break;
                case UiStateRequest: pipe.Publish(Ui(agent.View)); break;
            }
        };
        pipe.ClientsChanged += n =>
        {
            log.LogInformation("Shell connections: {Count}", n);
            if (n > 0) pipe.Publish(Ui(agent.View)); // never leave a new shell on a cached state with an old offset
        };

        pipe.Publish(Ui(agent.View));
        pipe.Start();
        watchdog.Start();
        try
        {
            await agent.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            log.LogInformation("PKBX agent stopping");
        }
    }

    private PipeServer CreatePipe()
    {
        if (string.IsNullOrWhiteSpace(options.KioskAccount))
        {
            log.LogWarning("No kiosk account configured: the pipe uses default permissions (development only)");
            return new PipeServer(PipeServer.DefaultName);
        }
        return ShellPipeServer.Create(ShellPipeServer.ResolveAccount(options.KioskAccount), log);
    }
}

/// <summary><c>games.json</c>, read again whenever its write time changes (checked at each publish).</summary>
internal sealed class CatalogFile(string path, ILogger log)
{
    private DateTime _stamp = DateTime.MinValue;
    private GameCatalog _catalog = GameCatalog.Empty;

    private readonly Lock _gate = new();

    public GameCatalog Current
    {
        get
        {
            lock (_gate) return Refresh();
        }
    }

    private GameCatalog Refresh()
    {
        var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        if (stamp != _stamp)
        {
            _catalog = GameCatalog.Load(path, log);
            _stamp = stamp;
            log.LogInformation("Game catalog: {Count} games", _catalog.Count);
        }
        return _catalog;
    }
}
