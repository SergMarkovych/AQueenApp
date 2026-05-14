using System.Text.Json;

namespace AQueen.Types.Contracts;

public sealed record ForbiddenAction(
    string Rule,
    JsonElement Pattern);
