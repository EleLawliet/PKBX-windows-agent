using System.IO;
using System.IO.Pipes;
using System.Security.Principal;

namespace Pkbx.Agent.Shell;

/// <summary>
/// How the shell makes sure it talks to the real PKBX service: it connects asking only for the
/// rights the pipe's ACL grants the kiosk account, and accepts the pipe only if SYSTEM owns it.
/// A process running as the kiosk user cannot create a pipe owned by SYSTEM.
/// </summary>
internal static class ServiceIdentity
{
    // must match ShellPipeServer.KioskRights in the service
    private const PipeAccessRights Rights = PipeAccessRights.ReadData | PipeAccessRights.WriteData
        | PipeAccessRights.ReadAttributes | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;

    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);

    public static NamedPipeClientStream Connect(string name) =>
        new(".", name, Rights, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);

    public static bool IsService(NamedPipeClientStream pipe) =>
        pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && owner == System;
}
