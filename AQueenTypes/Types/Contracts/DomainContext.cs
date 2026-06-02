using System.Text.Json;

namespace AQueen.Types.Contracts;

public sealed record DomainContext(string DomainId, JsonElement Payload);
