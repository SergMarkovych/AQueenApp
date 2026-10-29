using System.Text.Json.Serialization;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Time;

namespace AQueen.Messages
{
    // AB#822: GET /api/system/model body — which model the engine is configured to
    // call and where it runs, read from the bound gateway settings. Carries no
    // secrets: hosts are host[:port] only, never a key, userinfo, path or query.
    public class SystemModelMessage
    {
        // The ModelGateway:Provider identifier of the primary gateway: anthropic |
        // claude-cli | ollama | llamacpp. With a GatewayResilience:FallbackChain it is
        // the chain's first provider.
        public string Provider { get; set; }

        // The provider's configured default model.
        public string ModelId { get; set; }

        // The endpoint's host[:port]. Null for claude-cli (a local process).
        public string Host { get; set; }

        public ModelLocation Location { get; set; }

        // The next provider in the fallback chain. Null when no chain is configured.
        public SystemModelFallbackMessage Fallback { get; set; }

        // The last-resort claude-cli escalation delegate (AB#546).
        public SystemModelEscalationMessage Escalation { get; set; }

        // AB#839: when the host process started (UTC). A value other than the one a client
        // saw before means the server restarted in between.
        public DateTimeOffset HostStartedAt { get; set; }
    }

    public class SystemModelFallbackMessage
    {
        public string Provider { get; set; }

        public string ModelId { get; set; }

        public string Host { get; set; }

        public ModelLocation Location { get; set; }
    }

    public class SystemModelEscalationMessage
    {
        public bool Enabled { get; set; }

        // Always claude-cli: escalation delegates to the local Claude Code agent.
        public string Provider { get; set; }

        // The delegate's --model override. Null when the CLI uses the
        // subscription's default model.
        public string ModelId { get; set; }
    }

    // AB#857: GET /api/system/limits body — the limits a new run is sealed with (the
    // ContractBudgets settings and the contract defaults), so they can be shown before
    // the run starts.
    public class RunLimitsMessage
    {
        public Money CostBudget { get; set; }

        // The run's time limit, as an ISO 8601 duration (the contract's wire form).
        public Duration Timeout { get; set; }

        public IReadOnlyList<RunModeLimitsMessage> Modes { get; set; }

        // ADR-0025: whether a task may be started as "Add a feature" (FeatureTasks:Enabled), so the
        // New task dialog offers the choice only then.
        public bool FeatureTasksEnabled { get; set; }
    }

    public class RunModeLimitsMessage
    {
        public RunMode Mode { get; set; }

        public int MaxSteps { get; set; }

        public int TokenBudget { get; set; }

        // The median cost of the mode's most recent finished runs that recorded one.
        // Null (omitted) when there are too few of them to say.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Money? TypicalCost { get; set; }

        // How many runs TypicalCost is the median of; 0 when it is null.
        public int TypicalCostSampleSize { get; set; }
    }

    // Where a model runs: local (loopback, or a local-server provider), cloud
    // (Anthropic, incl. the claude CLI) or remote (a local-server provider on
    // another host).
    [JsonConverter(typeof(SnakeCaseLowerEnumConverter<ModelLocation>))]
    public enum ModelLocation
    {
        Local,
        Cloud,
        Remote,
    }
}
