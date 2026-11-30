using System.Text.Json;

namespace Pkbx.Agent.Core.Gateway;

/// <summary>A decoded WebSocket text frame: an Engine.IO 4 packet, or a Socket.IO 5 packet inside an EIO message.</summary>
public abstract record Frame
{
    private Frame() { }

    public sealed record Open(string HandshakeJson) : Frame;
    public sealed record Close : Frame;
    public sealed record Ping : Frame;
    public sealed record Pong : Frame;
    public sealed record Noop : Frame;
    public sealed record Connected(string Json) : Frame;
    public sealed record ConnectError(string Message) : Frame;
    public sealed record Disconnect : Frame;

    /// <summary><paramref name="Args"/> are the exact JSON texts after the event name.</summary>
    public sealed record Event(string Name, long? AckId, IReadOnlyList<string> Args) : Frame
    {
        public bool Equals(Event? other) =>
            other is not null && Name == other.Name && AckId == other.AckId && Args.SequenceEqual(other.Args);

        public override int GetHashCode() => HashCode.Combine(Name, AckId, Args.Count);
    }

    public sealed record Ack(long AckId, IReadOnlyList<string> Args) : Frame
    {
        public bool Equals(Ack? other) => other is not null && AckId == other.AckId && Args.SequenceEqual(other.Args);
        public override int GetHashCode() => HashCode.Combine(AckId, Args.Count);
    }

    public sealed record Unknown(string Text) : Frame;
}

/// <summary>
/// Engine.IO protocol 4 / Socket.IO protocol 5 text framing over WebSocket, namespace <c>/</c>
/// only (protocol §3). One WebSocket message is one Engine.IO packet. Decoding never throws.
/// </summary>
public static class SocketIoPacket
{
    public const string Pong = "3";

    /// <summary><c>{gatewayUrl}/socket.io/?EIO=4&amp;transport=websocket</c>, with http(s) → ws(s).</summary>
    public static Uri WebSocketUri(Uri gatewayUrl)
    {
        var builder = new UriBuilder(gatewayUrl)
        {
            Scheme = gatewayUrl.Scheme == Uri.UriSchemeHttps || gatewayUrl.Scheme == "wss" ? "wss" : "ws",
            Path = gatewayUrl.AbsolutePath.TrimEnd('/') + "/socket.io/",
            Query = "EIO=4&transport=websocket",
        };
        if (gatewayUrl.IsDefaultPort) builder.Port = -1;
        return builder.Uri;
    }

    /// <summary>Socket.IO CONNECT to <c>/</c> with the handshake <c>auth</c> object.</summary>
    public static string Connect(string authJson) => "40" + authJson;

    public static string Event(string name, string bodyJson, long? ackId) =>
        $"42{ackId}[\"{System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(name)}\",{bodyJson}]";

    public static Frame Decode(string text)
    {
        if (text.Length == 0) return new Frame.Unknown(text);
        return text[0] switch
        {
            '0' => new Frame.Open(text[1..]),
            '1' => new Frame.Close(),
            '2' => new Frame.Ping(),
            '3' => new Frame.Pong(),
            '4' when text.Length > 1 => DecodeSocket(text, text.AsSpan(1)),
            '6' => new Frame.Noop(),
            _ => new Frame.Unknown(text),
        };
    }

    private static Frame DecodeSocket(string text, ReadOnlySpan<char> packet)
    {
        var type = packet[0];
        var rest = packet[1..];

        if (rest.Length > 0 && rest[0] == '/')
        {
            var comma = rest.IndexOf(',');
            var ns = comma < 0 ? rest : rest[..comma];
            if (!ns.SequenceEqual("/")) return new Frame.Unknown(text);
            rest = comma < 0 ? [] : rest[(comma + 1)..];
        }

        var digits = 0;
        while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
        long? ackId = digits > 0 && long.TryParse(rest[..digits], out var id) ? id : null;
        var json = rest[digits..].ToString();

        try
        {
            switch (type)
            {
                case '0':
                    return new Frame.Connected(json);
                case '1':
                    return new Frame.Disconnect();
                case '4':
                    using (var doc = JsonDocument.Parse(json))
                    {
                        var message = doc.RootElement.ValueKind == JsonValueKind.Object
                                      && doc.RootElement.TryGetProperty("message", out var m)
                                      && m.ValueKind == JsonValueKind.String
                            ? m.GetString()!
                            : "";
                        return new Frame.ConnectError(message);
                    }
                case '2':
                    {
                        var args = Array(json);
                        if (args is null || args.Count == 0 || args[0].Name is not { } name)
                            return new Frame.Unknown(text);
                        return new Frame.Event(name, ackId, [.. args.Skip(1).Select(a => a.Raw)]);
                    }
                case '3' when ackId is { } ack:
                    {
                        var args = Array(json);
                        return args is null ? new Frame.Unknown(text) : new Frame.Ack(ack, [.. args.Select(a => a.Raw)]);
                    }
                default:
                    return new Frame.Unknown(text); // binary events/acks are never used by the gateway
            }
        }
        catch (JsonException)
        {
            return new Frame.Unknown(text);
        }
    }

    private static List<(string? Name, string Raw)>? Array(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        return [.. doc.RootElement.EnumerateArray().Select(e =>
            (e.ValueKind == JsonValueKind.String ? e.GetString() : null, e.GetRawText()))];
    }
}
