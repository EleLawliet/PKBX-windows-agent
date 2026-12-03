using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Dto;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    NumberHandling = JsonNumberHandling.Strict,
    Converters = [typeof(IsoDateConverter), typeof(NullableIsoDateConverter)])]
[JsonSerializable(typeof(EnvelopeDto))]
[JsonSerializable(typeof(PairStartRequest))]
[JsonSerializable(typeof(PairStartResponse))]
[JsonSerializable(typeof(PairStatusPayload))]
[JsonSerializable(typeof(PairStatusResponse))]
[JsonSerializable(typeof(PairResultDto))]
[JsonSerializable(typeof(KeysetPayloadDto))]
[JsonSerializable(typeof(SyncPayload))]
[JsonSerializable(typeof(PollPayload))]
[JsonSerializable(typeof(AckPayload))]
[JsonSerializable(typeof(ReportPayload))]
[JsonSerializable(typeof(ReportsRequest))]
[JsonSerializable(typeof(ReportsResponse))]
[JsonSerializable(typeof(OkResponse))]
[JsonSerializable(typeof(SocketReply))]
[JsonSerializable(typeof(ClosingDto))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(StateResponse))]
[JsonSerializable(typeof(StateResultDto))]
public sealed partial class DeviceJsonContext : JsonSerializerContext;

/// <summary>Serialises and parses device API JSON with the source-generated context.</summary>
public static class DeviceJson
{
    // Like JSON.stringify: only what JSON requires is escaped (quotes, backslash, control chars).
    private static readonly DeviceJsonContext Context = new(new JsonSerializerOptions(DeviceJsonContext.Default.Options)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = null,
    });

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Info<T>());

    /// <exception cref="JsonException">The text is not JSON of this shape.</exception>
    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize(json, Info<T>()) ?? throw new JsonException($"null {typeof(T).Name}");

    /// <summary>Parses the exact payload text of a verified <c>state</c> / <c>poll_result</c> envelope.</summary>
    public static StateResult ParseStateResult(string payload) => Deserialize<StateResultDto>(payload).ToModel();

    private static JsonTypeInfo<T> Info<T>() =>
        (JsonTypeInfo<T>?)Context.GetTypeInfo(typeof(T))
        ?? throw new InvalidOperationException($"{typeof(T).Name} is not in DeviceJsonContext");
}

/// <summary>ISO 8601 as JavaScript's <c>toISOString()</c> writes it: UTC with milliseconds and <c>Z</c>.</summary>
public sealed class IsoDateConverter : JsonConverter<DateTimeOffset>
{
    public const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("expected an ISO date string");
        return DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : throw new JsonException("not an ISO date");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture));
}

public sealed class NullableIsoDateConverter : JsonConverter<DateTimeOffset?>
{
    private static readonly IsoDateConverter Inner = new();

    public override bool HandleNull => true;

    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? null : Inner.Read(ref reader, typeof(DateTimeOffset), options);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is { } v) Inner.Write(writer, v, options);
        else writer.WriteNullValue();
    }
}
