using System.Text.Json;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Runtime;

// Per-ActionKind handler. The dispatcher resolves a handler by Kind and
// invokes ExecuteAsync only after all four sandbox checks pass.
public interface IActionHandler
{
    ActionKind Kind { get; }

    Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct);
}

// Handlers report success + structured output, or failure + error string.
// The dispatcher wraps this in an ActionResult with duration.
public sealed record HandlerResult(
    bool Ok,
    JsonElement Output,
    string? Error);
