using System.Text;
using Pkbx.Agent.Core.Dto;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public sealed class AgentStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pkbx-store-" + Guid.NewGuid().ToString("N"));
    private string StatePath => Path.Combine(_dir, "agent", "state.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    /// <summary>Stands in for DPAPI: reversible, and leaves no plaintext behind.</summary>
    private sealed class XorProtector : IProtector
    {
        public byte[] Protect(byte[] data) => [.. data.Select(b => (byte)(b ^ 0x5A)), 0x01];
        public byte[] Unprotect(byte[] data)
        {
            if (data.Length == 0 || data[^1] != 0x01) throw new System.Security.Cryptography.CryptographicException("not ours");
            return [.. data[..^1].Select(b => (byte)(b ^ 0x5A))];
        }
    }

    private AgentStore Open() => new(StatePath, new XorProtector());

    [Fact]
    public void A_new_store_is_empty_and_creates_its_folder_on_first_write()
    {
        var store = Open();
        Assert.Equal(0, store.State.Seq);
        Assert.Null(store.Credential);
        Assert.Null(store.Key);

        store.Update(s => s with { OffsetMs = 5 });

        Assert.True(File.Exists(StatePath));
    }

    [Fact]
    public void Secrets_are_stored_protected_and_come_back()
    {
        var credential = DeviceCredential.Generate();
        var key = DeviceKey.Generate();
        Open().SetSecrets(credential, key);

        var text = File.ReadAllText(StatePath);
        Assert.DoesNotContain(credential.Value, text);
        Assert.DoesNotContain(Convert.ToBase64String(key.Seed), text);
        Assert.DoesNotContain(Base64Url.Encode(key.Seed), text);

        var back = Open();
        Assert.Equal(credential, back.Credential);
        Assert.Equal(key.PublicKey, back.Key!.PublicKey);
    }

    [Fact]
    public void The_whole_state_survives_a_restart()
    {
        var store = Open();
        var session = new RunningSession("ses_1", DateTimeOffset.Parse("2026-11-23T18:00:00Z"), DateTimeOffset.Parse("2026-11-23T19:00:00Z"));
        store.Update(s => s with
        {
            Paired = new PairedIdentity("dev_1", "st_1", "ar_1", "PC 3"),
            GatewayUrl = "https://devices.pkbx.land",
            TrustedKeys = new Dictionary<string, string> { ["k1"] = "pk1" },
            KeysetEtag = "e1",
            OffsetMs = -25_000,
            LastAppliedRev = 12,
            LastAppliedCmdSeq = 4,
            ConfirmedCmdSeq = 3,
            Strings = new StringsDto("es-EC", "s1", new Dictionary<string, string> { ["a"] = "b" }),
            Games = new GamesDto("g1", [new GameDto("g_1", "AC")], true),
        });
        store.Save(session);

        var back = Open().State;
        Assert.Equal(new PairedIdentity("dev_1", "st_1", "ar_1", "PC 3"), back.Paired);
        Assert.Equal("https://devices.pkbx.land", back.GatewayUrl);
        Assert.Equal("pk1", back.TrustedKeys!["k1"]);
        Assert.Equal(("e1", -25_000L, 12L, 4L), (back.KeysetEtag, back.OffsetMs, back.LastAppliedRev, back.LastAppliedCmdSeq));
        Assert.Equal(3L, back.ConfirmedCmdSeq);
        Assert.Equal("b", back.Strings!.Messages["a"]);
        Assert.Equal("AC", Assert.Single(back.Games!.Items).Name);
        Assert.Equal(session, back.Session);
    }

    [Fact]
    public void Seq_is_on_disk_before_it_is_handed_out()
    {
        var counter = new SeqCounter(Open());
        var seq = counter.Next();

        Assert.Equal(seq, ((ISeqStore)Open()).Load());
        Assert.Equal(seq + 1, new SeqCounter(Open()).Next()); // restart
    }

    [Fact]
    public void A_hold_session_persists_without_a_session_id()
    {
        var hold = new RunningSession(null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1));
        Open().Save(hold);
        Assert.Equal(hold, ((ISessionStore)Open()).Load());
        Open().Save(null);
        Assert.Null(((ISessionStore)Open()).Load());
    }

    [Fact]
    public void Buffered_reports_persist_with_their_kind()
    {
        var at = DateTimeOffset.Parse("2026-11-23T18:30:00Z");
        Open().Update(s => s with
        {
            Reports = [
                new BufferedReport(at, new UsageBody("ses_1", at.AddHours(-1), at, true)),
                new BufferedReport(at, new GameLaunchedBody("ses_1", "g_1")),
            ],
        });

        var reports = Open().State.Reports;
        Assert.Equal(new UsageBody("ses_1", at.AddHours(-1), at, true), reports[0].Body);
        Assert.IsType<GameLaunchedBody>(reports[1].Body);
    }

    [Fact]
    public void Writes_leave_no_temp_file_behind()
    {
        var store = Open();
        for (var i = 0; i < 20; i++) store.Save(i);
        Assert.Equal(["state.json"], Directory.GetFiles(Path.GetDirectoryName(StatePath)!).Select(Path.GetFileName));
    }

    [Fact]
    public void A_corrupt_file_is_set_aside_and_the_store_starts_empty()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        File.WriteAllText(StatePath, "{ not json", Encoding.UTF8);

        var store = Open();

        Assert.Null(store.State.Paired);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(StatePath)!, "state.json.corrupt-*"));
    }

    [Fact]
    public void Secrets_another_machine_protected_are_treated_as_absent()
    {
        Open().SetSecrets(DeviceCredential.Generate(), DeviceKey.Generate());
        var foreign = new AgentStore(StatePath, new ThrowingProtector());
        Assert.Null(foreign.Credential);
        Assert.Null(foreign.Key);
    }

    [Fact]
    public void Unpair_forgets_everything_but_seq()
    {
        var store = Open();
        store.SetSecrets(DeviceCredential.Generate(), DeviceKey.Generate());
        store.Save(41);
        store.Update(s => s with { Paired = new PairedIdentity("d", "s", "a", "l"), TrustedKeys = new Dictionary<string, string> { ["k"] = "p" } });

        store.Unpair();

        var back = Open();
        Assert.Equal(41, back.State.Seq);
        Assert.Null(back.State.Paired);
        Assert.Null(back.State.TrustedKeys);
        Assert.Null(back.Credential);
        Assert.Null(back.Key);
    }

    private sealed class ThrowingProtector : IProtector
    {
        public byte[] Protect(byte[] data) => throw new System.Security.Cryptography.CryptographicException();
        public byte[] Unprotect(byte[] data) => throw new System.Security.Cryptography.CryptographicException();
    }
}
