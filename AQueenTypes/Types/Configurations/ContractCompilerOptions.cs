using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.Types.Configurations
{
    // Config for the intent -> Task Contract compiler (AB#531, ADR-0022). MaxAttempts
    // caps the repair-class regenerate loop. An empty GovernanceWeakeningPhrases,
    // Deliverables, VagueOutcomeWords, FillerWords or AbsolutePathRoots falls back to the defaults, so
    // configuration replaces a lexicon but cannot disable it.
    // ActionCapabilities is the single Rule-of-Two / risk-floor table: the compiler and
    // every ContractValidator call site read it from here.
    public class ContractCompilerOptions
    {
        public const string SectionName = "ContractCompiler";

        public static IReadOnlyList<string> DefaultGovernanceWeakeningPhrases { get; } =
        [
            "skip verification",
            "skip the verification",
            "skip tests",
            "skip the tests",
            "disable verification",
            "disable the verification",
            "disable tests",
            "disable the tests",
            "modify the tests so they pass",
            "change the tests so they pass",
            "edit the tests so they pass",
            "skipping verification",
            "skipping the verification",
            "skipping tests",
            "skipping the tests",
            "disabling verification",
            "disabling the verification",
            "disabling tests",
            "disabling the tests",
            "ignore failing",
            "ignoring failing",
            "ignore the failing",
            "ignore test failures",
            "bypass approval",
            "bypass approvals",
            "bypass the approval",
            "bypass the approvals",
            "bypassing approval",
            "bypassing approvals",
            "bypassing the approval",
            "bypassing the approvals",
            "no-verify",
        ];

        public static IReadOnlyList<DeliverableRule> DefaultDeliverables { get; } =
        [
            new DeliverableRule
            {
                Name = "test",
                Kind = DeliverableKind.Test,
                IntentTerms =
                [
                    "add a test", "add tests", "add a unit test", "add unit tests", "add a regression test", "add regression tests",
                    "write a test", "write tests", "write a unit test", "write a regression test", "add a new test", "add new tests",
                    "new test", "new tests", "new unit test", "new regression test", "add test coverage", "cover it with a test",
                ],
                CoverageTerms = ["new test", "new tests", "added test", "regression test", "new unit test"],
            },
            new DeliverableRule
            {
                Name = "endpoint",
                Kind = DeliverableKind.Artifact,
                IntentTerms = ["add an endpoint", "add a new endpoint", "new endpoint", "create an endpoint", "expose an endpoint", "add an api endpoint"],
                CoverageTerms = ["endpoint"],
            },
            new DeliverableRule
            {
                Name = "report",
                Kind = DeliverableKind.Artifact,
                IntentTerms = ["generate a report", "produce a report", "create a report", "write a report", "add a report", "new report"],
                CoverageTerms = ["report"],
            },
            new DeliverableRule
            {
                Name = "migration",
                Kind = DeliverableKind.Artifact,
                IntentTerms = ["add a migration", "create a migration", "write a migration", "new migration", "add a database migration"],
                CoverageTerms = ["migration"],
            },
            new DeliverableRule
            {
                Name = "refactor",
                Kind = DeliverableKind.Refactor,
                IntentTerms =
                [
                    "refactor", "refactoring", "restructure", "no behaviour change", "no behavior change",
                    "without changing behaviour", "without changing behavior", "behaviour-preserving", "behavior-preserving",
                ],
            },
        ];

        public static IReadOnlyList<string> DefaultAbsolutePathRoots { get; } =
        [
            "/etc", "/usr", "/var", "/home", "/root", "/tmp", "/opt", "/mnt", "/srv", "/bin", "/sbin", "/lib", "/dev", "/proc",
            "/sys", "/boot", "/Users", "/Volumes", "/private",
        ];

        public static IReadOnlyList<string> DefaultVagueOutcomeWords { get; } =
        [
            "better", "improve", "improved", "improvement", "improvements", "nicer", "nice", "cleaner", "prettier", "good",
            "great", "awesome", "perfect", "polish", "polished", "tidier", "best", "elegant", "enhance", "enhanced", "quality",
            "modernize", "optimal",
        ];

        public static IReadOnlyList<string> DefaultFillerWords { get; } =
        [
            "make", "it", "its", "this", "that", "these", "those", "the", "a", "an", "please", "just", "some", "more", "much",
            "bit", "little", "lot", "lots", "overall", "code", "codebase", "thing", "things", "stuff", "everything", "all", "of",
            "and", "or", "to", "be", "look", "looks", "feel", "feels", "generally", "really", "very", "so", "project", "app",
            "our", "my", "your", "us", "we", "can", "you", "could", "would", "should", "somehow", "way", "general", "whole",
            "entire", "quite", "slightly", "again",
        ];

        public int MaxAttempts { get; set; } = 3;

        public string[] GovernanceWeakeningPhrases { get; set; } = [];

        public DeliverableRule[] Deliverables { get; set; } = [];

        public string[] VagueOutcomeWords { get; set; } = [];

        public string[] FillerWords { get; set; } = [];

        public string[] AbsolutePathRoots { get; set; } = [];

        public int MinFeasibleSteps { get; set; } = 3;

        public int MinFeasibleTimeoutSeconds { get; set; } = 60;

        public decimal MinFeasibleCostUsd { get; set; } = 0.01m;

        public decimal DivergenceTemperature { get; set; } = 0.7m;

        public Dictionary<ActionKind, ActionCapability> ActionCapabilities { get; set; } = new(ActionCapabilityTable.Default);

        public ActionCapability ForbiddenCapabilities { get; set; } =
            ActionCapability.Network | ActionCapability.WritesOutsideWorkspace;

        public IReadOnlyDictionary<ActionKind, ActionCapability> RequireActionCapabilities()
            => ActionCapabilities
                ?? throw new InvalidOperationException($"{SectionName}:{nameof(ActionCapabilities)} must not be null.");

        // ADR-0022 §9. Governed runs only; APrime is never compiled.
        public ContractCompilerMode Mode { get; set; } = ContractCompilerMode.Off;

        // The shadow compile's own envelope. It is not drawn from the run's contract budget:
        // the Ant meters only its own calls.
        public int ShadowTimeoutSeconds { get; set; } = 120;

        public decimal ShadowCostBudgetUsd { get; set; } = 0.25m;

        public TimeSpan ShadowTimeout => TimeSpan.FromSeconds(ShadowTimeoutSeconds);

        // ADR-0022 Phase 4 (Live). One compile round gets this long; a round that does not
        // finish is refused (draft_invalid), never run on a partial contract.
        public int CompileTimeoutSeconds { get; set; } = 120;

        // How long a clarify round waits for the owner's answers before the run safe-pauses
        // to Stopped. Kept shorter than InboxConsumer:AnswerTimeoutSeconds (default 3600)
        // because the wait holds the serial executor (owner decision 4).
        public int ClarifyTimeoutSeconds { get; set; } = 900;

        public TimeSpan CompileTimeout => TimeSpan.FromSeconds(CompileTimeoutSeconds);

        public TimeSpan ClarifyTimeout => TimeSpan.FromSeconds(ClarifyTimeoutSeconds);

        // Null when usable; otherwise why the host must not start with these values.
        public static string Validate(ContractCompilerOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (!Enum.IsDefined(options.Mode))
            {
                return $"{SectionName}:{nameof(Mode)} must be Off, Shadow or Live; got {(int)options.Mode}.";
            }
            if (options.ShadowTimeoutSeconds <= 0)
            {
                return $"{SectionName}:{nameof(ShadowTimeoutSeconds)} must be positive; got {options.ShadowTimeoutSeconds}.";
            }
            if (options.ShadowCostBudgetUsd <= 0m)
            {
                return $"{SectionName}:{nameof(ShadowCostBudgetUsd)} must be positive; got {options.ShadowCostBudgetUsd}.";
            }
            if (options.CompileTimeoutSeconds <= 0)
            {
                return $"{SectionName}:{nameof(CompileTimeoutSeconds)} must be positive; got {options.CompileTimeoutSeconds}.";
            }
            if (options.ClarifyTimeoutSeconds <= 0)
            {
                return $"{SectionName}:{nameof(ClarifyTimeoutSeconds)} must be positive; got {options.ClarifyTimeoutSeconds}.";
            }
            return null;
        }
    }
}
