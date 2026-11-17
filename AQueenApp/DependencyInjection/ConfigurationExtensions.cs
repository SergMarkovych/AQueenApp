using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Repair;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace AQueen.App.DependencyInjection;

public static partial class ServicesExtensions
{
    public static void AddConfigurations(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AQueenSettings>(configuration.GetSection("AQueenSettings"));
        services.Configure<OllamaSettings>(configuration.GetSection("OllamaSettings"));
        services.Configure<LlamaCppSettings>(configuration.GetSection("LlamaCppSettings"));
        services.Configure<ClaudeCliSettings>(configuration.GetSection("ClaudeCliSettings"));
        services.Configure<ClaudeCliDelegateSettings>(configuration.GetSection("ClaudeCliDelegateSettings"));

        // A resource cap in WalledConditions would let escalation turn a capped run into
        // Success, the spec 08 §7 hole terminal re-verify no longer has; a typo would be
        // dropped by the binder. Both crash startup.
        ValidateEscalationWalledConditions(configuration);
        // AB#823: ClaudeCliDelegateSettings:Model and EscalationSettings:DelegateModel go to the
        // CLI as the value of --model; one the CLI would read as another option, or one carrying
        // whitespace, crashes startup. Blank is unset for both (the subscription default, or the
        // delegate's own model).
        ValidateDelegateModels(configuration);
        services.Configure<EscalationSettings>(configuration.GetSection("EscalationSettings"));
        services.Configure<ModelGatewayOptions>(configuration.GetSection("ModelGateway"));

        // WHY fail loud: config binding maps enums by member NAME and silently drops
        // unrecognized values. A typo like "edit_file" would leave the gate list empty,
        // turning the human-approval safety gate OFF with no error (fail-OPEN, AB#344).
        // We validate the raw strings here so a mistyped gate config crashes startup.
        ValidateApprovalActionKinds(configuration);

        services.Configure<ApprovalOptions>(configuration.GetSection(ApprovalOptions.SectionName));

        // Comms inbox consumer (AB#365). Default-OFF; the BackgroundService no-ops
        // unless InboxConsumer:Enabled is true (see InboxConsumerExtensions).
        services.Configure<InboxConsumerOptions>(configuration.GetSection(InboxConsumerOptions.SectionName));

        // Governed cross-run memory recall (AB#746). Default-OFF; the recall read
        // path returns null until Recall:Enabled is true (see MemoryRecall).
        services.Configure<RecallOptions>(configuration.GetSection(RecallOptions.SectionName));

        // ADR-0023 Phase 2: the Light-lane switch, default OFF. A misspelled key would leave
        // the lane silently off while the operator believes it is on, so it crashes startup.
        // Turning it on without the run-code isolation attestation also crashes startup, unless
        // the host was started with the bench-only --bench-non-isolated switch, which itself
        // crashes any host whose environment is not Development (AB#715 Phase 3; the validator
        // reads the environment and the switch). The switch is never configuration: run code
        // under the owner's user can set env vars, so the old config key crashes startup.
        ThrowIfBenchOverrideConfigured(configuration);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<GovernanceLaneOptions>, GovernanceLaneOptionsValidator>());
        services.AddOptions<GovernanceLaneOptions>()
            .Bind(configuration.GetSection(GovernanceLaneOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();

        // ADR-0025: the "Add a feature" switch, default OFF. A misspelled key would leave feature
        // tasks silently off, and the flag without ContractCompiler:Mode=Live is refused (D8);
        // both crash startup.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FeatureTasksOptions>, FeatureTasksOptionsValidator>());
        services.AddOptions<FeatureTasksOptions>()
            .Bind(configuration.GetSection(FeatureTasksOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();

        // AB#809: the run working-dir allowlist is a safety boundary, so a relative or
        // missing root must stop the host at boot rather than silently admit or reject
        // runs. Empty/absent leaves the guard off (WorkingDirPolicy). A wrong-shaped
        // section (a scalar instead of an indexed list, or a misspelled key) would bind
        // to an empty list and silently turn the guard off, so both crash startup too.
        ValidateRunWorkspaceShape(configuration);
        services.AddOptions<RunWorkspaceOptions>()
            .Bind(configuration.GetSection(RunWorkspaceOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                options => RunWorkspaceOptions.Validate(options) is null,
                $"{RunWorkspaceOptions.SectionName}:{nameof(RunWorkspaceOptions.AllowedWorkingRoots)}: every entry must be an absolute path to an existing directory.")
            .ValidateOnStart();

        // AB#892: where the feature proof makes each test process's fresh scratch directory. Unset
        // is the host-owned default under %LOCALAPPDATA%\AQueen; a relative root or a misspelled
        // key crashes startup.
        services.AddOptions<ProofScratchOptions>()
            .Bind(configuration.GetSection(ProofScratchOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                options => ProofScratchOptions.Validate(options) is null,
                $"{ProofScratchOptions.SectionName}:{nameof(ProofScratchOptions.Root)} must be an absolute path.")
            .ValidateOnStart();

        // AB#820: where the run records live. Unset is "runs" under the current directory, where
        // the stores always wrote; a relative root or a misspelled key crashes startup.
        services.AddOptions<RunsRootOptions>()
            .Bind(configuration.GetSection(RunsRootOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                options => RunsRootOptions.Validate(options) is null,
                $"{RunsRootOptions.SectionName}:{nameof(RunsRootOptions.Root)} must be an absolute path.")
            .ValidateOnStart();

        // AB#915: how long a preview record is kept. A misspelled key, or a retention that is not more
        // than zero or is over a year, crashes startup.
        services.AddOptions<PreviewRecordOptions>()
            .Bind(configuration.GetSection(PreviewRecordOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                options => PreviewRecordOptions.Validate(options) is null,
                $"{PreviewRecordOptions.SectionName}:{nameof(PreviewRecordOptions.Retention)} must be more than 0 and at most {PreviewRecordOptions.MaxRetention.TotalDays} days.")
            .ValidateOnStart();

        // AB#826: how many projects the listing returns. A misspelled key or a cap below 1
        // crashes startup.
        services.AddOptions<ProjectsOptions>()
            .Bind(configuration.GetSection(ProjectsOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                options => ProjectsOptions.Validate(options) is null,
                $"{ProjectsOptions.SectionName}:{nameof(ProjectsOptions.MaxListed)} must be at least 1.")
            .ValidateOnStart();

        // AB#838: how old a run still Pending at boot may be and still be re-enqueued. A
        // misspelled key would silently fall back to the default, so it crashes startup.
        // AB#882: so does a MaxResumes below 1; the validator names the bad setting.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RunResumptionOptions>, RunResumptionOptionsValidator>());
        services.AddOptions<RunResumptionOptions>()
            .Bind(configuration.GetSection(RunResumptionOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();

        // AB#818: what an aqueen-fixture.json may copy and run. Same fail-loud shape
        // rules as RunWorkspace; empty HoldoutRoots refuses fixture reference tests.
        ValidateReferenceTestsShape(configuration);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ReferenceTestsOptions>, ReferenceTestsOptionsValidator>());
        services.AddOptions<ReferenceTestsOptions>()
            .Bind(configuration.GetSection(ReferenceTestsOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();
    }

    internal static void ThrowIfBenchOverrideConfigured(IConfiguration configuration)
    {
        var key = $"{GovernanceLaneOptions.SectionName}:{GovernanceLaneOptions.RemovedBenchOverrideKey}";
        if (!configuration.GetSection(key).Exists())
        {
            return;
        }

        throw new InvalidOperationException(
            $"{key} is not a setting: configuration and environment variables can never turn the non-isolated Light-lane "
            + $"bench override on, because run code under the same OS user can set them. Remove it; a Development bench host "
            + $"is started with the {BenchNonIsolatedSwitch.Argument} command-line switch instead (AB#715, AB#845).");
    }

    internal static void ValidateRunWorkspaceShape(IConfiguration configuration)
        => ThrowIfNotList(configuration, RunWorkspaceOptions.SectionName, nameof(RunWorkspaceOptions.AllowedWorkingRoots));

    internal static void ValidateReferenceTestsShape(IConfiguration configuration)
    {
        ThrowIfNotList(configuration, ReferenceTestsOptions.SectionName, nameof(ReferenceTestsOptions.HoldoutRoots));
        ThrowIfNotList(configuration, ReferenceTestsOptions.SectionName, nameof(ReferenceTestsOptions.AllowedCommands));
    }

    private static void ThrowIfNotList(IConfiguration configuration, string sectionName, string key)
    {
        var list = configuration.GetSection(sectionName).GetSection(key);
        if (string.IsNullOrEmpty(list.Value))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Invalid {sectionName}:{key}: got a single value '{list.Value}', " +
            $"but it must be a list (env vars {sectionName}__{key}__0, __1, ...). " +
            "This safety guard must fail loud rather than silently disable.");
    }

    internal static void ValidateApprovalActionKinds(IConfiguration configuration)
    {
        var rawValues = configuration
            .GetSection(ApprovalOptions.SectionName)
            .GetSection(nameof(ApprovalOptions.RequireApprovalForActionKinds))
            .GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        var invalid = rawValues
            .Where(value => !Enum.TryParse<ActionKind>(value, ignoreCase: true, out _))
            .ToList();

        if (invalid.Count == 0)
        {
            return;
        }

        var validNames = string.Join(", ", Enum.GetNames<ActionKind>());
        throw new InvalidOperationException(
            $"Invalid {ApprovalOptions.SectionName}:{nameof(ApprovalOptions.RequireApprovalForActionKinds)} value(s): " +
            $"{string.Join(", ", invalid.Select(v => $"'{v}'"))}. " +
            $"This safety gate must fail loud rather than silently disable. Valid {nameof(ActionKind)} values: {validNames}.");
    }

    internal static readonly StopCondition[] NonEscalatableStopConditions =
    [
        StopCondition.TimeoutExceeded,
        StopCondition.TokenBudgetExceeded,
        StopCondition.CostBudgetExceeded,
    ];

    internal static void ValidateDelegateModels(IConfiguration configuration)
    {
        ThrowIfMalformedModelArgument(
            configuration, "ClaudeCliDelegateSettings", nameof(ClaudeCliDelegateSettings.Model),
            "Leave it empty to use the subscription's default model.");
        ThrowIfMalformedModelArgument(
            configuration, "EscalationSettings", nameof(EscalationSettings.DelegateModel),
            "Leave it empty to use ClaudeCliDelegateSettings:Model.");
    }

    private static void ThrowIfMalformedModelArgument(IConfiguration configuration, string sectionName, string key, string whenEmpty)
    {
        var raw = configuration.GetSection(sectionName)[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        if (!raw.StartsWith('-') && !raw.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Invalid {sectionName}:{key} '{raw}': it is passed to the claude CLI as the value of --model, "
            + $"so it must not start with '-' or contain whitespace or control characters. {whenEmpty}");
    }

    internal static void ValidateEscalationWalledConditions(IConfiguration configuration)
    {
        var rawValues = configuration
            .GetSection("EscalationSettings")
            .GetSection(nameof(EscalationSettings.WalledConditions))
            .GetChildren()
            .Select(child => child.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        var problems = new List<string>();
        foreach (var value in rawValues)
        {
            if (!Enum.TryParse<StopCondition>(value, ignoreCase: true, out var condition) || !Enum.IsDefined(condition))
            {
                problems.Add($"'{value}' is not a {nameof(StopCondition)}");
            }
            else if (Array.IndexOf(NonEscalatableStopConditions, condition) >= 0)
            {
                problems.Add($"'{value}' is a resource cap and must never be escalated");
            }
        }

        if (problems.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Invalid EscalationSettings:{nameof(EscalationSettings.WalledConditions)}: {string.Join("; ", problems)}.");
    }
}
