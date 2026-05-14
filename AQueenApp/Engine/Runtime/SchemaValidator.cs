using System.Text.Json;

namespace AQueen.App.Engine.Runtime;

// Tiny JSON Schema validator. v1 only needs object/required/properties.type
// to cover the three IDE-Ant action schemas. Replace with JsonSchema.Net when
// a real demo needs anyOf / oneOf / pattern / format.
internal static class SchemaValidator
{
    public static bool TryValidate(JsonElement input, JsonElement schema, out string? error)
    {
        error = null;

        if (schema.ValueKind != JsonValueKind.Object)
        {
            return true; // No schema constraint we understand; accept.
        }

        // type
        if (schema.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
        {
            var typeName = typeProp.GetString();
            if (!MatchesType(input, typeName))
            {
                error = $"input value-kind {input.ValueKind} does not match schema type '{typeName}'";
                return false;
            }
        }

        // required[]
        if (input.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("required", out var requiredProp)
            && requiredProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var nameElement in requiredProp.EnumerateArray())
            {
                var name = nameElement.GetString();
                if (name is null)
                {
                    continue;
                }

                if (!input.TryGetProperty(name, out _))
                {
                    error = $"missing required property '{name}'";
                    return false;
                }
            }
        }

        // properties.<name>.type
        if (input.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("properties", out var propsProp)
            && propsProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in propsProp.EnumerateObject())
            {
                if (!input.TryGetProperty(prop.Name, out var value))
                {
                    continue;
                }

                if (prop.Value.TryGetProperty("type", out var pType)
                    && pType.ValueKind == JsonValueKind.String
                    && !MatchesType(value, pType.GetString()))
                {
                    error = $"property '{prop.Name}' value-kind {value.ValueKind} does not match schema type '{pType.GetString()}'";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool MatchesType(JsonElement element, string? type) => type switch
    {
        "object"  => element.ValueKind == JsonValueKind.Object,
        "array"   => element.ValueKind == JsonValueKind.Array,
        "string"  => element.ValueKind == JsonValueKind.String,
        "integer" => element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _),
        "number"  => element.ValueKind == JsonValueKind.Number,
        "boolean" => element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False,
        "null"    => element.ValueKind == JsonValueKind.Null,
        _         => true, // unknown type; accept (v1 won't encounter unknown types).
    };
}
