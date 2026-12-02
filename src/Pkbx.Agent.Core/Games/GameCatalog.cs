using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pkbx.Ipc;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>How to start one game on this PC.</summary>
public sealed record CatalogEntry(string Launch, string? Args, string? WorkingDir, IReadOnlyList<string> CloseOnLock);

/// <summary>
/// The PC's <c>games.json</c>, filled in once by the arena:
/// <c>{ "games": { "&lt;pkbx id&gt;": { "launch", "args", "workingDir", "closeOnLock": [] } } }</c>.
/// The launcher shows a game only when PKBX offers it and it is here: never a button that opens
/// nothing. Bad entries are skipped one by one, with a log line saying why.
/// </summary>
public sealed class GameCatalog
{
    private static readonly HashSet<string> RefusedSchemes =
        new(StringComparer.OrdinalIgnoreCase) { "file", "javascript", "vbscript", "data", "about", "http", "https", "ftp" };

    private readonly IReadOnlyDictionary<string, CatalogEntry> _entries;

    private GameCatalog(IReadOnlyDictionary<string, CatalogEntry> entries) => _entries = entries;

    public static GameCatalog Empty { get; } = new(new Dictionary<string, CatalogEntry>());

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(AgentStore.DefaultPath)!, "games.json");

    public int Count => _entries.Count;

    /// <summary>The launcher item for an offered game, or null when this PC cannot start it.</summary>
    public GameItem? ItemFor(Game game) => _entries.TryGetValue(game.Id, out var e)
        ? new GameItem(game.Id, game.Name, e.Launch, e.Args, e.WorkingDir, e.CloseOnLock)
        : null;

    public static GameCatalog Load(string path, ILogger log)
    {
        try
        {
            return Parse(File.ReadAllText(path), log);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            log.LogInformation("No game catalog at {Path}: the launcher shows no games", path);
            return Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(e, "Game catalog {Path} unreadable", path);
            return Empty;
        }
    }

    public static GameCatalog Parse(string json, ILogger log)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e)
        {
            log.LogWarning("Game catalog is not valid JSON: {Error}", e.Message);
            return Empty;
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("games", out var games)
                || games.ValueKind != JsonValueKind.Object)
            {
                log.LogWarning("Game catalog has no \"games\" object");
                return Empty;
            }

            var entries = new Dictionary<string, CatalogEntry>(StringComparer.Ordinal);
            foreach (var game in games.EnumerateObject())
            {
                if (Entry(game.Value, out var why) is { } entry) entries[game.Name] = entry;
                else log.LogWarning("Game catalog entry {GameId} ignored: {Why}", game.Name, why);
            }
            return new GameCatalog(entries);
        }
    }

    private static CatalogEntry? Entry(JsonElement e, out string why)
    {
        why = "";
        if (e.ValueKind != JsonValueKind.Object) { why = "not an object"; return null; }

        var launch = Text(e, "launch")?.Trim();
        if (string.IsNullOrEmpty(launch)) { why = "no launch"; return null; }
        if (!IsExecutable(launch) && !IsStoreUri(launch))
        {
            why = "launch must be an absolute .exe path or a store URI (steam://, com.epicgames.launcher:// …)";
            return null;
        }

        var close = new List<string>();
        if (e.TryGetProperty("closeOnLock", out var names) && names.ValueKind == JsonValueKind.Array)
        {
            foreach (var n in names.EnumerateArray())
            {
                var name = n.ValueKind == JsonValueKind.String ? n.GetString()!.Trim() : "";
                if (name.Length == 0 || name != Path.GetFileName(name) || name.Contains('/') || name.Contains('\\') || name.StartsWith('.'))
                {
                    why = $"closeOnLock entry \"{name}\" is not a bare executable name";
                    return null;
                }
                close.Add(Path.HasExtension(name) ? name : name + ".exe");
            }
        }
        return new CatalogEntry(launch, Text(e, "args"), Text(e, "workingDir"), close);
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static bool IsExecutable(string launch) =>
        Path.IsPathFullyQualified(launch) && launch.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsStoreUri(string launch) =>
        !Path.IsPathFullyQualified(launch)
        && Uri.TryCreate(launch, UriKind.Absolute, out var uri)
        && !RefusedSchemes.Contains(uri.Scheme)
        && launch.Contains("://", StringComparison.Ordinal);
}
