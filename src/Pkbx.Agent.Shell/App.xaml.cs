using System.Windows;
using Pkbx.Ipc;

namespace Pkbx.Agent.Shell;

/// <summary>
/// The kiosk account's shell. It starts locked and only shows what the service says: it has no
/// network, no credential and no protocol logic. If it is killed, Shell Launcher starts it again.
/// </summary>
public partial class App : Application
{
    private PipeClient? _pipe;
    private ShellController? _controller;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // --dev: talk to a service run from a console as the current user (no kiosk ACL, not SYSTEM)
        _pipe = e.Args.Contains("--dev")
            ? new PipeClient(PipeServer.DefaultName)
            : new PipeClient(PipeServer.DefaultName, trustServer: ServiceIdentity.IsService, createPipe: ServiceIdentity.Connect);
        _controller = new ShellController(_pipe, Dispatcher);
        _controller.Start();
        _pipe.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _controller?.Dispose();
        _pipe?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        base.OnExit(e);
    }
}
