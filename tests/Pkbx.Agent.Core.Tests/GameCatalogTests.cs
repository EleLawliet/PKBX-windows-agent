using Microsoft.Extensions.Logging.Abstractions;
using Pkbx.Ipc;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public class GameCatalogTests
{
    private static GameCatalog Parse(string json) => GameCatalog.Parse(json, NullLogger.Instance);

    private const string Catalog = """
        {
          "games": {
            "g_cs2": { "launch": "steam://rungameid/730", "closeOnLock": ["cs2.exe"] },
            "g_ac":  { "launch": "C:\\Games\\AC\\acs.exe", "args": "-fast", "workingDir": "C:\\Games\\AC" },
            "g_off": { "launch": "C:\\Games\\Off\\off.exe" }
          }
        }
        """;

    [Fact]
    public void The_launcher_shows_only_offered_games_that_have_a_catalog_entry_in_the_server_order()
    {
        var catalog = Parse(Catalog);
        Game[] offered = [new("g_ac", "Assetto Corsa"), new("g_new", "Not installed"), new("g_cs2", "Counter-Strike 2")];

        var items = offered.Select(catalog.ItemFor).OfType<GameItem>().ToList();

        Assert.Equal(
            [
                new GameItem("g_ac", "Assetto Corsa", @"C:\Games\AC\acs.exe", "-fast", @"C:\Games\AC", []),
                new GameItem("g_cs2", "Counter-Strike 2", "steam://rungameid/730", null, null, ["cs2.exe"]),
            ],
            items,
            new GameItemComparer());
    }

    [Theory]
    [InlineData("""{ "games": { "g_1": { } } }""")]
    [InlineData("""{ "games": { "g_1": { "launch": "" } } }""")]
    [InlineData("""{ "games": { "g_1": { "launch": "   " } } }""")]
    [InlineData("""{ "games": { "g_1": { "launch": "acs.exe" } } }""")]
    [InlineData("""{ "games": { "g_1": { "launch": "javascript:alert(1)" } } }""")]
    [InlineData("""{ "games": { "g_1": { "launch": "file:///C:/x.exe" } } }""")]
    [InlineData("""{ "games": { "g_1": { "launch": "C:\\x.exe", "closeOnLock": ["..\\evil.exe"] } } }""")]
    [InlineData("""{ "games": { "g_1": "C:\\x.exe" } }""")]
    public void An_invalid_entry_is_ignored(string json) =>
        Assert.Null(Parse(json).ItemFor(new Game("g_1", "X")));

    [Fact]
    public void One_bad_entry_does_not_hide_the_good_ones()
    {
        var catalog = Parse("""{ "games": { "bad": { "launch": "" }, "good": { "launch": "steam://rungameid/1" } } }""");
        Assert.Null(catalog.ItemFor(new Game("bad", "B")));
        Assert.NotNull(catalog.ItemFor(new Game("good", "G")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "games": [] }""")]
    public void A_broken_file_is_an_empty_catalog(string json) =>
        Assert.Null(Parse(json).ItemFor(new Game("g_1", "X")));

    [Fact]
    public void A_missing_file_is_an_empty_catalog()
    {
        var catalog = GameCatalog.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "games.json"), NullLogger.Instance);
        Assert.Equal(0, catalog.Count);
    }

    [Fact]
    public void Close_on_lock_names_are_normalised_to_bare_exe_names()
    {
        var catalog = Parse("""{ "games": { "g": { "launch": "steam://rungameid/1", "closeOnLock": ["CS2.EXE", "helper"] } } }""");
        Assert.Equal(["CS2.EXE", "helper.exe"], catalog.ItemFor(new Game("g", "G"))!.CloseOnLock);
    }

    private sealed class GameItemComparer : IEqualityComparer<GameItem>
    {
        public bool Equals(GameItem? a, GameItem? b) =>
            a is not null && b is not null && (a.Id, a.Name, a.Launch, a.Args, a.WorkingDir) == (b.Id, b.Name, b.Launch, b.Args, b.WorkingDir)
            && (a.CloseOnLock ?? []).SequenceEqual(b.CloseOnLock ?? []);

        public int GetHashCode(GameItem obj) => obj.Id.GetHashCode();
    }
}
