using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.Types.Configurations
{
    // Config for the intent -> Task Contract compiler (AB#531, ADR-0022). MaxAttempts
    // caps the repair-class regenerate loop. An empty GovernanceWeakeningPhrases,
    // Deliverables, VagueOutcomeWords, FillerWords or AlwaysPassCommands falls back to the defaults, so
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

        public static IReadOnlyList<string> DefaultAlwaysPassCommands { get; } =
        [
            "true", ":", "/bin/true", "echo", "rem", "cd .", "exit 0", "exit /b 0", "cmd /c exit 0", "cmd /c exit /b 0",
            "cmd /c echo", "cmd /c rem", "pwsh -c exit 0", "pwsh -command exit 0", "powershell -c exit 0", "powershell -command exit 0",
            "write-host", "write-output",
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

        public string[] AlwaysPassCommands { get; set; } = [];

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
    }
}
