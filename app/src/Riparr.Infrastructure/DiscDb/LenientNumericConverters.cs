using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Riparr.Infrastructure.DiscDb;

// DiscDB's GraphQL returns some numeric fields (e.g. a title's season/episode) as strings - often an
// empty string when absent - rather than JSON numbers. These converters accept number, string, or
// null so deserialization doesn't blow up the whole release on a stringly-typed field.

internal sealed class LenientNullableIntConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.Number => reader.GetInt32(),
            JsonTokenType.String => ParseString(reader.GetString()),
            _ => null,
        };

    private static int? ParseString(string? s) =>
        !string.IsNullOrWhiteSpace(s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteNumberValue(value.Value);
        else writer.WriteNullValue();
    }
}

internal sealed class LenientNullableLongConverter : JsonConverter<long?>
{
    public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.Number => reader.GetInt64(),
            JsonTokenType.String => ParseString(reader.GetString()),
            _ => null,
        };

    private static long? ParseString(string? s) =>
        !string.IsNullOrWhiteSpace(s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteNumberValue(value.Value);
        else writer.WriteNullValue();
    }
}
