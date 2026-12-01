using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pkbx.Ipc;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true)]
[JsonSerializable(typeof(IpcMessage))]
internal sealed partial class IpcJsonContext : JsonSerializerContext;

/// <summary>One JSON object per line, UTF-8, <c>\n</c>-terminated.</summary>
public static class PipeFraming
{
    /// <summary>Longest line accepted; a longer one means a broken or hostile peer.</summary>
    public const int MaxLineChars = 256 * 1024;

    private static readonly JsonSerializerOptions Options = new(IpcJsonContext.Default.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<IpcMessage> TypeInfo =
        (System.Text.Json.Serialization.Metadata.JsonTypeInfo<IpcMessage>)Options.GetTypeInfo(typeof(IpcMessage));

    public static string Serialize(IpcMessage message) => JsonSerializer.Serialize(message, TypeInfo);

    /// <returns>The message, or null when the line is not a message this version knows.</returns>
    public static IpcMessage? Deserialize(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, TypeInfo);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public static async Task WriteAsync(Stream stream, IpcMessage message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(Serialize(message) + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the next message, skipping lines that are not messages. Null at end of stream.
    /// </summary>
    /// <exception cref="InvalidDataException">A line longer than <see cref="MaxLineChars"/>.</exception>
    public static async Task<IpcMessage?> ReadAsync(TextReader reader, CancellationToken ct)
    {
        var line = new StringBuilder();
        var one = new char[1];
        while (true)
        {
            var n = await reader.ReadAsync(one.AsMemory(), ct).ConfigureAwait(false);
            if (n == 0) return null; // a half line at the end is dropped
            if (one[0] != '\n')
            {
                if (line.Length >= MaxLineChars) throw new InvalidDataException($"IPC line over {MaxLineChars} chars");
                line.Append(one[0]);
                continue;
            }
            var text = line.ToString().TrimEnd('\r');
            line.Clear();
            if (text.Length == 0) continue;
            if (Deserialize(text) is { } message) return message;
        }
    }
}
