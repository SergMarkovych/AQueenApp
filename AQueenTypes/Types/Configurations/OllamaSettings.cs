namespace AQueen.Types.Configurations
{
    public class OllamaSettings
    {
        public string BaseUrl { get; set; } = "http://localhost:11434";

        public string Model { get; set; } = "qwen3-vl:8b";
    }

    // llama-server (llama.cpp) talks the OpenAI chat-completions surface and
    // serves whichever GGUF the user launched it with. The gateway therefore
    // does not need a model name — the active model is determined by the
    // server's startup flags (-m, --spec-draft-model, etc.).
    public class LlamaCppSettings
    {
        public string BaseUrl { get; set; } = "http://localhost:8080";

        // Informational label written into ModelCallAuditRow.ModelId so audit
        // rows from a llama.cpp run carry a recognisable identity even though
        // the wire response's `model` field is usually the GGUF path. Override
        // it per deployment.
        public string ModelLabel { get; set; } = "llamacpp";
    }

    // Local Claude Code CLI (claude.exe) used as a single-completion model under
    // the user's subscription auth — NO API key. Invoked with --tools ""
    // --max-turns 1 so it answers in one turn instead of running an agent loop.
    // Selected when ModelGateway:Provider = "claude-cli". See ADR-0013.
    public class ClaudeCliSettings
    {
        // Path to the claude executable. Resolved against PATH when left as the
        // bare command name.
        public string ExePath { get; set; } = "claude";

        // Optional model override passed via --model. When empty the CLI uses
        // whatever the subscription session defaults to. Also written into
        // ModelCallAuditRow.ModelId when the envelope omits a model name.
        public string Model { get; set; } = "claude-cli";

        // Hard wall-clock cap for a single claude invocation. The retry policy
        // still gives up after MaxAttempts.
        public int TimeoutSeconds { get; set; } = 120;
    }

    // Local Claude Code CLI driven as a FULL autonomous agent (the opposite of
    // ClaudeCliSettings / ADR-0013, which walls the CLI at --max-turns 1 / --tools "").
    // Here the CLI is allowed its real Edit/Bash tools to actually perform a bounded
    // delegated sub-task, contained to a run's sandbox directory. See AB#545.
    public class ClaudeCliDelegateSettings
    {
        // Path to the claude executable. Resolved against PATH when left as the
        // bare command name.
        public string ExePath { get; set; } = "claude";

        // Optional model override passed via --model. Empty => subscription default.
        public string Model { get; set; } = string.Empty;

        // Agent-loop turn budget. The delegate is a full agent (unlike the gateway's
        // --max-turns 1), so this is generous enough to read, edit and re-run tests.
        public int MaxTurns { get; set; } = 30;

        // Hard wall-clock cap for a single delegated run.
        public int TimeoutSeconds { get; set; } = 600;

        // Paths whose contents must NOT change during a delegated run. The escape
        // check snapshots these before/after and fails the delegation if any changed.
        // The cwd-scoped sandbox is the primary containment; this is the backstop.
        // MUST be ABSOLUTE: relative entries resolve against the service's working
        // directory (the bin/ dir at runtime), not the repo, so they silently fail to
        // match the intended roots and give false confidence. Empty by default; the
        // consumer (AB#546) supplies the real absolute source roots. The sandbox's
        // parent is always added at runtime regardless of this list.
        public string[] ProtectedPaths { get; set; } = [];
    }

    // Last-resort escalation (AB#546): when the local-model run WALLS (gives up
    // without success), delegate the chore ONCE to the claude-cli full agent
    // (ClaudeCliDelegateSettings), re-verify against the contract, and return
    // success only if it now passes. Default-OFF is load-bearing: with
    // Enabled=false the pure-spine IdeAnt path is byte-identical (the delegate is
    // never constructed or called), so the GATE-A baseline is untouched.
    public class EscalationSettings
    {
        // Master switch. False => no escalation, pure-spine behavior.
        public bool Enabled { get; set; }

        // Optional model override for the delegated claude-cli run. When empty the
        // delegate uses its own configured model (ClaudeCliDelegateSettings.Model).
        public string? DelegateModel { get; set; }

        // The wall conditions that are escalation-eligible. Null/empty => the
        // default set: a local model that gave up without success. Resource caps
        // (Timeout, TokenBudget, CostBudget), AwaitingInputTimedOut and Success are
        // NEVER escalation-eligible — escalating on a budget cap would defeat the cap.
        public AQueen.Types.Enums.StopCondition[]? WalledConditions { get; set; }
    }

    public class ModelGatewayOptions
    {
        // "anthropic" | "ollama" | "llamacpp" | "claude-cli". See ADR-0007, ADR-0008, ADR-0013.
        public string Provider { get; set; } = "anthropic";

        // When true, each successful model call writes its raw request and
        // response JSON to runs/<runId>/model-bodies.jsonl alongside the
        // hash-only audit row. Off by default; meant for diagnosing
        // wire-format quirks (e.g. xLAM-2 array-shape tool calls, Qwen GGUF
        // double-brace artifacts). Currently captures Ollama + llama.cpp
        // paths; Anthropic SDK path is no-op pending SDK hook design.
        public bool CaptureBodies { get; set; }
    }
}
