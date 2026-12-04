using Pkbx.Ipc;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>
/// Turns the agent's <see cref="AgentView"/> into the <see cref="UiState"/> the shell draws: texts
/// resolved from the arena's strings (built-in Spanish ones until those arrive), the lock state over
/// any stale screen, and a QR only while locked. Players extend from their phone: the station offers nothing.
/// </summary>
public static class UiStateBuilder
{
    /// <summary>Shown before the server's strings arrive, or when a key is missing from them.</summary>
    private static readonly IReadOnlyDictionary<string, string> BuiltIn = new Dictionary<string, string>
    {
        ["starting"] = "Iniciando…",
        ["pairing"] = "Empareja esta estación",
        ["pairing.body"] = "Ingresa este código en PKBX → Estaciones → Dispositivos",
        ["locked"] = "Estación bloqueada",
        ["pending"] = "Un momento…",
        ["unlocked"] = "Sesión en curso",
        ["hold"] = "Estación reservada",
        ["see_staff"] = "Llama al personal",
        ["update_required"] = "Actualización necesaria",
        ["update_required.body"] = "Llama al personal para actualizar esta estación",
    };

    /// <param name="games">How this PC starts an offered game (the catalog); null hides it. Omitted: every game, without launch details.</param>
    public static UiState Build(AgentView view, Func<Game, GameItem?>? games = null, Func<string, string>? qrUrl = null)
    {
        var locked = view.LockState == LockState.Locked;
        var mode = ModeOf(view, locked);
        var (title, body) = Texts(view, mode);
        var unlockedSession = locked ? null : view.SessionId;

        return new UiState(
            Mode: mode,
            Locked: locked,
            Title: title,
            Body: body,
            StationLabel: view.StationLabel,
            PairingCode: view.Mode == AgentMode.Pairing ? view.PairingCode?.Code : null,
            Brand: view.Brand is { } b
                ? new BrandInfo(b.Name, b.LogoUrl, b.Colors.Background, b.Colors.Foreground, b.Colors.Brand,
                    b.Colors.BrandForeground, b.Colors.Header, b.Colors.HeaderForeground, b.Font)
                : null,
            Qr: locked && view.Mode == AgentMode.Locked && view.Qr is { } qr ? new QrInfo(qr.Token, qr.ExpiresAt, qrUrl?.Invoke(qr.Token)) : null,
            SessionId: unlockedSession,
            EndsAt: locked ? null : view.EndsAt,
            OffsetMs: view.OffsetMs,
            Games: [.. view.Games.Select(g => games is null ? new GameItem(g.Id, g.Name) : games(g)).OfType<GameItem>()],
            Notices: Notices(view),
            SeeStaff: view.Mode == AgentMode.SeeStaff,
            Online: view.Online);
    }

    /// <summary>
    /// The view's notices rendered from the arena's strings, warnings first and then in the server's
    /// order. A notice whose key the strings lack is not shown (no raw key on screen).
    /// </summary>
    private static IReadOnlyList<NoticeItem> Notices(AgentView view)
    {
        if (view.Strings is not { } strings || view.Notices.Count == 0) return [];
        return
        [
            .. view.Notices
                .Where(n => strings.Messages.ContainsKey(n.Key))
                .OrderBy(n => n.Level == NoticeLevel.Warning ? 0 : 1) // stable: keeps the server's order within a level
                .Select(n => new NoticeItem(n.Id, n.Level == NoticeLevel.Warning ? "warning" : "info",
                    strings.Render(n.Key, n.Params), HintOf(n, strings))),
        ];
    }

    /// <summary><c>canExtend: 1</c> → extend from the phone; <c>topUp: 1</c> → top up from the phone.</summary>
    private static string? HintOf(Notice notice, Strings strings)
    {
        var key = notice.Params.GetValueOrDefault("canExtend") == "1" ? "notice.extend_from_phone"
            : notice.Params.GetValueOrDefault("topUp") == "1" ? "notice.open_top_up"
            : null;
        return key is not null && strings.Messages.ContainsKey(key) ? strings.Render(key) : null;
    }

    private static string ModeOf(AgentView view, bool locked)
    {
        switch (view.Mode)
        {
            case AgentMode.Starting: return "starting";
            case AgentMode.Pairing: return "pairing";
            case AgentMode.SeeStaff: return "see_staff";
            case AgentMode.UpdateRequired: return "update_required";
        }
        // the lock state is the truth; the screen only refines it (pending while locked, hold while unlocked)
        return (locked, view.Screen?.Mode) switch
        {
            (true, ScreenMode.Pending) => "pending",
            (true, _) => "locked",
            (false, ScreenMode.Hold) => "hold",
            (false, _) => "unlocked",
        };
    }

    private static (string Title, string? Body) Texts(AgentView view, string mode)
    {
        var screen = view.Screen;
        var screenFits = screen is not null && Wire.Of(screen.Mode) == mode;
        if (!screenFits)
            return (BuiltIn[mode], BuiltIn.GetValueOrDefault(mode + ".body"));

        var messages = view.Strings;
        var title = messages is not null && messages.Messages.ContainsKey(screen!.Key)
            ? messages.Render(screen.Key, screen.Params)
            : BuiltIn[mode];
        var bodyKey = screen!.Mode == ScreenMode.Hold ? "hold.body" : screen.Key + ".body";
        var body = messages is not null && messages.Messages.ContainsKey(bodyKey)
            ? messages.Render(bodyKey, screen.Params)
            : null;
        return (title, body);
    }
}
