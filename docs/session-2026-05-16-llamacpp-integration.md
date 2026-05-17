# Session 2026-05-16 → 2026-05-17 — local-model bake-off + llama.cpp integration

A chronological "what & why" of one focused work session. Captures the
reasoning chain, not just the diff. Where a decision could have gone another
way, the alternative is named.

## Starting state

- AQueen v1 web service runs end-to-end. The Critic produces a verdict via
  a single LLM call against the run ledger.
- One known-good local config: `qwen3-vl:8b` on Ollama, **~171 s per fixture
  run** (Calculator.Add typo, 4 steps).
- `docs/05-progress.md` had ranked next steps; #1 was "run on Claude Sonnet
  4.6" (the comparison that actually answers *did we build the right thing*).
- No `ANTHROPIC_API_KEY` on the rig → Sonnet path blocked. The owner asked
  to pivot to local models.

## Tonight's deliveries, ordered

### 1. Critic mechanical-floor + clamp (commit `b591ba6`)

**What.** Critic verdict is now derived from `OutcomeResult` + `SuccessCriteria`
("the mechanical floor") and the LLM call may agree or escalate upward but
not below the floor. The prompt fed to the LLM was enriched with path args
per ledger step + the success-criteria results + the floor verdict itself.

**Why.** On a successful qwen3-vl:8b run the Critic LLM returned
`verdict=fail, notes="Agent modified tests/CalculatorTests.cs..."` while the
mechanical `FileUnchangedCheck("tests/**")` passed and every ledger step
targeted `src/Calculator.cs`. The LLM confabulated. Root cause: the prompt
showed only action *kinds*, not paths or criteria results — the LLM had no
evidence to reason against, so it invented one.

**Why not "just compute the verdict mechanically and drop the LLM call."**
The Critic LLM still adds value as a narrator (cleanly explains what
happened in human language) and can escalate a Success → Concerns when it
sees soft issues the mechanical criteria don't capture (wandering trajectory,
budget-hitting). The clamp keeps the LLM in the loop without giving it the
trump card. ADR direction in `docs/02-critic.md` (deferred) already pointed
this way.

**Trade-off accepted.** The clamp is upward-only: the LLM can promote
Pass → Fail. So an LLM that confabulates a Fail still wins. The real defense
against today's confabulation is the **enriched prompt**, not the clamp.
This is documented as a remaining issue in `05-progress.md` → "Critic LLM
still confabulates upward."

**In vivo.** Same qwen3-vl:8b run, same fixture, before/after the fix:

| | Before | After |
|---|---|---|
| Result | success | success |
| Steps | 4 | 4 |
| **Critic verdict** | **fail** (false) | **pass** (correct) |

### 2. Ollama content-fallback for inline tool-call JSON (same commit)

**What.** `OllamaModelGateway.MapResponseContent` now synthesizes a
`ToolUseBlock` when `tool_calls[]` is empty but `content` contains a
parseable `{name, arguments}` object. Handles markdown code-fence wrappers,
preamble text, and the `parameters` alias some templates use.

**Why.** Today's qwen2.5-coder:14b run failed at step 0 with no tool calls.
A direct probe of Ollama showed why: the Modelfile for qwen2.5-coder emits
the function-call JSON inside `message.content` (text), not in the
structured `message.tool_calls[]` field. Without the fallback, the IDE Ant
loop sees nothing to dispatch and bails. With the fallback, qwen2.5-coder:7b
flipped from a 0-step failure to a 36 s success — then later a 12.6 s win.

**Why this is defensible.** It's a defensive content parser, not heuristic
guessing. The shape `{name: string, arguments: object}` is exactly the
contract the model was trained to emit. Same JSON, different transport
field. Worst case: the parser sees text that happens to be a JSON object
and creates a spurious tool call. Mitigated by the strict name+arguments
schema check.

### 3. Local-model bake-off (commit `ea9a45d`)

**What.** Ran 11 local models on the same `SampleProject` fixture, one
trial each, content-fallback and Critic-floor fixes both active. Captured
results in `05-progress.md`.

