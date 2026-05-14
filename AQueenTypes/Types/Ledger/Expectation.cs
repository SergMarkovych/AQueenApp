using System.Text.Json;

namespace AQueen.Types.Ledger;

public sealed record Expectation(
    string Description,
    JsonElement Predicted);
