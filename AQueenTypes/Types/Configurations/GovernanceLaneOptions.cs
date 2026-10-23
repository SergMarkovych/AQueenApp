using AQueen.Types.Enums;

namespace AQueen.Types.Configurations
{
    // ADR-0023 Phase 2: the Light-lane switch. Default OFF is load-bearing: with it off
    // every governed run executes the Full lane and is byte-identical to Phase 1, whatever
    // lane the risk policy resolves. On, a run whose effective risk is Low skips the LLM
    // judgment layers (L2 judge, SemanticGrader, Gate-1) and keeps every deterministic gate.
    public class GovernanceLaneOptions
    {
        public const string SectionName = "GovernanceLanes";

        // The host environment the bench-only override is allowed in.
        public const string BenchEnvironmentName = "Development";

        public bool LightLaneEnabled { get; set; }

        // ADR-0023 "Enablement prerequisite": the operator attests that run code (run_tests and
        // anything it spawns) runs isolated from the host, as a separate OS user or in a
        // container. Same-user run code can read the ledger HMAC key, predict the keyed audit
        // sample and forge audit records, so the Light lane may not be enabled without it.
        public bool RunCodeIsolationAttested { get; set; }

        // AB#715 Phase 3 (owner decision 2026-10-23): lets the bench enable the Light lane
        // before run code is isolated (AB#845). Development host only; every governed run
        // under it is stamped non-isolated so its results cannot pass for isolated ones.
        public bool BenchNonIsolatedOverride { get; set; }

        // Null when the configuration may start in that host environment, else why it may not.
        public static string Validate(GovernanceLaneOptions options, string environmentName)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.BenchNonIsolatedOverride)
            {
                if (!string.Equals(environmentName, BenchEnvironmentName, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{SectionName}:{nameof(BenchNonIsolatedOverride)}=true is a bench-only override and is allowed only when the "
                        + $"host environment is {BenchEnvironmentName}; this host's environment is '{environmentName ?? "unknown"}'. "
                        + $"Remove the override, or isolate run code (AB#845) and set {SectionName}:{nameof(RunCodeIsolationAttested)}=true; "
                        + "see docs/adr/0023-risk-tiered-governance-lanes.md, \"Enablement prerequisite\".";
                }

                return options.RunCodeIsolationAttested
                    ? $"{SectionName}:{nameof(BenchNonIsolatedOverride)}=true contradicts {SectionName}:{nameof(RunCodeIsolationAttested)}=true: "
                        + "the override stamps every run non-isolated. Set one or the other."
                    : null;
            }

            return options.LightLaneEnabled && !options.RunCodeIsolationAttested
                ? $"{SectionName}:{nameof(LightLaneEnabled)}=true requires {SectionName}:{nameof(RunCodeIsolationAttested)}=true. "
                    + "run_tests code runs as the host OS user and can read the AQUEEN_LEDGER_HMAC_KEY secret, predict the keyed "
                    + "Light-lane audit sample and forge audit records. Isolate run code (a separate OS user or a container) "
                    + "before enabling the Light lane; see docs/adr/0023-risk-tiered-governance-lanes.md, \"Enablement prerequisite\". "
                    + $"For a {BenchEnvironmentName} bench only, {SectionName}:{nameof(BenchNonIsolatedOverride)}=true runs it non-isolated."
                : null;
        }

        // The isolation stamp of a governed run executed under these options: NonIsolated under
        // the bench override, else null (no claim recorded).
        public static RunIsolation? IsolationStamp(GovernanceLaneOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return options.BenchNonIsolatedOverride ? RunIsolation.NonIsolated : null;
        }
    }
}