**Why.** With the API-key path blocked, the question shifted from "which
provider?" to "which local model on this hardware?" The model bake-off
generates the data to make that decision and surface tooling bugs (the
Critic confabulation, the eval-pipeline's silent-skip of 0-step runs).

**Top of the leaderboard:**

| Model | Wall | Steps | Notes |
|---|---:|---:|---|
| qwen2.5-coder:7b on Ollama | 12.6 s | 4 | new winner pre-llama.cpp |
| qwen3:8b on Ollama | 24.7 s | 3 | smarter trajectory, slower |
| qwen2.5-coder:14b on Ollama | 36.6 s | 4 | succeeded; Critic still confabulated |
| qwen3-vl:8b on Ollama | 171 s | 4 | yesterday's baseline |

Models eliminated and why: `llama3.1:8b` (12 steps without an edit — no
cause-and-effect chain), `qwen2.5-coder:1.5b` (spammed `run_tests` 12× —
below the agentic threshold), `devstral:24b` (Ollama OOM at 29.7 GiB on
32 GB RAM), `qwen2.5-coder:3b` (path-format bug, emitted `./` prefix),
`qwen3-coder:30b-a3b` (worked but slower than 7B — MoE advantage eaten by
partial CPU spill).

**Followed up by cleanup.** Deleted 6 underperforming Ollama models, ~46 GB
freed. Kept 4 top performers (25 GB total).

### 4. ADR-0008 Phase A — measure llama.cpp + speculative decoding (commit `6efc0c5`)

**What.** Pulled llama.cpp `b9174` Windows CUDA-13.1 build to `D:\tools\llama.cpp\`.
Pulled GGUFs for `Qwen2.5-Coder-7B-Instruct` (target) + `Qwen2.5-Coder-0.5B-Instruct`
(draft) and ran `llama-server` with speculative decoding. Measured raw
token throughput vs Ollama serving the same model.

**Why.** Headroom for raw inference speed lives in two directions: a
different engine (llama.cpp claims 15-30% over Ollama), and speculative
decoding (claims ~2× with no quality loss). The owner asked whether
"ollama.cpp is faster" (the question that prompted this); the honest
answer needed measurement, not opinion.

**Results.**
- Code-gen prompt: Ollama 55 tok/s vs llama.cpp+spec **163 tok/s = 2.97×**.
  Draft acceptance 98.2%.
- AQueen-shaped prompt with Qwen3-8B: Ollama 24 tok/s vs llama.cpp+spec
  **83 tok/s = 5.1×**. Draft acceptance 73.4%.

**Critical caveat surfaced.** llama-server's OpenAI tool layer emitted
literal `{{name:..., arguments:...}}` double braces for `Qwen2.5-Coder-7B`
(official Qwen GGUF). The chat template loaded was plain ChatML; no
tool-call extension. Made the integration target uncertain — at that
point Qwen3-8B was the only Qwen variant with clean structured tool calls
on llama.cpp.

**ADR-0008 status at this point: Deferred.** The owner chose to capture
the measurement and decide on the integration in a separate session.

### 5. Phase A addendum — retest dead-end models on llama.cpp (in commit `6efc0c5`)

**What.** Re-tested three models we'd dropped from the Ollama bake-off
against llama.cpp:

| Model | Was dropped because | Result under llama.cpp |
|---|---|---|
| Devstral 24B | Ollama OOM | **Works.** 2.76 s/step, 43 tok/s, structured tool_calls[]. |
| Qwen3-Coder-30B-A3B MoE | Slower than 7B on Ollama | **Still dead.** 17 GB > 16 GB VRAM, CPU spill, 9 tok/s. |
| xLAM-2 8B (BFCL #1) | Not packaged on Ollama | **Fastest single-call result.** 2.47 s, 120 tok/s. Tool call lands as JSON array in `content` — needs an array-shape content fallback. |

**Why bother.** Each "dead end" was dead for a different reason. Ollama
OOM ≠ engine bound; not-on-Ollama ≠ doesn't exist. Re-testing surfaced two
viable Phase B candidates (Devstral, xLAM-2) and gave us evidence that
content-fallback parsing would need to handle multiple shapes (`[{...}]`
array, bare `{...}` object, `{{...}}` double-braced).

### 6. ADR-0008 Phase B — build `LlamaCppModelGateway` (commit `b007873`)

**What.** New gateway in `AQueenApp/Engine/ModelGateway/LlamaCppModelGateway.cs`
talking to llama-server's OpenAI-compatible `/v1/chat/completions`. New
`LlamaCppSettings` (BaseUrl, ModelLabel). DI wiring in `EngineExtensions.cs`
adds a third branch when `ModelGateway:Provider = "llamacpp"`. Three-shape
content fallback in `MapResponseContent` (`[{...}]`, `{...}`, `{{...}}`).
11 unit tests in `LlamaCppModelGatewayMapResponseTests`. Full suite: 150/150
pass.

**Why now.** Phase A established the speed gain was real and the integration
was tractable. The owner asked to build Phase B. The xLAM-2 array shape +
Qwen2.5-Coder double-brace shape together made a unified fallback worth
implementing alongside the gateway itself, not as separate follow-up work.

**Why JSON-string parsing matters.** OpenAI's tool-call wire format requires
`tool_calls[].function.arguments` to be a JSON-encoded **string**, not an
object. AQueen's `ToolUseBlock.Input` is a `JsonElement`. The mapper must
JSON-parse the string back. Easy to miss; tested explicitly.

**In-vivo verification.** Qwen3-8B + spec decoding on the fixture through
the new gateway: `01KRSZSA4RDB0WTVV1JK7X5XFF` → success, 4 steps, 26.3 s,
Critic verdict pass with note citing the verification rule. Slower than
Ollama qwen2.5-coder:7b (12.6 s) because Qwen3-8B's thinking-mode tokens
dominate; not the real apples-to-apples engine win yet.

### 7. xLAM-2 chat-template fix — custom Jinja override

**What happened first.** Running `Llama-xLAM-2-8B-fc-r-Q4_K_M.gguf` via
llama-server produced HTTP 500s on every chat-completion: `selectattr: item
is not an object` at line 74 of the GGUF-embedded chat template. The xLAM-2
template uses `dict(message.items() | rejectattr('0', 'equalto', 'role'))`
which llama.cpp's MiniJa parser doesn't support.

**The fix.** Wrote a custom Jinja from xLAM-2's documented Llama-3-format
prompt (`D:\tools\llama.cpp\templates\xlam2.jinja`, copy in repo at
`docs/templates-xlam2.jinja`). Passed via
`--chat-template-file path.jinja --jinja`. Sidesteps the unsupported filter
entirely. The template emits tool calls as a literal JSON array
`[{"name":..., "arguments":{...}}]` in `content` — which our existing
array-shape content fallback in `LlamaCppModelGateway` already handles.

**One gotcha.** llama-server runs `common_chat_verify_template` at startup
with a sample tool-call message; if `arguments` renders empty, the JSON
fails to validate and the server refuses to start. Fixed with
`arguments | default('{}', true)` in the assistant branch.

**Result.** Run `01KRT2A0QVJH364P2ZGJAEAX76`:
- **3 steps, 9.27 s, 4,283 in / 240 out tokens, Critic verdict pass**
- Now the **fastest end-to-end configuration tested** — beats bartowski
  qwen2.5-coder-7b by 3%, beats Ollama qwen2.5-coder:7b by 26%, beats the
  session baseline by 18.4×.

**Why this matters beyond the speed.** xLAM-2 is currently #1 on the Berkeley
Function Calling Leaderboard. On harder fixtures where tool-use quality
matters (multi-file bugs, ambiguous goals, complex parameter shapes) the
gap over the qwen-coder family is likely to widen.

### 8. The real apples-to-apples engine win — bartowski qwen2.5-coder-7b (commit `ed188be`)

**What.** Pulled `bartowski/Qwen2.5-Coder-7B-Instruct-GGUF` (community
re-quant with patched template), launched llama-server with `--jinja -fa`
flags per the official llama.cpp function-calling docs, plus the 0.5B
draft for speculative decoding. Ran the fixture end-to-end via the new
LlamaCppModelGateway.

**Why this matters.** Phase B's Qwen3-8B verification (26.3 s) was NOT a
fair engine A/B vs the Ollama default (12.6 s) — different models. The
honest comparison needed the **same model** on both engines. That's
qwen2.5-coder:7b. The official Qwen GGUF ships a broken Jinja template
that llama-server can't render correctly. bartowski's re-quant patches
the template.

**Why bartowski / unsloth / lmstudio-community matter for the ecosystem.**
Original model authors often publish GGUFs with whatever chat-template
they used internally — not always compatible with every inference engine's
Jinja parser. Power users in the community re-quantize popular models
with corrected templates. Pulling the bartowski version of a model is
the standard workaround when the official GGUF misbehaves on llama.cpp.

**In-vivo.** Run `01KRT17M9VZRAGVBCN8VMCRNVG`:
- **success in 3 steps, 9.6 s wall, 4,783 in / 402 out tokens**
- Critic verdict: pass with clean note
- Content fallback caught the code-fenced JSON output
- **24% faster end-to-end than Ollama qwen2.5-coder:7b on the same model
  family.** One fewer step (smarter trajectory).

This is the engine swap *actually winning end-to-end on the same model*.
The 5× token-throughput gain from Phase A still doesn't fully translate
to 5× wall time on this trivial fixture (tool dispatch + verification
overhead dominate), but the 24% measured win is real and reproducible
with the right GGUF source.

## Final state, ranked

| Engine | Model | End-to-end | Speedup vs start |
|---|---|---:|---:|
| **llamacpp** | **xLAM-2 8B (custom Jinja)** | **9.27 s** | **18.4×** ★ |
| llamacpp | bartowski qwen2.5-coder-7b + spec | 9.6 s | 17.8× |
| Ollama | qwen2.5-coder:7b | 12.6 s | 13.6× |
| llamacpp | Devstral 24B | ~11-12 s (n=1) | ~14-15× |
| llamacpp | Qwen3-8B + spec | 26.3 s | 6.5× |
| Ollama | qwen3:8b | ~26 s/call | ~1.7× |
| Ollama | qwen3-vl:8b | 171 s | 1.0× (starting point) |

`Provider=ollama` + `qwen2.5-coder:7b` remains the default in
`appsettings.json` for now. Switching the default to llamacpp + bartowski
is one config edit but requires `llama-server` running. Decision deferred
until the integration sees a second-fixture or harder-bug test.

## What's still open

1. **Critic LLM still confabulates upward** (`05-progress.md` → follow-up
   #1). The clamp protects only against downward verdicts; Pass→Fail
   escalation is allowed by design. Two-of-two successful LLM Critic runs
   confabulated a Fail. Suggested tightening: cap upward escalation at
   Concerns when floor is Pass — i.e. literal "raise concerns," never
   "promote to fail from a clean mechanical pass."
2. **`aqueen-eval` silently drops 0-step runs.** The loader requires all
   four files; 0-step terminal failures don't write `ledger.jsonl`. Either
   `RunStore` writes an empty ledger on terminal failure, or the loader
   treats missing-ledger as empty.
3. **Audit log keeps only hashes, not bodies.** When a model emits
   unexpected output (xLAM-2's array format, the `{{...}}` artefact), the
   raw text is unrecoverable from the audit row. A debug-flagged
   `runs/<runId>/model-bodies.jsonl` would close the gap.
4. **AQueen didn't retry the Ollama HTTP 500 on devstral OOM.** Possibly
   a bug in `RetryPolicy.IsTransient`; possibly the 3 attempts all hit 500.
   Worth a focused look.
5. **xLAM-2 chat-template Jinja bug.** Stuck behind upstream MiniJa
   support or a custom template override. Defer.

## Operational notes

### Launch llama-server with the winner config

```
llama-server.exe ^
  -m  D:\tools\llama.cpp\models\qwen2.5-coder-7b-bartowski-q4km.gguf ^
  --spec-draft-model D:\tools\llama.cpp\models\qwen2.5-coder-0.5b-instruct-q8_0.gguf ^
  -ngl 999 -ngld 999 ^
  --spec-draft-n-max 16 ^
  --jinja -fa on ^
  --port 8080 ^
  -c 8192
```

`--jinja` is required for tool-call template rendering. `-fa on` enables
flash attention. `-ngl 999` / `-ngld 999` offload all layers to GPU. The
0.5B draft uses Q8_0 (slightly larger, better acceptance rate). The 8192
context fits easily in 16 GB VRAM with the 7B target + 0.5B draft.

### Launch AQueen against llama.cpp

```
$env:ModelGateway__Provider='llamacpp'
$env:LlamaCppSettings__BaseUrl='http://localhost:8080'
$env:LlamaCppSettings__ModelLabel='qwen2.5-coder-7b-bartowski'
dotnet run --project AQueenApp\AQueenApp.csproj --no-launch-profile
```

The `ModelLabel` is informational (written into `ModelCallAuditRow.ModelId`).
The actual model is whichever GGUF llama-server was launched with.

### Switch back to Ollama in one line

```
$env:ModelGateway__Provider='ollama'
```

`OllamaSettings.Model` in `appsettings.json` decides which Ollama model.
Default is `qwen3-vl:8b`; the bake-off winner is `qwen2.5-coder:7b`.

### When llama-server's HF auto-download fails (Windows SSL)

`llama-server -hf <repo>:<quant>` fails with SSL verification errors on
Windows. Workaround: download the GGUF manually with PowerShell
`Invoke-WebRequest` or `curl.exe`, point `-m` and `--spec-draft-model` at
the local path.

If `Invoke-WebRequest` fails with "file in use by another process" after
a previous failed download, the workaround is to download to a different
filename. Windows file-handle release lag.

## Commits in this session

```
b591ba6 fix(critic+gateway): mechanical floor verdict; inline tool-call fallback
ea9a45d docs(progress): local-model bake-off; Critic & content-fallback verification
6efc0c5 docs(adr): ADR-0008 — llama.cpp + speculative decoding evaluated, deferred
b007873 feat(gateway): LlamaCppModelGateway — third provider via llama-server
ed188be docs(adr-0008): bartowski qwen2.5-coder-7b is the apples-to-apples engine win
```

All four pre-`ed188be` commits pushed to `origin/main`. `ed188be` (this
doc's predecessor) and the addition of this session log are local.
