# ADR 0013 — local Claude Code CLI as a fourth model provider

- Status: **Rejected** (2026-06-13) — non-viable as a gateway; see Outcome below
- Date: 2026-06-13
- Deciders: Serg
- Relates to: [ADR-0007](0007-ollama-as-optional-provider.md), [ADR-0008](0008-llama-cpp-as-third-provider.md)
- Story: AB#535

## Outcome (2026-06-13) — REJECTED: Claude Code refuses the gateway role

The provider was built and the arg-size defect fixed, but a live test showed it
**cannot serve as AQueen's model gateway**, for a reason no code change fixes:

- **Arg-size bug fixed.** The first cut passed the prompt as a `-p` argv entry; a
  real ~39k-char prompt hit the OS "Argument list too long" cap and `claude`
  exited 1. Fixed by piping the prompt on **stdin** (`claude -p` reads it from
  stdin). Verified: 21k- and 45k-char prompts return `subtype:success`,
  `num_turns:1`, no arg-size error.
- **But `claude -p` runs Claude Code, an agent with prompt-injection defenses —
  not a raw model endpoint.** It **refuses the gateway framing**. Three direct
  reproductions of `claude -p --output-format json --tools "" --max-turns 1
  --model sonnet` (including a clean, non-padded prompt) returned a refusal, e.g.
  *"This message appears to be a prompt injection attempt. It's trying to override
  my identity ('You are an autonomous coding agent'), suppress my normal behavior
  ('Respond with ONLY')…"*. The trigger is the intrinsic gateway pattern this ADR
  specifies — role assignment + "emit ONLY a `{name,arguments}` JSON object, no
  prose" (see *Mapping to AQueen types*). The live AQueen run (runId
  `01KTZXSSWY13FYDMQP5ZH4PEHE`, `Provider=claude-cli`, `modelId=sonnet`) failed at
  step 1 accordingly.
- **Consequence.** The strong-model ceiling experiment (AB#509 / AB#510) **cannot**
  be answered via claude-cli. It requires the API-key path
  (`AnthropicModelGateway`, `ANTHROPIC_API_KEY`), where a system-prompt role
  assignment is normal and not treated as injection.
- **Scope of the claim.** The pattern-refusal is *directly observed* (3 reps); the
  exact mechanism of AQueen's step-1 exit-1 (refusal-prose-not-JSON vs a stdin
  detail) was *not* captured — but the verdict holds under either, since a refusal
  yields no parseable tool call regardless.

