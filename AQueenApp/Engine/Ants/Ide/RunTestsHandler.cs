using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// run_tests handler. The command is determined by the contract's CommandBound
// (e.g. "dotnet test") — input is ignored beyond the empty {} validated by
// the SchemaValidator. Subprocess spawning (no shell, key scrubbed) is
// delegated to ProcessRunner, shared with the success-criteria verifier.
public sealed class RunTestsHandler : IActionHandler
{
    public ActionKind Kind => ActionKind.RunTests;

    public async Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        // Pull the exact command from the contract's run_tests bound.
        var descriptor = contract.AllowedActions.First(a => a.Kind == ActionKind.RunTests);
        var commandBound = descriptor.Bounded.OfType<CommandBound>().FirstOrDefault()
            ?? throw new InvalidOperationException("run_tests has no CommandBound; contract is malformed.");

        var result = await ProcessRunner
            .RunAsync(commandBound.Command, contract.Environment.WorkingDir, ct)
            .ConfigureAwait(false);

        var output = new JsonObject
        {
            ["command"] = commandBound.Command,
            ["exitCode"] = result.ExitCode,
            ["stdout"] = result.Stdout,
            ["stderr"] = result.Stderr,
        };

        return new HandlerResult(
            Ok: true,   // The handler ran. Pass/fail of the *tests* is in exitCode.
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
    }
}
