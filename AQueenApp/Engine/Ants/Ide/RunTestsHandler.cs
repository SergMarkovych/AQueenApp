using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Ants.Ide;

// run_tests handler. The command is determined by the contract's CommandBound
// (e.g. "dotnet test") — input is ignored beyond the empty {} validated by
// the SchemaValidator. The command runs through the process launcher (no shell, host
// secrets scrubbed, the whole process tree in a kill-on-close job; AB#845), bounded by
// the criterion-run cap (ContractBudgets:CriterionRunTimeoutMinutes, AB#843): a run that
// hits it reports exitCode -1 and timedOut.
public sealed class RunTestsHandler : IActionHandler
{
    private readonly IProcessLauncher _launcher;
    private readonly TimeSpan _timeout;

    public RunTestsHandler()
        : this(ProcessLauncher.Shared, Options.Create(new ContractBudgetOptions()))
    {
    }

    public RunTestsHandler(IProcessLauncher launcher, IOptions<ContractBudgetOptions> budgets)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
        _timeout = (budgets?.Value ?? new ContractBudgetOptions()).CriterionRunTimeout;
    }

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

        var result = await _launcher
            .RunAsync(ProcessLaunch.ForCommand(commandBound.Command, contract.Environment.WorkingDir, _timeout), ct)
            .ConfigureAwait(false);

        var output = new JsonObject
        {
            ["command"] = commandBound.Command,
            ["exitCode"] = result.ExitCode,
            ["stdout"] = result.Stdout,
            ["stderr"] = result.Stderr,
        };
        if (result.TimedOut)
        {
            output["timedOut"] = true;
        }

        return new HandlerResult(
            Ok: true,   // The handler ran. Pass/fail of the *tests* is in exitCode.
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
    }
}
