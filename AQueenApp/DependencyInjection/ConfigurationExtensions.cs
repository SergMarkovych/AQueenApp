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
        // Turning it on without the run-code isolation attestation also crashes startup.
        services.AddOptions<GovernanceLaneOptions>()
            .Bind(configuration.GetSection(GovernanceLaneOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                options => GovernanceLaneOptions.Validate(options) is null,
                $"{GovernanceLaneOptions.SectionName}:{nameof(GovernanceLaneOptions.LightLaneEnabled)}=true requires "
                + $"{GovernanceLaneOptions.SectionName}:{nameof(GovernanceLaneOptions.RunCodeIsolationAttested)}=true: run_tests code runs as "
                + "the host OS user and can read AQUEEN_LEDGER_HMAC_KEY, predict the keyed audit sample and forge audit records. "
                + "Isolate run code (a separate OS user or a container) first; see docs/adr/0023-risk-tiered-governance-lanes.md, "
                + "\"Enablement prerequisite\".")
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

        // AB#838: how old a run still Pending at boot may be and still be re-enqueued. A
        // misspelled key would silently fall back to the default, so it crashes startup.
        services.AddOptions<RunResumptionOptions>()
            .Bind(configuration.GetSection(RunResumptionOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(
                options => RunResumptionOptions.Validate(options) is null,
                $"{RunResumptionOptions.SectionName}:{nameof(RunResumptionOptions.PendingRequeueWindow)} must be between 0 and {RunResumptionOptions.MaxPendingRequeueWindow.TotalDays} days.")
            .ValidateOnStart();

        // AB#818: what an aqueen-fixture.json may copy and run. Same fail-loud shape
        // rules as RunWorkspace; empty HoldoutRoots refuses fixture reference tests.
        ValidateReferenceTestsShape(configuration);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ReferenceTestsOptions>, ReferenceTestsOptionsValidator>());
        services.AddOptions<ReferenceTestsOptions>()
            .Bind(configuration.GetSection(ReferenceTestsOptions.SectionName), binder => binder.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();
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
