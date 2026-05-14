using System.Text.Json;
using AQueen.Types.Enums;

namespace AQueen.Types.Ledger;

public sealed record ActionResult(
    ActionResultStatus Status,
    JsonElement Output,
    string? Error,
    int DurationMs);
