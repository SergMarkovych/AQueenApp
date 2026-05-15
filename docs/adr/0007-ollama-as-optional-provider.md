# ADR 0007 — Ollama as an optional model provider

- Status: **Accepted**
- Date: 2026-05-15
- Deciders: Serg
- Supersedes (in part): [ADR-0002](0002-claude-only-via-anthropic-sdk.md)

## Context

ADR-0002 locked AQueen to Claude via the Anthropic SDK at v1, with the
`ModelGateway` designed as the swap point. The owner wants a local-model option
so live demos can run without paying for API credit and without an internet
connection.

[Ollama](https://ollama.com) exposes a local OpenAI-style chat API at
`http://localhost:11434/api/chat` with tool-use support. Models are pulled and
served locally; calls are free.

## Decision

Add `OllamaModelGateway` as a second `IModelGateway` implementation alongside
`AnthropicModelGateway`. The active provider is selected by configuration:

```jsonc
// appsettings.json
"ModelGateway": {
  "Provider": "anthropic" | "ollama"   // default: anthropic
}
"OllamaSettings": {
  "BaseUrl": "http://localhost:11434",
  "Model":   "qwen3-vl:8b"             // any installed Ollama tool-use model
}
```

`EngineExtensions.AddAgentEngine` reads `ModelGateway:Provider` and registers
exactly one gateway. The Anthropic isolation discipline is unaffected — Ollama
talks HTTP directly, no SDK; `AnthropicMessagesClient` remains the sole
`Anthropic.SDK.*`-aware type and the existing `AnthropicIsolationTests` still
passes verbatim.

## Mapping to AQueen types

The Ollama gateway translates `ModelRequest` ⇄ Ollama's chat protocol:

| AQueen | Ollama |
|---|---|
| `SystemPromptPart[]` | a single `{role: "system"}` message (parts concatenated; `CacheControl` ignored — Ollama has no prompt caching) |
| `Message(User, [TextBlock])` | `{role: "user", content: ...}` |
| `Message(User, [ToolResultBlock, TextBlock])` | two messages: `{role: "tool", content: ...}` then `{role: "user", content: ...}` (the verification text) |
| `Message(Assistant, [TextBlock, ToolUseBlock])` | `{role: "assistant", content: ..., tool_calls: [{function: {name, arguments}}]}` |
| `Tools` | `[{type: "function", function: {name, description, parameters}}]` |
| `MaxOutputTokens` | `options.num_predict` |
| `Temperature` | `options.temperature` |
| `StopSequences` | `options.stop` |
| `CacheStrategy` | ignored |
| `ModelProfileRef` (contract) | ignored — `OllamaSettings.Model` is authoritative for Ollama runs |

Response mapping: `message.content` → `TextBlock`, `message.tool_calls[]` →
`ToolUseBlock` (a Ulid `toolCallId` is generated since Ollama may not return one),
`prompt_eval_count` / `eval_count` → input / output tokens. **Cost is recorded as
`$0.000000`** for Ollama runs — pricing-table lookup is bypassed.

## Quality caveats

Local models — especially small ones — are weaker than Claude at the exact-content
edit pattern AQueen's `edit_file` handler requires (whole-file compare-and-swap on
`oldContent`). A run against a 7B–8B local model on the fixture demo may fail with
contract-violation or `oldContent` drift even when the model "understands" the bug.
That failure is captured cleanly in the ledger; it's a useful data point, not a
defect in AQueen.

This is recorded openly so future readers understand why the demo's success rate
varies with the model and why ADR-0002 still recommends Claude for serious runs.

## Consequences

- `OllamaModelGateway` is a singleton (same lifetime as the Anthropic one). It
  uses `IHttpClientFactory` to avoid socket exhaustion and respects the same
  retry policy (transient HTTP statuses + network timeouts).
- `ModelCallAuditRow` rows are written for Ollama runs too, with `Cost: 0.000000`
  and `ModelId` set to the Ollama model name.
- The `EnvVarSecretProvider` is unused in Ollama mode — no API key needed.
  `AnthropicModelGateway` is not constructed, so its `ANTHROPIC_API_KEY` lookup
  never runs.
- ADR-0002's "Claude-only at v1" stance is superseded in part. Claude remains the
  recommended provider for production runs; Ollama is for local dev / demos.

## Reversal

Trivial — flip `ModelGateway:Provider` back to `anthropic` in configuration.
Removing Ollama support entirely is a single-file delete + the DI conditional.
