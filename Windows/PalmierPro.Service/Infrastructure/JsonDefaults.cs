using System.Text.Json;
using System.Text.Json.Serialization;

namespace PalmierPro.Windows.Infrastructure;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static JsonElement EmptyObject => JsonSerializer.SerializeToElement(new { }, Options);
}
