using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>Encrypts secrets at rest. DPAPI <c>LocalMachine</c> in the service.</summary>
public interface IProtector
{
    byte[] Protect(byte[] data);

    /// <exception cref="CryptographicException">Not protected by this machine.</exception>
    byte[] Unprotect(byte[] data);
}

public sealed record PairedIdentity(string DeviceId, string StationId, string ArenaId, string StationLabel)
{
    public Identity ToIdentity() => new(DeviceId, StationId);
}

/// <summary>A report waiting to be sent: it keeps its <c>occurredAt</c> and gets a fresh <c>seq</c> when sent.</summary>
public sealed record BufferedReport(DateTimeOffset OccurredAt, ReportBody Body);

/// <summary>Everything the agent keeps across restarts. Secrets are stored already protected.</summary>
public sealed record StoredState
{
    public long Seq { get; init; }
    public string? CredentialProtected { get; init; }
    public string? KeySeedProtected { get; init; }
    public PairedIdentity? Paired { get; init; }
    public string? GatewayUrl { get; init; }
    public IReadOnlyDictionary<string, string>? TrustedKeys { get; init; }
    public string? KeysetEtag { get; init; }
    public long OffsetMs { get; init; }
    public RunningSession? Session { get; init; }
    public long LastAppliedRev { get; init; }
    /// <summary>The last command processed, applied or rejected: decides "ack each new command once" (§5 rule 6).</summary>
    public long LastAppliedCmdSeq { get; init; }

    /// <summary>
    /// The last command actually applied, never a rejected one: sent as <c>appliedCmdSeq</c> on every
    /// hello and sync, so pkbx keeps a player's extension even when its ack was lost (§4, §5 rule 7).
    /// </summary>
    public long? ConfirmedCmdSeq { get; init; }
    public StringsDto? Strings { get; init; }
    public BrandDto? Brand { get; init; }
    public GamesDto? Games { get; init; }
    public IReadOnlyList<BufferedReport> Reports { get; init; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    Converters = [typeof(IsoDateConverter), typeof(NullableIsoDateConverter)])]
[JsonSerializable(typeof(StoredState))]
internal sealed partial class StoreJsonContext : JsonSerializerContext;

/// <summary>
/// The agent's durable state in one JSON file (<c>%ProgramData%\PKBX\agent\state.json</c>), written
/// atomically (temp file + replace) on every change. Credential and key seed go through
/// <see cref="IProtector"/>, never in plain text. It is the <see cref="ISeqStore"/> (seq on disk
/// before it is used) and the <see cref="ISessionStore"/>.
/// </summary>
public sealed class AgentStore : ISeqStore, ISessionStore
{
    private readonly string _path;
    private readonly IProtector _protector;
    private readonly Lock _gate = new();
    private StoredState _state;

    public AgentStore(string path, IProtector protector)
    {
        _path = path;
        _protector = protector;
        _state = Read();
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PKBX", "agent", "state.json");

    public StoredState State
    {
        get { lock (_gate) return _state; }
    }

    /// <summary>Applies <paramref name="change"/> and writes it to disk before returning.</summary>
    public void Update(Func<StoredState, StoredState> change)
    {
        lock (_gate)
        {
            var next = change(_state);
            Write(next);
            _state = next;
        }
    }

    public DeviceCredential? Credential =>
        Unprotect(State.CredentialProtected) is { } bytes ? new DeviceCredential(Encoding.UTF8.GetString(bytes)) : null;

    public DeviceKey? Key =>
        Unprotect(State.KeySeedProtected) is { Length: DeviceKey.SeedSize } seed ? DeviceKey.FromSeed(seed) : null;

    public void SetSecrets(DeviceCredential credential, DeviceKey key) => Update(s => s with
    {
        CredentialProtected = Protect(Encoding.UTF8.GetBytes(credential.Value)),
        KeySeedProtected = Protect(key.Seed),
    });

    /// <summary>Revoked or repair required (confirmed): forget everything but <c>seq</c>.</summary>
    public void Unpair() => Update(s => new StoredState { Seq = s.Seq });

    long ISeqStore.Load() => State.Seq;

    public void Save(long value) => Update(s => s with { Seq = value });

    RunningSession? ISessionStore.Load() => State.Session;

    public void Save(RunningSession? session) => Update(s => s with { Session = session });

    private string Protect(byte[] data) => Convert.ToBase64String(_protector.Protect(data));

    private byte[]? Unprotect(string? text)
    {
        if (text is null) return null;
        try
        {
            return _protector.Unprotect(Convert.FromBase64String(text));
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null; // protected elsewhere (copied disk, other machine): as good as absent, pair again
        }
    }

    private StoredState Read()
    {
        if (!File.Exists(_path)) return new StoredState();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(_path), StoreJsonContext.Default.StoredState)
                   ?? new StoredState();
        }
        catch (JsonException)
        {
            // Unreadable: keep it for support and start unpaired (a new pairing gets a new device and seq space).
            File.Move(_path, $"{_path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}");
            return new StoredState();
        }
    }

    private void Write(StoredState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, StoreJsonContext.Default.StoredState);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(_path)) File.Replace(tmp, _path, destinationBackupFileName: null);
        else File.Move(tmp, _path);
    }
}
