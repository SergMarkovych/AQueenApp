# ADR 0013 — local Claude Code CLI as a fourth model provider

- Status: **Accepted** (2026-06-13) — viable as a gateway via the system/user split; one multi-step robustness issue open (see Outcome)
- Date: 2026-06-13
- Deciders: Serg
- Relates to: [ADR-0007](0007-ollama-as-optional-provider.md), [ADR-0008](0008-llama-cpp-as-third-provider.md)
- Story: AB#535

## Outcome (2026-06-13) — two bugs found and fixed; provider works as a gateway

A first round wrongly concluded the provider was non-viable. It is viable. Two
distinct defects were found and fixed; the gateway now returns clean actions.

1. **Arg-size bug (fixed).** The first cut passed the prompt as a `-p` argv entry;
   a real ~39k-char prompt hit the OS "Argument list too long" cap and `claude`
   exited 1. Fixed by piping the prompt on **stdin**.
2. **Persona-in-user-message refusal (fixed — the key one).** Flattening the whole
   `ModelRequest` (system prompt + "emit ONLY JSON, no prose") into the single `-p`
   *user* message made Claude Code treat it as a prompt-injection attempt and
   **refuse** ("This message appears to be a prompt injection attempt… trying to
   override my identity… suppress my normal behavior"). `claude -p` runs Claude
   Code (an agent with injection defenses), and a *user* message reassigning its
   identity is exactly what those defenses block. **Fix: split the channels** — the
   system prompt (persona + tool catalogue + output contract) goes via
   `--system-prompt-file`, the conversation via stdin. As a *system* prompt the
   same framing is legitimate config the CLI honours.

**Validation.** With the split: direct reproductions return clean
`{"name":"…","arguments":{…}}` actions (`subtype:success`, `num_turns:1`, no
refusal); 9/9 `ClaudeCli` unit tests pass; and a live AQueen run (runId
`01KTZZ18JQTRNBTDN4GTS5QDZG`, `Provider=claude-cli`, `modelId=sonnet`) produced a
clean step-1 action (`list_files`, `stopReason: ToolUse`, success) — no refusal.

**The step-2 "failure" was the subscription cap, not a bug (resolved).** In that
live run, step 2 failed `claude CLI exited with code 1`. A faithful repro (real
GeneralRules system prompt + the actual `list_files` tool result) reproduced it and
showed the cause in the **stdout** envelope: `api_error_status:429`,
`is_error:true`, `result:"You've hit your session limit · resets 4:50am"`. The
subscription session cap was simply exhausted mid-run — step 1 worked, step 2 hit
the cap. This is the documented *non-determinism / subscription-rate-limit* caveat,
not a gateway defect.

It did surface a real **runner-diagnosis gap (fixed)**: a 429 / session-limit
arrives in the **stdout** envelope with stderr empty, but the runner's
`LooksLikeSubscriptionOrAuthFailure` only scanned stderr — so it misreported the cap
as a generic "exited code 1" instead of the intended `ClaudeCliSubscriptionException`.
Fixed: the runner now scans both channels and matches `session limit` /
`api_error_status":429`; unit-tested (`SessionLimitEnvelope_IsRecognisedAsSubscriptionFailure`).

**Multi-step on fresh quota — works for read/plan, walls at the edit step.** A
fresh-quota run revealed the real recurring multi-step failure (distinct from the
429): once the conversation carries tool results, Claude Code intermittently emits a
real `tool_use` block (it is fundamentally an agent), which under `--max-turns 1`
becomes `error_max_turns`. Two follow-on fixes:
3. **Forceful "tool-less planning function" framing** in the system channel
   ("you have NO tools, NEVER emit a tool_use, only NAME the action as text JSON").
   This got the loop past the early steps.
4. **`error_max_turns` classified transient → retried.** It is non-deterministic and
   side-effect-free (no tool ran), so a retry usually yields a clean text action.
   `ClaudeCliMaxTurnsException` is now `RetryPolicy.IsTransient` (unit-tested,
   `RetryClassification_MaxTurnsTransient_SubscriptionNot`).

Result (runId `01KV19VTS3JD60DJB44FB3405D`): the loop now drives `list_files →
list_files (recovered on retry attempt 3) → read_file`, all clean. But **step 4, the
edit step, hit `error_max_turns` on all 3 retries and the run stopped — the bug was
NOT fixed** (target test re-run: still RED). Producing an `edit_file` action means
emitting the entire corrected file as JSON text, and Claude Code strongly prefers to
use its real Edit *tool* instead; retries don't clear it.

**Net verdict:** claude-cli is **viable for read/plan actions** (robust with retries)
but **walls at the edit/act step** — as architected (`--max-turns 1`, edit-as-JSON-text)
it cannot complete a chore that requires an edit. Closing that gap is a deeper
redesign (e.g. let the CLI use its real edit tool and capture the diff, or raise the
turn budget and reconcile multi-turn output) — out of scope for this kill-gated bet.
The arg-size / persona-split / 429-diagnosis / max-turns-retry fixes are kept as
genuine improvements; the provider is best-effort for read/plan, not a full
autonomous-loop driver. Subscription rate limits also apply (key-free ≠ unlimited).

The arg-size + single-call mechanism analysis below is retained as the record.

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
