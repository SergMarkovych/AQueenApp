using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// The v1 Execution Ant. Implements the runtime loop in docs/03-runtime-adaptive-execution.md §11
// against the IDE allowed-action surface (read_file / edit_file / run_tests).
// Real implementation lands in Phase 3.
public sealed class IdeAnt : IExecutionAnt
{
    private readonly IModelGateway _gateway;
    private readonly IActionDispatcher _dispatcher;

    public IdeAnt(IModelGateway gateway, IActionDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _gateway = gateway;
        _dispatcher = dispatcher;
    }

    public Task<Outcome> RunAsync(ExecutionContract contract, CancellationToken ct)
        => throw new NotImplementedException(
            "IdeAnt.RunAsync lands in Phase 3. Runs the observe-decide-act-verify "
            + "loop against the IDE allowed-action surface; writes ledger.jsonl.");
}
