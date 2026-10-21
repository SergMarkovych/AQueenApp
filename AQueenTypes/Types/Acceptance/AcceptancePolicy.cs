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

    // ADR-0023 D5 (owner decision 4): the fraction of accepted Light-lane runs that get the
    // full L2 judge post-hoc, off the run's critical path. Read only for Light-lane runs, so
    // with the Light lane switched off it has no effect. Clamped to [0, 1] where read.
    public double SampleRate { get; set; } = 0.2;

    public bool EnsembleForHighStakes { get; set; } = true;

    // AB#750: number of independent L2 judge invocations for a high-stakes task
    // when EnsembleForHighStakes is set. Each call yields one JudgeScore; code
    // aggregates them (Aggregate) into the single score compared to L2Threshold.
    public int EnsembleSize { get; set; } = 3;

    public AggregateMethod Aggregate { get; set; } = AggregateMethod.Min;

    // AB#783: how many machine-checkable criteria to withhold from the producer per
    // run (HoldoutSelector). 0 = disabled, which is the DEFAULT and the pre-AB#783
    // behaviour: no criterion is withheld and AB#749's anti reward-hacking property is
    // not in effect. Left off deliberately - AcceptancePolicy is changed only through
    // the Human Gate, and switching this on changes what every producer prompt contains,
    // so it is a governance decision rather than a code default. The setting is not
    // silent either way: GateL2.HoldoutApplied records per run whether anything was
    // actually withheld, so an inert policy is visible in the acceptance record.
    public int HoldoutCount { get; set; }

    public string Version { get; set; } = "acc-policy-1.0";
}
