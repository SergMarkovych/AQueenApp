namespace AQueen.Types.Ledger;

// ADR-0022 §1 / Phase 4: the intent compiler's step-0 ledger events. They share the run's one
// hash chain with the Ant's steps, so any reader that counts or summarizes steps must skip
// them; IsControlPlane is the marker they filter on. ChosenAction.Kind is AskOwner, the
// enum's only control-plane member; the event name is ObservedState.SchemaRef.
public static class ControlPlaneLedger
{
    public const string CompilerActorId = "control-plane/contract-compiler";

    public const int StepNumber = 0;

    public const string ContractCompiled = "contract.compiled";

    public const string ClarifyRequested = "contract.clarify_requested";

    public const string ContractRefused = "contract.refused";

    public const string ClarifyAnswered = "contract.clarify_answered";

    // AB#849: the Ant's step-0 run-start captures are journaled; from here on the run edits its
    // tree. Written once per run, before any step-1 activity, carrying the journal head.
    public const string RunActorId = "control-plane/run";

    public const string RunStarted = "run.started";

    // ADR-0025 D1 (AB#875): the proof of an "Add a feature" run (FeatureProofRecord), one per
    // grading, written by RunActorId.
    public const string FeatureProof = "feature.proof";

    private const string ActorPrefix = "control-plane/";

    public static bool IsControlPlane(ExecutionLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.StepNumber == StepNumber
            && entry.ActorId is not null
            && entry.ActorId.StartsWith(ActorPrefix, StringComparison.Ordinal);
    }

    public static IReadOnlyList<ExecutionLedgerEntry> ExecutionSteps(IEnumerable<ExecutionLedgerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return [.. entries.Where(e => !IsControlPlane(e))];
    }
}
