using Pkbx.Ipc;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>
/// Turns the agent's <see cref="AgentView"/> into the <see cref="UiState"/> the shell draws: texts
/// resolved from the arena's strings (built-in Spanish ones until those arrive), the lock state over
/// any stale screen, a QR only while locked, and extend options only for the running session.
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
            ExtendOptions: unlockedSession is not null && view.ExtendOffer is { } offer && offer.SessionId == unlockedSession
                ? [.. offer.Options]
                : [],
            SeeStaff: view.Mode == AgentMode.SeeStaff,
            Online: view.Online);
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
