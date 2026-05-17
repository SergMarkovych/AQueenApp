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

    public class ModelGatewayOptions
    {
        // "anthropic" | "ollama" | "llamacpp". See ADR-0007 and ADR-0008.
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
