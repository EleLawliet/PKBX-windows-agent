using System.Security.Cryptography;
using System.Text;
using Pkbx.Agent.Core;

namespace Pkbx.Agent.Service;

/// <summary>
/// DPAPI with machine scope: the secrets in <c>state.json</c> open only on this PC, for processes
/// that can read the file (the folder's ACL keeps it to SYSTEM and Administrators).
/// </summary>
public sealed class DpapiProtector : IProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("pkbx-agent-v1");

    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Entropy, DataProtectionScope.LocalMachine);

    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine);
}
