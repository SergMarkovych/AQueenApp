using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace AQueen.Types.Time;

// ISO 8601 duration (e.g. "PT5M"). Wraps TimeSpan with XmlConvert for parsing/formatting.
[JsonConverter(typeof(DurationJsonConverter))]
public readonly record struct Duration(TimeSpan Value)
{
    public override string ToString() => XmlConvert.ToString(Value);

    public static Duration Parse(string iso8601) => new(XmlConvert.ToTimeSpan(iso8601));
}

public sealed class DurationJsonConverter : JsonConverter<Duration>
{
    public override Duration Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString() ?? throw new JsonException("Duration cannot be null.");
        return Duration.Parse(s);
    }

    public override void Write(Utf8JsonWriter writer, Duration value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}
