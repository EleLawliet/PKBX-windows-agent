using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Pkbx.Ipc;

namespace Pkbx.Agent.Service;

/// <summary>
/// The pipe the shell connects to, <c>\\.\pipe\pkbx-agent</c>, readable and writable only by
/// SYSTEM (the service) and the kiosk account. The first instance is created with
/// <see cref="PipeOptions.FirstPipeInstance"/>: if another process already holds the name, the
/// service refuses to share it rather than talk to an impostor.
/// </summary>
public static class ShellPipeServer
{
    public static PipeServer Create(SecurityIdentifier kioskAccount, ILogger log, string name = PipeServer.DefaultName)
    {
        var security = Security(kioskAccount);
        var first = 1;
        return new PipeServer(name, pipeName =>
        {
            var options = PipeOptions.Asynchronous;
            if (Interlocked.Exchange(ref first, 0) == 1) options |= PipeOptions.FirstPipeInstance;
            try
            {
                return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options, 0, 0, security);
            }
            catch (UnauthorizedAccessException e) when (options.HasFlag(PipeOptions.FirstPipeInstance))
            {
                log.LogCritical(e, "Pipe {Name} already exists, held by another process; not sharing it", pipeName);
                Interlocked.Exchange(ref first, 1);
                throw new IOException("pipe name taken", e);
            }
        });
    }

    /// <summary>What the shell may do on the pipe; the shell asks for exactly these when it connects.</summary>
    public const PipeAccessRights KioskRights = PipeAccessRights.ReadData | PipeAccessRights.WriteData
        | PipeAccessRights.ReadAttributes | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;

    public static PipeSecurity Security(SecurityIdentifier kioskAccount)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // owned by SYSTEM: the shell refuses any pipe that is not, and the kiosk user cannot create one that is
        security.SetOwner(system);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        // no ReadWrite: it includes CreateNewInstance, which would let a kiosk process add its own server instances
        security.AddAccessRule(new PipeAccessRule(kioskAccount, KioskRights, AccessControlType.Allow));
        return security;
    }

    /// <summary>Resolves the kiosk account name (e.g. <c>.\pkbx-kiosk</c>) configured at install time.</summary>
    public static SecurityIdentifier ResolveAccount(string account) =>
        (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
}
