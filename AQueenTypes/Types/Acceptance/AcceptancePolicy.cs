namespace AQueen.Types.Acceptance;

// Governance-controlled acceptance policy (ADR-0015). The L2 threshold, sample
// rate, and ensemble aggregation are config, changed only through the Human Gate.
// The LLM judge never sees these values — it only proposes a score; deterministic
// code compares score >= L2Threshold. Version is stamped into every emitted
// AcceptanceDecision (decidedBy.policyVersion) so any 'accepted' is re-derivable
// from (floor inputs, recorded score, policyVersion). Bound from configuration
// section "AcceptancePolicy".
public sealed record AcceptancePolicy
{
    public const string SectionName = "AcceptancePolicy";

    public double L2Threshold { get; set; } = 0.8;

    public double SampleRate { get; set; }

    public bool EnsembleForHighStakes { get; set; } = true;

    // AB#750: number of independent L2 judge invocations for a high-stakes task
    // when EnsembleForHighStakes is set. Each call yields one JudgeScore; code
    // aggregates them (Aggregate) into the single score compared to L2Threshold.
    public int EnsembleSize { get; set; } = 3;

    public AggregateMethod Aggregate { get; set; } = AggregateMethod.Min;

    public string Version { get; set; } = "acc-policy-1.0";
}
