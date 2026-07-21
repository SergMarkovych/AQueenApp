using AQueen.Types.Configurations;
using AQueen.Types.Enums;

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
}
