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

        // ADR-0023 "Enablement prerequisite": the operator attests that run code (run_tests and
        // anything it spawns) runs isolated from the host, as a separate OS user or in a
        // container. Same-user run code can read the ledger HMAC key, predict the keyed audit
        // sample and forge audit records, so the Light lane may not be enabled without it.
        public bool RunCodeIsolationAttested { get; set; }

        public static string Validate(GovernanceLaneOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return options.LightLaneEnabled && !options.RunCodeIsolationAttested
                ? $"{SectionName}:{nameof(LightLaneEnabled)}=true requires {SectionName}:{nameof(RunCodeIsolationAttested)}=true. "
                    + "run_tests code runs as the host OS user and can read the AQUEEN_LEDGER_HMAC_KEY secret, predict the keyed "
                    + "Light-lane audit sample and forge audit records. Isolate run code (a separate OS user or a container) "
                    + "before enabling the Light lane; see docs/adr/0023-risk-tiered-governance-lanes.md, \"Enablement prerequisite\"."
                : null;
        }
    }
}
