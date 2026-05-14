using System.Text.Json;
using AQueen.Types.Enums;

namespace AQueen.Types.Ledger;

// Spec calls this "Action" (docs/03-execution-truth.md §4.1). Renamed in C# to avoid
// ambiguity with System.Action (delegate type pulled in via ImplicitUsings). The JSON
// field name where this appears (e.g. ledger entry "chosenAction") is unaffected.
public sealed record AgentAction(
    ActionKind Kind,
    JsonElement Input);

public sealed record RejectedAction(
    ActionKind Kind,
    JsonElement Input,
    string Reason);
