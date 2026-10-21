using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.Tests.TestBase
{
    // ADR-0022 Phase 3: for Queens built with the default ContractCompiler:Mode (Off), which
    // never call the shadow.
    internal sealed class NoCompilerShadow : IContractCompilerShadow
    {
        public static NoCompilerShadow Instance { get; } = new();

        public Task ObserveAsync(Ulid runId, string goal, string workingDir, DomainContext domain, ExecutionContract planContract, CancellationToken ct)
            => Task.CompletedTask;
    }
}
