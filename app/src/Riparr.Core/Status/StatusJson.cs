using System.Text.Json;
using System.Text.Json.Serialization;

namespace Riparr.Core.Status;

/// <summary>JSON shape of the status API: camelCase fields, snake_case enum values (<c>no_disc</c>, <c>scan_failed</c>).</summary>
public static class StatusJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
