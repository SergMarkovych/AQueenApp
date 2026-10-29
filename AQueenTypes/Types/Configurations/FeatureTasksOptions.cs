using AQueen.Types.Enums;

namespace AQueen.Types.Configurations
{
    // ADR-0025: the "Add a feature" switch. Default OFF is load-bearing: with it off every run is
    // a "Fix a bug" run, the run-start API refuses add-feature, and the agent and Gate-1 prompts
    // are byte-identical to before task kinds existed (the kill switch, ADR-0025 D8).
    public class FeatureTasksOptions
    {
        public const string SectionName = "FeatureTasks";

        public bool Enabled { get; set; }

        // Null when the host may start with these values, else why it may not. ADR-0025 D8: the
        // flag is valid only with ContractCompiler:Mode=Live.
        public static string Validate(FeatureTasksOptions options, ContractCompilerMode compilerMode)
        {
            ArgumentNullException.ThrowIfNull(options);
            return options.Enabled && compilerMode != ContractCompilerMode.Live
                ? $"{SectionName}:{nameof(Enabled)}=true requires {ContractCompilerOptions.SectionName}:{nameof(ContractCompilerOptions.Mode)}=Live; "
                    + $"got {compilerMode}. Set the compiler to Live, or turn feature tasks off; see docs/adr/0025-feature-building-tasks.md, D8."
                : null;
        }
    }
}