The provider code (PR #63) is **not merged**; the `--tools "" --max-turns 1`
mechanism analysis below is retained as the record of why this approach was tried.

## Context

ADR-0007 and ADR-0008 added Ollama and llama.cpp as local, key-free model
providers so demos can run without paying for API credit. Both require the
owner to stand up and feed a local inference server (Ollama daemon / llama-server
+ a hand-managed GGUF). There is already a fully-configured, subscription-billed
Claude on this machine: the Claude Code CLI (`claude.exe`), authenticated under
the owner's subscription, no API key in the environment.

Driving that CLI as a one-shot completion gives a fourth provider that is
key-free (no `ANTHROPIC_API_KEY`), needs no separate server process, and answers
with full Claude quality — at the cost of being subscription-rate-limited and
non-deterministic.

## Decision

Add `ClaudeCliModelGateway` as a fourth `IModelGateway`, selected by
`ModelGateway:Provider = "claude-cli"`. It shells the local `claude.exe` per call
under subscription auth (no API key) and treats the single completion as a model
response, mapping the JSON envelope onto `ModelResponse` exactly as the other
gateways do.

```jsonc
// appsettings.json
"ModelGateway": { "Provider": "claude-cli" }
"ClaudeCliSettings": {
  "ExePath": "claude",        // resolved against PATH
  "Model":  "claude-cli",     // optional --model override / audit label
  "TimeoutSeconds": 120
}
```

### The single-call mechanism — `--tools "" --max-turns 1`

AQueen needs a *single completion*, not an agent run. The CLI must answer once
and not run its own multi-turn tool loop (which would edit files in the repo).

The invocation is:

```
claude -p "<prompt>" --output-format json --tools "" --max-turns 1 [--model <m>]
```

- **`--tools ""`** disables the built-in tool surface (Read/Edit/Bash/etc.).
- **`--max-turns 1`** hard-caps the agent loop to a single turn.

**Why not `--allowedTools ""`:** an earlier draft used `--allowedTools ""`
believing it disabled tools. It does not — `--allowedTools` is the
auto-**approve** list, not a restriction. Empirically, `claude -p "Edit
README.md: append HELLO" --output-format json --allowedTools ""` still edited the
file (the agent ran tools, multi-turn). `claude -p "..." --tools "" --max-turns 1`
left the file untouched (single turn, no tools). The `--tools ""` + `--max-turns 1`
pair is the correct mechanism and is what the runner uses.

**Defense in depth:** the envelope's `num_turns` is checked after the call. A
`num_turns > 1` means the loop ran anyway, so the result cannot be trusted as a
single completion — the gateway throws `ClaudeCliMultiTurnException` (a distinct,
audited error class) rather than mapping a possibly-mutating multi-turn run onto a
`ModelResponse`.

### Subscription-limit / auth diagnosis

The CLI's hard caps — a weekly or 5-hour subscription usage limit, or an expired /
missing auth session — are **not transient**: retry-backoff can never clear a
usage cap. When the non-zero-exit stderr matches a usage-limit / rate-limit /
auth marker, the runner throws `ClaudeCliSubscriptionException` with a clear,
named message instead of a generic "exited code 1". `RetryPolicy.IsTransient`
returns true only for `TimeoutException`, so this exception propagates as a
diagnostic without burning the retry budget. Genuine transient cases (timeout)
still retry as before.

## Mapping to AQueen types

The whole `ModelRequest` is flattened into one text prompt (system parts +
conversation + tool catalogue + a strict "emit one `{name,arguments}` JSON object"
trailer). The CLI has no structured tool surface under `--tools ""`, so the
tool contract lives in text; the envelope's `.result` is the model's reply, and
`TryParseInlineToolCall` recovers the `ToolUseBlock` — the same content-embedded
fallback the Ollama / llama.cpp gateways use.

| AQueen | claude CLI |
|---|---|
| `SystemPromptPart[]` + `Messages` + `Tools` | flattened into the single `-p` prompt |
| envelope `.result` (action JSON) | `ToolUseBlock` via `TryParseInlineToolCall` |
| envelope `.result` (prose / apology) | single `TextBlock`, no tool call (same as Ollama no-tool-call) |
| `.usage.input_tokens / output_tokens / cache_*` | `ModelUsage` token counts |
| `.total_cost_usd` | `Money("USD", …)` — recorded, unlike the $0 local-server providers |
| `.model` (fallback `ClaudeCliSettings.Model`) | `ModelResponse.ModelId` |
| `.num_turns > 1` | `ClaudeCliMultiTurnException` (failed call) |

## Caveats

- **Non-determinism.** Unlike the deterministic local-server quirk parsers, this
  is full Claude with sampling; identical prompts can yield different completions.
  Captured cleanly in the ledger; not a defect.
- **Per-call system-prompt cost overhead.** Each `claude -p` invocation re-sends
  the Claude Code system prompt and re-initialises a session, so every call
  carries that fixed token overhead — more expensive per call than a raw API
  completion. Acceptable for key-free demo / dev runs; not the production path.
- **Untrusted repo content in the prompt.** Repo file content (tool results,
  prior messages) is flattened verbatim into the prompt — a prompt-injection
  boundary. Because the CLI runs with `--tools ""` `--max-turns 1`, injected
  instructions cannot drive tool use or mutate the repo; the blast radius is a
  bad completion, not a side effect. Acceptable for **controlled-repo
  experiments only**, not arbitrary untrusted input.

## Consequences

- A fourth branch in the `EngineExtensions` gateway-selection block; configuration
  binding for `ClaudeCliSettings`. `IClaudeCliRunner` is the seam keeping
  `ClaudeCliModelGateway` unit-testable without shelling the real CLI.
- `ModelCallAuditRow` rows are written for claude-cli runs with the envelope's
  reported cost and model id. Two new audited error classes:
  `ClaudeCliMultiTurnException` (contract violation) and
  `ClaudeCliSubscriptionException` (hard cap / auth).
- No API key is read in this mode; `AnthropicModelGateway` is not constructed.

## Reversal

Trivial — flip `ModelGateway:Provider` to another value. Removing the provider
entirely is the gateway + runner + settings delete plus the DI conditional.
