using System.Text.Json;
using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

public sealed record ActionDescriptor(
    ActionKind Kind,
    JsonElement Schema,
    IReadOnlyList<BoundSpec> Bounded,
    ToolClass ToolClass = ToolClass.Write);
