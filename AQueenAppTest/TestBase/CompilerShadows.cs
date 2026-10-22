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

    // ADR-0022 Phase 4: for Queens built with Mode Off or Shadow, which never compile live. A
    // call means the Queen took the Live branch it was not configured for, so it fails loud.
    internal sealed class NoLiveCompiler : IContractCompilerLive
    {
        public static NoLiveCompiler Instance { get; } = new();

        public Task<ExecutionContract> CompileAsync(Ulid runId, string goal, string workingDir, DomainContext domain, CancellationToken ct)
            => throw new InvalidOperationException("this Queen is not configured for ContractCompiler:Mode=Live");
    }
}
