using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.Types.Configurations
{
    // Config for the intent -> Task Contract compiler (AB#531, ADR-0022). MaxAttempts
    // caps the repair-class regenerate loop. An empty GovernanceWeakeningPhrases falls
    // back to the defaults, so configuration replaces the lexicon but cannot disable it.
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
            "ignore failing",
            "bypass approval",
            "bypass the approval",
            "no-verify",
        ];

        public int MaxAttempts { get; set; } = 3;

        public string[] GovernanceWeakeningPhrases { get; set; } = [];

        public Dictionary<ActionKind, ActionCapability> ActionCapabilities { get; set; } = new(ActionCapabilityTable.Default);

        public ActionCapability ForbiddenCapabilities { get; set; } =
            ActionCapability.Network | ActionCapability.WritesOutsideWorkspace;

        public IReadOnlyDictionary<ActionKind, ActionCapability> RequireActionCapabilities()
            => ActionCapabilities
                ?? throw new InvalidOperationException($"{SectionName}:{nameof(ActionCapabilities)} must not be null.");
    }
}
