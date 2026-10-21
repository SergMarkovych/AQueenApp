namespace AQueen.Types.Configurations
{
    // ADR-0023 Phase 2: the Light-lane switch. Default OFF is load-bearing: with it off
    // every governed run executes the Full lane and is byte-identical to Phase 1, whatever
    // lane the risk policy resolves. On, a run whose effective risk is Low skips the LLM
    // judgment layers (L2 judge, SemanticGrader, Gate-1) and keeps every deterministic gate.
    public class GovernanceLaneOptions
    {
        public const string SectionName = "GovernanceLanes";

        public bool LightLaneEnabled { get; set; }
    }
}
