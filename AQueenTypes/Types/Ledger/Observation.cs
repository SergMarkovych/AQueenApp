using System.Text.Json;

namespace AQueen.Types.Ledger;

public sealed record Observation(
    string SchemaRef,
    JsonElement Payload);
