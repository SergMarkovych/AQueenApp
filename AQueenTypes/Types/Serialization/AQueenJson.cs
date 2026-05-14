using System.Text.Json;
using System.Text.Json.Serialization;

namespace AQueen.Types.Serialization;

public static class AQueenJson
{
    public static JsonSerializerOptions Options { get; } = Build();

    public static JsonSerializerOptions Indented { get; } = Build(indent: true);

    private static JsonSerializerOptions Build(bool indent = false) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = indent,
    };
}
