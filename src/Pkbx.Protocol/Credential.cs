using System.Security.Cryptography;
using System.Text;

namespace Pkbx.Protocol;

/// <summary>
/// The <c>Authorization: Device &lt;credential&gt;</c> secret: 32 random bytes in base64url,
/// generated on the device. The server only ever sees <see cref="HashHex"/>.
/// </summary>
public readonly record struct DeviceCredential(string Value)
{
    /// <summary><c>credentialHash</c>: lowercase hex SHA-256 of the credential text (protocol §2).</summary>
    public string HashHex => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Value)));

    public string Header => $"Device {Value}";

    public static DeviceCredential Generate() => new(Base64Url.Encode(RandomNumberGenerator.GetBytes(32)));

    // Keep the secret out of logs and exception messages.
    public override string ToString() => "DeviceCredential(***)";
}
