using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 4 (Mode=Live): the compiler is authoritative for a governed run. Returns the
// compiled contract the run executes, or ends the run by throwing: ContractRefusedException
// for a refusal (Failed), ClarifyTimedOutException for an unanswered clarify (Stopped). There
// is no Planner fallback: a fault or timeout is a refusal, never a contract.
// replayOnly (ContractCompiler:Mode=Off, the kill switch): only verified journaled compile
// records may be used; anything that would compile or ask the owner afresh is refused.
public interface IContractCompilerLive
{
    Task<ExecutionContract> CompileAsync(
        Ulid runId,
        string goal,
        string workingDir,
        DomainContext domain,
        bool replayOnly,
        CancellationToken ct);
}
