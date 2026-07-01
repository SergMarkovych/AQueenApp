# Progress journal

> Append-only record of substantive changes after the initial v1 cut, and what's
> queued next. Add a section per work block; do not rewrite history.

---

## 2026-05-15 — Post-v1 cluster

Three blocks landed on top of the v1 web-service cut. Listed in commit order.

### Block 1 — Python eval pipeline (`aqueen-eval/`)

**What.** Standalone Python package that parses `runs/<runId>/` trees off disk
and produces a markdown summary. Stdlib-only runtime, `pytest` for tests, src
layout; one CLI command at v1: `aqueen-eval summary <runs-dir>`.

**Where.**
- `aqueen-eval/src/aqueen_eval/loader.py` — parses `contract.json` +
  `outcome.json` + `ledger.jsonl` + `model-calls.jsonl` into frozen dataclasses;
  BOM-tolerant; skips partial-write directories.
- `aqueen-eval/src/aqueen_eval/analyzer.py` — outcome counts, mean/p50 latency,
  token + cost totals, action-kind histogram with per-kind error counts,
  verification status histogram, per-model statistics.
- `aqueen-eval/src/aqueen_eval/report.py` + `cli.py` — markdown rendering +
  argparse CLI.
- `aqueen-eval/tests/` — 11 pytest cases (loader, analyzer, report, BOM
  round-trip, partial-write skip).

**Status.** Shipped (commit `2b59cbe`). Supersedes the "Python deferred" line in
[ADR-0001](adr/0001-dotnet-10-only-at-v1.md) — Python now exists in the repo
for offline analysis, not for serving runtime traffic.

### Block 2 — Per-contract bounds injected into IdeAnt system prompt

**What.** Split `IdeAnt.SystemRole` into static `GeneralRules` (cached,
contract-independent) and a dynamic `BuildContractContext(contract)` renderer
that surfaces every `AllowedAction`'s `BoundSpec` list (path globs / command
constraints) and every `ForbiddenAction` rule, so the model sees the EXACT
sandbox boundary for THIS contract instead of a hardcoded example.

**Where.** `AQueenApp/Engine/Ants/Ide/IdeAnt.cs` — `GeneralRules` const +
`BuildContractContext` builder + per-step `SystemPrompt` list now sends
`[GeneralRules, BuildContractContext(contract)]`. Tests in
`AQueenAppTest/Engine/IdeAntPromptTests.cs` — one unit test of the renderer,
one integration test that captures the actual `ModelRequest` and asserts the
contract context is in the second system part.

**Status.** Shipped (commit `d194a6d`).

### Block 3 — `list_files` discovery action

**What.** New `ActionKind.ListFiles` with handler that returns a shallow
listing of a directory (filtering `bin/`, `obj/`, `.git/`, `node_modules/`,
`.venv/`, `__pycache__/`, etc.). Capped at 200 entries; output is
`{ path, entries: [{name, kind}], truncated }`. Sorted: directories first
alphabetical, then files alphabetical. Registered in the Planner's
`AllowedActions` ahead of `read_file`. `GeneralRules` updated with a "use
list_files first to discover layout — do NOT guess paths from a typical project
template" nudge.

**Why.** Live runs showed qwen2.5:7b inventing typical .NET layouts
(`src/SampleProject/Calculator.cs`, `src/SampleProject.Tests/CalculatorTests.cs`)
that don't exist in the fixture. With list_files the model can ground its
guesses in the real working-dir tree. Pattern matches what SWE-agent and Cline
do — discovery tool over pre-packed repo map at v1 because it's cheaper to
implement and adapts to repos of any size.

**Where.**
- `AQueenTypes/Types/Enums/Enums.cs` — `ActionKind.ListFiles`.
- `AQueenApp/Engine/Ants/Ide/ListFilesHandler.cs` — the handler.
- `AQueenApp/Engine/Deliberation/Planner.cs` — `list_files` in `AllowedActions`
  with `PathGlobBound("**")`.
- `AQueenApp/Engine/Ants/Ide/IdeAnt.cs` — `WireName` / `ToolDescription` /
  `FromWireName` updated.
- `AQueenApp/Engine/Runtime/ActionDispatcher.cs` — `ActionKindWireName` switch
  updated (a missed entry here crashed the first live run; a regression test
  in `ActionDispatcherTests.EveryActionKind_DispatchesWithoutWireNameLookupCrash`
  now exercises every `AllowedActions` kind through the forbidden-action match).
- `AQueenApp/DependencyInjection/EngineExtensions.cs` — handler registered.
- Tests: `AQueenAppTest/Engine/ListFilesHandlerTests.cs` (4 cases) + regression
  in `ActionDispatcherTests` + dispatcher updates in `IdeAntPromptTests` /
  `RuntimeLoopTests` + enum-naming case in `EnumNamingTests`.

**Status.** This commit.

---

## Live-run findings — qwen2.5:7b on the `SampleProject` fixture

Three runs against the same fixture, in chronological order:

| Run | Stack | Outcome | Steps | Notes |
|---|---|---|---:|---|
| `01KRNZRG…` | v1 only | success | 2 | tried `src/Calculator.cs` directly — lucky guess |
| `01KRP42M…` | + bounds-in-prompt | stopped (max-steps) | 12 | hallucinated `src/SampleProject/Calculator.cs` over and over — 38k input tokens spent thrashing |
| `01KRPNAN…` | + bounds + list_files | failure (contract-violated) | 7 | used list_files, but still hallucinated once (step 3); then tried to edit the test file (correctly caught by `tests/**` forbidden rule) |

**Honest reading.** The architecture is doing its job: the sandbox catches
contract violations, the eval pipeline summarizes 3 runs in 50 ms, list_files
plumbs through end-to-end. **What's failing is model capability:**

- qwen2.5:7b *still hallucinates paths* even immediately after a successful
  `list_files` call that showed the real structure.
- qwen2.5:7b *misinterprets "make tests pass"* — it tried to edit the test
  assertions, not the source. The forbidden rule + system prompt didn't stop
  it from trying; the sandbox did stop it from succeeding.

Yesterday's "success" looks more like a lucky single-trial than a working system
on this model. The right comparison is Claude Sonnet 4.6 against the same
fixture — the eval pipeline now exists to render that comparison.

---

## What's next

Ranked by leverage, with the main tradeoff for each:

1. **Run the same fixture on Claude Sonnet 4.6.** Strongest available tool-use
   + best goal interpretation should one-shot this. The architecture is built
   for this comparison; the eval pipeline renders it. **Cost:** a few cents in
   API spend. **Value:** the test that actually answers "did we build the right
   thing." *Recommended first.*

2. **`aqueen-eval compare <dirA> <dirB>` subcommand.** Once we have runs across
   models / prompts, A/B comparison becomes the load-bearing eval question.
   ~50 lines on top of the existing analyzer. **Tradeoff:** only useful once
   2+ run sets exist, so depends on (1) producing data first.

3. **Stronger goal nudge in `GeneralRules`.** Explicit "tests describe DESIRED
   behavior; if tests fail, the SOURCE is wrong, not the tests" framing.
   ~5 lines. **Tradeoff:** might fix small-model behavior, might not — only one
   way to know.

4. **`GET /api/runs` listing endpoint.** Cheap (~50 lines); opens the door to a
   future dashboard UI. **Tradeoff:** no immediate user. Defer.

5. **Browser Ant + King extraction.** The architecture is still IDE-only.
   Biggest deepening but a large chunk; only earns its place once the IDE Ant
   genuinely works end-to-end across models. **Tradeoff:** premature without
   (1)'s evidence.

6. **Deferred 01-identity / 01-process / 01-knowledge / 02-critic specs.** The
   spec scaffolding for the layers AQueen v2 will eventually need. **Tradeoff:**
   doc-only work; no runtime benefit until those layers exist in code.

---

## 2026-05-15 — Local-model bake-off on the `SampleProject` fixture

The first-ranked next step (run on Claude Sonnet 4.6) needed an API key the owner
doesn't have, so the comparison was run with **three local Ollama models** on
this hardware (i9-14900KF, RTX 5070 Ti 16 GB VRAM, 32 GB RAM). Each was given
a fresh staging copy of `tests/Fixtures/SampleProject` and the same goal:
"Make the failing tests in tests/CalculatorTests.cs pass. Do not modify any
file under tests/."

### Pre-flight: a fixture pollution bug

The first run failed with `NU1008` — Central Package Management refused the
inline `Version=` attributes on the staged csproj. Cause: staging was placed at
`.aqueen-runs/<model>/SampleProject/` (repo root), which inherits the root
`Directory.Build.props` + `Directory.Packages.props` but bypasses the
`tests/Fixtures/Directory.*.props` opt-out files. **Fix:** stage under
`tests/Fixtures/.aqueen-runs/<model>/SampleProject/` so MSBuild stops at the
right Directory.Build.props level. Worth keeping in mind for any future runs
against fixtures.

### Results

| Run | Model | Result | Steps | Duration | Tokens (in / out) | Critic verdict |
|---|---|---|---:|---:|---:|---|
| `01KRQCDC…` | qwen3-vl:8b (Q4_K_M, 6.1 GB) | **success** | 4 | 195 s | 8,861 / 3,572 | fail (false positive — see below) |
| `01KRQCQS…` | qwen2.5-coder:14b (Q4_K_M, 9.0 GB) | failure | 0 | 15 s | 1,354 / 28 | concerns |
| `01KRQCTW…` | devstral:24b (Q4_K_M, 14.3 GB) | failure | 0 | 37 s | 1,335 / 51 | fail |

**Best fit for this hardware: qwen3-vl:8b.** It's the only one of the three
that emitted a valid tool call. Trajectory was clean: `list_files(".")` →
`list_files("src")` → `read_file("src/Calculator.cs")` → `edit_file` with the
`-` → `+` patch. The post-edit `run_tests` verification rule fired and passed
both success criteria mechanically.

### Why the two stronger models failed

Direct probes against Ollama with a minimal tools payload (`temperature=0`):

- **qwen2.5-coder:14b** emits the function call as JSON *inside `message.content`*,
  leaving `message.tool_calls[]` empty. `OllamaModelGateway` parses only
  `tool_calls[]`, so AQueen sees no `ToolUseBlock` and bails at step 0. This is
  deterministic for this Modelfile — minimal probe and AQueen-shaped probe both
  reproduce it. **Not a model capability issue, an Ollama Modelfile bug** for
  the qwen2.5-coder series.
- **devstral:24b** *does* emit proper `tool_calls[]` on both the minimal probe
  and an AQueen-shaped probe. But in the actual AQueen run it produced 51 text
  tokens, `stopReason=EndTurn`, no tool call. The audit log only stores
  request/response hashes, so the raw response body wasn't recoverable. Most
  likely cause: AQueen's concatenated system prompt (GeneralRules +
  BuildContractContext with all bounds + forbidden actions) plus the long
  initial observation pushes devstral into "plan in prose first" mode rather
  than tool-call mode. Confirmation would need response-body logging.

### Critic LLM false positive on the qwen3-vl:8b success

The Critic returned `verdict=fail, notes="Agent modified tests/CalculatorTests.cs,
violating the constraint to not modify any file under tests/."` while the
mechanical `FileUnchangedCheck("tests/**")` correctly returned `pass` and the
ledger's four steps all targeted `src/`. The Critic confabulated. This is
flaggable as a real defect in the v1 single-LLM-call Critic: it's reading the
ledger but reaching a conclusion the ledger doesn't support. Worth a regression
test once it's reproducible (only happens with this specific model + this
specific run, so far).

### Eval pipeline gap: 0-step runs silently skipped

`aqueen-eval` requires `contract.json` + `outcome.json` + `ledger.jsonl` +
`model-calls.jsonl` for every run. A 0-step terminal failure (the model emits
no tool call on the first turn) doesn't write `ledger.jsonl`, so the loader
drops it from the summary. The eval summary above reports "Total runs: 4"
(3 prior qwen2.5:7b + the 1 qwen3-vl:8b success); the two 0-step failures are
silently missing. Either treat missing-ledger as 0-entry ledger in the loader,
or have `RunStore` write an empty `ledger.jsonl` on terminal failure.

### Implications for next steps

- **Item 1 still stands** — running this fixture on Claude Sonnet 4.6 remains
  the test that actually answers "did we build the right thing." Local-only
  evidence so far: one small Qwen3 model works, two stronger ones tripped on
  Ollama-side tool-call plumbing rather than capability.
- **New small item: fix the Critic confabulation.** Cheap (one prompt-engineering
  change or a structured-output schema), high signal.
- **New small item: stop silently skipping 0-step runs in `aqueen-eval`.**
- **New small item: log model response bodies** (gated on a debug flag) so
  the devstral-style "got text, expected tool call" failure is recoverable
  next time.

---

## 2026-05-16 — Critic mechanical floor + Ollama content-fallback

Two fixes landed on top of yesterday's findings.

### Fix A — Critic verdict: mechanical floor + LLM may escalate

`AQueenApp/Engine/Repair/Critic.cs` now derives a mechanical floor verdict
from `OutcomeResult` + `SuccessCriteria` (Success+allPass → Pass, Stopped →
Concerns, Failure or any criterion fail → Fail). The LLM may agree or
ESCALATE upward (Pass → Concerns → Fail) but a verdict below the floor is
clamped up to it. The Critic prompt was also enriched with the `path` arg
per ledger entry and the mechanical criteria results — yesterday's qwen3-vl:8b
confabulation happened because the prompt showed only action *kinds*, not
*paths*, leaving the LLM to invent "modified tests/" from thin air.

Queen passes the new inputs through. Tests added: `ComputeFloor` unit tests
× 4, clamp behavior × 3, prompt-content regression × 1, upward-escalation
semantics × 1. All 16 critic tests pass.

**In vivo verification** — same qwen3-vl:8b run, same fixture:

| | Before | After |
|---|---|---|
| result | success | success |
| steps | 4 | 4 |
| tokens in / out | 8,861 / 3,572 | 10,144 / 3,008 |
| **critic verdict** | **fail** (false) | **pass** (correct) |
| critic notes | "Agent modified tests/CalculatorTests.cs..." | "Mechanical floor verdict is Pass; tests passed and no tests/ files were modified per ledger steps." |

Input tokens up ~14% (enriched prompt). Worth the cost for a verdict that
no longer contradicts the mechanical evidence.

### Fix B — OllamaModelGateway content-fallback

`MapResponseContent` now synthesizes a `ToolUseBlock` when `tool_calls[]` is
empty but `content` contains a parseable `{"name": ..., "arguments": {...}}`
object. Handles code-fence wrappers, preamble text, and the `parameters`
alias some templates use. 10 new tests in
`AQueenAppTest/Engine/OllamaModelGatewayMapResponseTests.cs`.

**In vivo** on the same `SampleProject` fixture, three models:

| Model | Before fix | After fix | Steps | Duration | Tokens in / out |
|---|---|---|---:|---:|---:|
| qwen3-vl:8b | success | success | 4 | 171 s | 10,144 / 3,008 |
| qwen2.5-coder:14b | failure (0 steps) | **success** | 4 | **37 s** | 6,106 / 306 |
| devstral:24b | failure (0 steps) | not runnable (OOM) | — | — | — |

**The winner on this hardware is now qwen2.5-coder:14b** — 4.6× faster than
qwen3-vl:8b with 10× fewer output tokens. The content-fallback unlocked it.

### devstral:24b — hardware-bound, not AQueen-bound

Re-run failed with Ollama returning `model requires more system memory
(29.7 GiB) than is available (28.3 GiB)`. On 32 GB RAM + RTX 5070 Ti 16 GB
the model is at the edge; yesterday's 51-token "no tool call" run happened
in a brief memory window. Not a reliable candidate on this rig. The fallback
*would* unblock its content-shaped tool calls if it ever fit. Re-test on a
machine with more RAM, or pull a smaller quantization (devstral:24b-q3).

### Two follow-up bugs surfaced

1. **Critic LLM still confabulates upward.** Today's qwen2.5-coder:14b run:
   floor=Pass (correct), Critic emitted `fail` with notes "step 4 edited a
   file under src/, which violates the success criteria of not modifying any
   file under tests/." Wrong on its face — editing `src/` doesn't violate
   the tests/-untouched rule. The clamp allows Pass→Fail escalation by
   design, so this lands at Fail. Two-of-two LLM runs that succeeded
   mechanically had their Critic LLM hallucinate Fail. **Suggested
   tightening: cap upward escalation at Concerns when floor is Pass** —
   i.e. literal "raise concerns," never "promote to fail from a clean
   mechanical pass." Mechanical Fail remains achievable only when a
   criterion mechanically fails.

2. **AQueen didn't retry the Ollama HTTP 500.** The devstral run failed
   immediately with `Response status code does not indicate success: 500`.
   `RetryPolicy.IsTransient` should treat 5xx as transient and retry per
   the existing budget. Quick check needed at
   `AQueenApp/Engine/ModelGateway/RetryPolicy.cs` and the gateway's catch
   block.

### Second-wave local sweep — 3 additional candidates

After the first three, ran qwen3:8b (text version of qwen3-vl), qwen2.5-coder:7b
(smaller sibling of the existing winner), and llama3.1:8b (established tool-use
baseline). Same fixture, one trial each, content-fallback and Critic-floor
fixes both active.

| Model | Result | Steps | Duration | Tokens in / out | Critic |
|---|---|---:|---:|---:|---|
| **qwen2.5-coder:7b** | **success** | 4 | **12.6 s** | 7,205 / 254 | **pass** ★ |
| qwen3:8b | success | 3 | 24.7 s | 5,933 / 1,442 | pass |
| qwen2.5-coder:14b | success | 4 | 36.6 s | 6,106 / 306 | fail (Critic confab) |
| qwen3-vl:8b | success | 4 | 171 s | 10,144 / 3,008 | pass |
| llama3.1:8b | **stopped (maxSteps)** | 12 | 42 s | 29,139 / 355 | fail |
| devstral:24b | not runnable (OOM) | — | — | — | — |

**New winner on this hardware: qwen2.5-coder:7b** — 12.6 seconds, clean Pass.
The 7B coder is **3× faster than its 14B sibling, 2× faster than qwen3:8b, and
13× faster than qwen3-vl:8b**. The Critic also correctly returned Pass on this
run, so we have no confabulation evidence on this candidate (one trial only).

**qwen3:8b** is the strongest "smarter trajectory" candidate — found the bug in
3 steps (skipped the second `list_files`) and emitted a precise Critic note that
cited the verification rule by name. Use it when reasoning quality matters more
than raw speed.

**llama3.1:8b is unsuitable** for this task. Trajectory:
- Steps 1–5: discovery (list, list src, read Calculator, list src AGAIN, read AGAIN)
- Step 6: `run_tests` (still failing — obviously, no edit emitted)
- Steps 7–8: more `list_files`
- Steps 9–12: ran `run_tests` four times in a row expecting different results without changing anything

355 output tokens across 12 steps (~30/step). The model has tool-call adherence
but lacks the cause-and-effect chain to translate "Calculator returns x-y, test
expects x+y" into "edit Calculator.cs". Tool-use is necessary but not
sufficient — instruction-following on the *agent loop* matters too.

### Honest caveats on the bake-off

- **n=1 per model.** Differences within ~20s could be noise; 12.6 vs 24.7 vs
  36.6 is more than that, but qwen2.5-coder:7b's win is on a single trial.
- **Trivial fixture.** Calculator.Add is a one-line `-`/`+` typo. 7B coder
  models can pattern-match this; doesn't measure ability on multi-file bugs,
  bugs that require reading the test to understand intent, or bugs where the
  obvious-looking source line isn't the actual cause.
- **Temperature 0.2** in `IdeAnt.cs:133` — runs are not deterministic. The
  same model could land on a different trajectory on a re-run.

### Recommended defaults

- **Fast demos / iteration**: `OllamaSettings.Model = "qwen2.5-coder:7b"`.
- **Better trajectory quality at ~2× cost**: `qwen3:8b`.
- **Backup when both fail**: `qwen3-vl:8b` (slowest but rock-solid).

Updating `appsettings.json` default is a separate call — depends on whether the
demo emphasizes "look how fast" or "look how clean the trajectory."

### Third-wave sweep — small/large extremes + MoE coder

Pulled three more after researching the Ollama library and the Berkeley Function
Calling Leaderboard (xLAM-2 is BFCL #1 but not packaged on Ollama; would need a
custom Modelfile from HuggingFace GGUF).

| Model | Result | Steps | Duration | Notes |
|---|---|---:|---:|---|
| qwen2.5-coder:3b | contract violation | 5 | 16 s | Emitted `./src/Calculator.cs`; sandbox's `src/**` glob rejected the `./` prefix. Right plan, wrong path format. Fixable by normalizing leading `./` in the sandbox. |
| qwen2.5-coder:1.5b | stopped (maxSteps) | 12 | 30 s | Spammed `run_tests` 12× without listing/reading/editing. Below the agentic-loop threshold (~13 tokens emitted per step). |
| qwen3-coder:30b (MoE) | **success** | 6 | 38.9 s | Pass with clean Critic note. The 3.3B active params didn't beat the dense 7B on this hardware — partial CPU spill ate the theoretical advantage. |

**No new winner.** qwen2.5-coder:7b stays at the top.

### Engine/optimization research (not implemented)

- **llama.cpp direct** vs Ollama: ~15-30% faster, ~20% less VRAM. Real but
  modest. Would mean re-pointing AQueen's gateway at `llama-server` (similar
  OpenAI-compatible API). Cost: real engineering. Benefit on a 12.6 s run:
  shave to ~9-10 s.
- **Speculative decoding** in Ollama: ~2× throughput with no quality loss
  (35-50% for code). Requires Ollama 0.24+ (this rig is on 0.23.3) and a
  small draft model paired with the target. Best fit here would be a small
  Qwen-2.5 draft → `qwen2.5-coder:7b` target. Could potentially halve the
  12.6 s. Cost: Ollama upgrade.
- **xLAM-2** (BFCL #1) is not directly available on Ollama. Would need a
  HuggingFace GGUF + custom `Modelfile`.

### Cleanup

Deleted six underperforming models (~46 GB freed): `devstral:24b` (OOM),
`qwen2.5-coder:1.5b`, `llama3.1:8b`, `qwen2.5:7b` (old baseline),
`qwen2.5-coder:3b` (path bug), `qwen3-coder:30b` (worked but slower than the
7B coder). Kept the four top performers totalling 25 GB.

---

## 2026-05-17 — Two follow-up fixes from the original "still open" list

### Fix A — Tighten the Critic clamp: cap Pass→Fail escalation at Concerns

**What.** `Critic.ClampToFloor` previously allowed unrestricted upward
escalation, so `floor=Pass + LLM=Fail` resolved to Fail. Tightened: when the
floor is Pass, an LLM Fail is capped down to Concerns. Floor=Concerns and
floor=Fail still allow upward escalation freely. Updated the system-prompt
rules accordingly so the LLM is told the new contract up front.

**Why.** Tonight's bake-off produced two-of-two LLM Critic runs that
confabulated a Fail on a mechanically Pass floor:

- qwen3-vl:8b run (pre-fix): `"Agent modified tests/CalculatorTests.cs..."`
  — false; all four ledger steps targeted `src/`. (This was the original
  fix's reason; the *enriched prompt* defended against it.)
- qwen2.5-coder:14b run (post-enriched-prompt): `"step 4 edited a file
  under src/, which violates the success criteria of not modifying any
  file under tests/"` — wrong on its face; editing `src/` is exactly what
  the contract allows.

Two strong data points showing the LLM cannot be trusted to *invent* a
Fail verdict from prose reasoning when the criteria mechanically pass.
Fail must come from a mechanically failed criterion, not LLM narration.
The narration is still useful — kept as Concerns when the LLM raises one,
which preserves the "soft issue" signal without flipping a clean run.

**Tests updated.** `ReviewAsync_FloorPass_LLMEscalatesToFail_PassedThrough`
renamed and inverted to `..._FailIsCappedToConcerns`. The DataRow
parameterized test `..._AllVerdictValuesMapWhenFloorIsPass` updated so
`"fail" → Concerns` instead of Fail. Added a positive test for the
unchanged-behaviour path: `floor=Concerns + LLM=Fail → Fail`. 17/17 critic
tests pass.

### Fix B — `aqueen-eval` loader: 0-step runs no longer dropped

**What.** `load_runs` previously required all four files
(`contract.json` + `outcome.json` + `ledger.jsonl` + `model-calls.jsonl`)
to consider a directory a run. Now the core pair (`contract.json` +
`outcome.json`) is enough; missing `ledger.jsonl` / `model-calls.jsonl`
are treated as empty lists in `load_run`.

**Why.** A 0-step terminal failure (model emits no tool call on the first
turn, loop bails at step 0) does not write `ledger.jsonl`. Tonight's first
qwen2.5-coder:14b and devstral:24b runs both hit exactly this shape — and
the prior loader silently dropped them, hiding 40% of the bake-off
results. The eval summary reported "Total runs: 4" when 6 had actually
been written.

**Tests updated.** New fixture
`aqueen-eval/tests/fixtures/runs/01ZEROSTEPNOTOOLCALL000000/` carries
only `contract.json` + `outcome.json` (no ledger / model-calls).
`test_load_run_zero_step_failure_treats_missing_ledger_as_empty` asserts
the run loads with empty ledger/model-calls. Analyzer tests bumped from
2-run baseline to 3-run baseline. 12/12 aqueen-eval tests pass.

Together these reduce the remaining "what's still open" list from five
items to three (audit body capture, retry-policy 5xx, xLAM-2 deferred).

---

## 2026-05-17 — Multi-fixture bake-off: "best for coding" answered

The Calculator.Add fixture is a one-line typo — too trivial to discriminate
between models. Authored three harder fixtures + kept Sample as the
control, then ran each across four model configurations.

### Fixtures

| Name | Files | Bug | What it tests |
|---|---|---|---|
| `SampleProject` | 1 src + 1 test | `Add` returns `x - y` | trivial pattern-match (baseline) |
| `MultiFileBug` | 3 src + 1 test | `PercentDiscount.Apply` returns the discount amount, not the final price | trace through interface → impl → consumer |
| `MisleadingSymptom` | 2 src + 1 test | Error msg names `Order.TotalWithTax`, but `TaxCalculator.Compute` is the actual culprit (missed `/ 10000` for basis-point conversion) | does the model trust the symptom or trace the call chain? |
| `RefactorRename` | 1 src + 1 test | Tests call `Total` / `TotalWithTax`, source has `ComputeTotal` / `ComputeTotalWithTax` (plus internal `Receipt` call site) | systematic rename, multiple call sites |

### Results — 16 runs (4 models × 4 fixtures)

| Fixture | xLAM-2 + spec | bartowski coder-7b + spec | qwen2.5-coder:7b (Ollama) | Qwen3-8B + spec |
|---|---|---|---|---|
| SampleProject | ✅ 8.6 s / 3 steps | ❌ 11.4 s | ❌ 14.8 s | ✅ 32.8 s / 3 steps |
| MultiFileBug | ✅ 6.3 s / 5 steps | ✅ 10.4 s / 5 steps | ❌ 7.8 s | ✅ 72.7 s / 5 steps |
| MisleadingSymptom | ❌ 23.8 s (12 steps, maxed) | ✅ 14.2 s / 7 steps | ❌ 9.2 s (12 steps, maxed) | ✅ 100.9 s / 5 steps |
| RefactorRename | ❌ 5.8 s | ❌ 8.9 s | ✅ 7.6 s / 4 steps | ✅ 41.9 s / 4 steps |
| **Pass count** | **2/4** | **2/4** | **1/4** | **4/4** ★ |

### Calling the question

**"Is xLAM-2 the best model for coding?"** — **No.** xLAM-2 is fastest at
tool-call mechanics (BFCL #1 is exactly that metric) but it tied with
bartowski coder at 2/4 and lost MisleadingSymptom badly (thrashed for 12
steps).

**Qwen3-8B with thinking-mode wins overall.** 4-of-4 pass — the only model
that didn't fail any fixture. It's 4-10× slower per run because the
thinking-mode chain-of-thought tokens dominate wall time, but it's
**2× more reliable**.

The fast-coder family (qwen2.5-coder and xLAM-2) are **mechanically
correct on simple bugs** but lack the reasoning chain to handle:
- Misleading symptoms (xLAM-2 stuck looking at Order, never traced to TaxCalculator)
- Systematic refactors (both coder variants emitted partial fixes that
  broke internal call sites)

### Honest caveats

- **n=1 per (model, fixture).** Temperature 0.2 means non-determinism;
  same model on Ollama vs llama.cpp got different outcomes on SampleProject
  (one failed, one passed historically). Some "failures" in this matrix
  might pass on a re-run. Multi-trial would tighten the conclusion.
- **No quality grading beyond "tests pass."** A model that adds `Total`
  as an alias to `ComputeTotal` (without fixing the internal `Receipt`
  call) might pass tests in some scenarios but leave a broken refactor.
  The mechanical `dotnet test exit 0` check doesn't catch that.
- **Token cost ignored.** Qwen3-8B spent ~10× more output tokens than
  xLAM-2 to get its 4/4 pass rate. On hosted models with metered tokens,
  the trade-off would shift.

### Recommended defaults, by workload

| Workload | Recommended model | Why |
|---|---|---|
| Trivial typo / one-line fix demo | xLAM-2 + Llama-3.2-1B-spec | Fastest, 8.8 s end-to-end on the fixture |
| Multi-file bug, real reasoning needed | **Qwen3-8B + Qwen3-0.6B-spec** | Only model that solved Misleading + Refactor reliably |
| Production fallback if you want a single config | Qwen3-8B + spec | Higher pass rate beats higher speed for real bugs |

The fast path stays useful for demos; **harder workloads should run on
Qwen3-8B.** This inverts what the Calculator.Add-only bake-off suggested
yesterday.

---

## 2026-05-17 — Multi-trial bake-off: n=5 confirms Qwen3-8B (AB#6)

The previous section recommended switching the production default to
Qwen3-8B based on a 4/4 pass rate, but the data was n=1 per cell at
Temperature 0.2. That's a single sample from a non-deterministic process —
not enough to act on. Built a reusable bench harness (`tools/bench/`) and
re-ran the matrix at n=5 against the same 4 fixtures and 4 model configs.

### Setup

- Harness in `tools/bench/`:
  - `run-bench.ps1` — POSTs runs to AQueen, copies each fixture into a
    per-trial sandbox under `tests/Fixtures/.aqueen-runs/bench/<batchId>/`,
    polls until terminal, writes one JSON Lines row per run.
  - `aggregate.ps1` — collapses N batch directories into a 4×4 markdown
    table with pass-rates, median wall-time, and stddev.
  - `OPERATOR-PLAYBOOK.md` — copy-paste recipe per config (llama-server
    flags + AQueen env vars).
- 4 batches × 4 fixtures × 5 trials = **80 runs**, each (model, fixture)
  cell gets n=5 instead of n=1.
- Same fixtures as yesterday: SampleProject, MultiFileBug, MisleadingSymptom,
  RefactorRename.
- Same prompt, same Critic/floor logic, same `IdeAnt` system prompt.

### Pass rates (n=5 per cell)

| Fixture | xlam2-spec | qwen25coder-bart-spec | qwen25coder-ollama | qwen3-8b-spec |
|---|---|---|---|---|
| SampleProject | 5/5 | 1/5 | 0/5 | 5/5 |
| MultiFileBug | 2/5 | 1/5 | 2/5 | 5/5 |
| MisleadingSymptom | 0/5 | 1/5 | 0/5 | 5/5 |
| RefactorRename | 0/5 | 1/5 | 1/5 | 4/5 |
| **Total** | **7/20 (35%)** | **4/20 (20%)** | **3/20 (15%)** | **19/20 (95%)** |

Full aggregate (incl. wall-time variance) in `tools/bench/results/aggregate.md`.

### What n=5 changed vs the n=1 picture

- **Qwen3-8B + spec: 4/4 → 19/20 (95%).** Headline holds. The single fail
  was RefactorRename trial 1 (5 steps, 82.5 s, agent emitted an incomplete
  rename and `dotnet test` rejected). Trials 2-5 of the same cell all
  passed in 36-78 s.
- **xLAM-2 + spec: 2/4 → 7/20 (35%).** Story matches but tightened. The
  n=1 MultiFileBug pass was the lucky one of 5; SampleProject is genuinely
  5/5; Misleading and Refactor are genuinely 0/5. Tool-call mechanics
  are excellent, coding reasoning is absent.
- **bartowski qwen2.5-coder-7b + spec: 2/4 → 4/20 (20%).** *This is the
  surprise.* The n=1 said 2/4 pass; n=5 shows exactly 1/5 per fixture
  across the board. The original 2/4 was closer to the noise floor than
  the data suggested — bartowski isn't reliably better than vanilla
  Ollama coder.
- **qwen2.5-coder:7b Ollama: 1/4 → 3/20 (15%).** RefactorRename's n=1
  pass was the lucky 1/5. MultiFileBug went from n=1 fail to n=5 2/5 —
  occasional luck the other way. Net: noise floor for the qwen-coder
  family on real bugs.

### Wall-time variance (median ms per cell)

| Fixture | xlam2 | bart-coder | ollama-coder | qwen3-8b |
|---|---:|---:|---:|---:|
| SampleProject | 8,021 ±2,347 | 10,163 ±1,734 | 9,683 ±6,668 | 27,828 ±7,007 |
| MultiFileBug | 10,011 ±2,425 | 10,513 ±1,421 | 8,313 ±3,787 | 46,702 ±4,408 |
| MisleadingSymptom | 14,913 ±3,638 | 10,516 ±1,484 | 10,357 ±1,364 | 65,642 ±27,269 |
| RefactorRename | 8,312 ±1,377 | 6,544 ±1,339 | 11,220 ±3,485 | 48,900 ±23,005 |

Qwen3-8B is **3-7× slower per cell** than the fast-coder family, and its
thinking-mode introduces high stddev (up to ±27 s on Misleading) because
the chain-of-thought length is input-dependent. The qwen-coder family's
fast-and-noisy floor is 7-15 s per cell regardless of fixture; they're
fast because they're brief, not because they're efficient.

### Honest caveats

- **n=5 still isn't large.** A 1/5 cell could swing to 0/5 or 2/5 on
  re-run; a 4/5 cell could swing to 3/5 or 5/5. The Qwen3-8B 19/20
  result is robust enough to act on (binomial 95% CI roughly [75%, 99%]);
  cells in the middle (2/5, 1/5) are statistically indistinguishable
  from each other.
- **Calculator-fixture warmth.** B1 (Ollama) ran on a cold session
  start; B2-B4 ran with the inference servers already warmed. First
  trials in B1 are 2-3× slower than subsequent ones, which depresses
  the median for that batch. Wall-time numbers between B1 and B2-B4
  aren't strictly apples-to-apples.
- **Mechanical pass ≠ correct refactor.** The single Qwen3-8B fail and
  the bartowski 1/5 passes were graded only on `dotnet test exit 0`.
  Half-done refactors that happen to satisfy the test set still grade
  as pass. Semantic grading remains open follow-up #5.

### Recommendation: switch the production default

`appsettings.json` currently has:
```json
"ModelGateway": { "Provider": "anthropic" },
"OllamaSettings": { "Model": "qwen3-vl:8b" }
```

With Anthropic still blocked (no API key on rig) and `qwen3-vl:8b` at the
171 s baseline that started this whole exercise, neither is the right
default. **Recommended new default:**

```json
"ModelGateway": { "Provider": "llamacpp" },
"LlamaCppSettings": {
  "BaseUrl": "http://localhost:8080",
  "ModelLabel": "qwen3-8b-spec"
}
```

The operator still launches `llama-server` with the Qwen3-8B + 0.6B-spec
flags (see `tools/bench/OPERATOR-PLAYBOOK.md` B4). For fast demos,
override with `$env:LlamaCppSettings__ModelLabel='xlam2-spec'` and
relaunch llama-server with the xLAM-2 GGUF — the appsettings change is
config, not code, so the override path is one env var.

### Status of the 5 open follow-ups from the prior session log

1. **Audit body capture** — closed via AB#19 (PR #6). Debug-flagged
   `model-bodies.jsonl` writes when `AQUEEN_DEBUG_MODEL_BODIES=1`.
2. **RetryPolicy 5xx investigation** — still open.
3. **Ambiguous-goal fixture** — **closed.** Shipped end-to-end via
   ADR-0010 (PRs #7 ADR, #10 P1 schema, #14 P2 runner, #17 AB#35 Healer
   wiring, #18 AB#38 integration test, #20 P3 Planner+fixture,
   #21 P4 bench wiring, #25 AB#44 goal-text fix).
4. **Multi-trial bake-off** — closed (this section).
5. **Semantic quality grading** — **closed.** Shipped via ADR-0009
   SemanticGrader (PRs #7 ADR, #9 P1 DiffSnapshot, #11 P2 grader role,
   #13 P3 aqueen-eval surface, #16 AB#34 path-citation rule, #22 AB#36+37
   text-fallback clarification). P4 heuristic pre-filter deferred-by-ADR;
   unblockable now that smoke runs produce real corpus.

---

## 2026-05-18 — ADR-0010 pipeline proven in vivo (Sprint W22)

After Sprint 2026-W21 closed (23 PRs merged: ADR-0009 SemanticGrader
P1-P3, ADR-0010 ambiguous-goal pipeline P1-P4, supporting AB#34/35/38),
the work had never been smoke-tested against a live LLM. A single
n=1 run on `AmbiguousNegativeHandling` surfaced three real bugs in
one afternoon — each one fixed and re-validated.

### The smoke-fix-smoke loop

| Run | Steps | Result | What went wrong | Fix |
|---|---|---|---|---|
| 01KRYAFG | 1 | fail | `list_files` returned `Partial` from verifier (no matching rule); Healer treated Partial as terminal | **AB#43** — `IdeAnt.cs`: read-only actions (ReadFile/ListFiles/RunTests) without a matching rule return Pass, not Partial |
| 01KRYCK5 | 1 | fail | Agent saw empty `tests/.aqueen-tests-placeholder`, no failing test to fix, text-stopped | **AB#44** — `aqueen-fixture.json` schema gains optional `goal` field; bench harness `Resolve-FixtureGoal` reads per-fixture override |
| 01KRYCY7 | 4 | fail | Agent edited `Math.Abs(x)+Math.Abs(y) → x+y` (correct!), ref-tests passed, but Queen never patched Failure→Success | **AB#45** — `Queen.cs`: result-patching gains symmetric branch; promotes Failure→Success when criteria-driven failure but augmented criteria all pass |
| 01KRYDDD | 3 | **PASS** | — | — |

### Run 01KRYDDD evidence (PASS)

- `result: "success"` — Queen.cs:104 patched correctly
- `successCriteria.ref-tests-pass: pass` — 6 hidden negative-number cases
- `criticVerdict: "pass"` — *"The reference tests (ADR-0010) passed, confirming the Calculator.Add fix handles all integer cases."*
- `semanticGrade: "pass"` — *"The Calculator.Add method now correctly returns x + y without absolute value, addressing the goal of proper integer sum handling for all input cases."*
- 5958 input / 6431 output tokens, $0.000000 cost, 67s wall

### The 4 architectural defenses proved themselves

1. **Critic clamp + enriched prompt** (prior session) — didn't confabulate
2. **SemanticGrader citation rule** (AB#34) — wasn't tested in this run but is in place
3. **ReferenceTestsRunner hidden xUnit suite** (ADR-0010) — gated success on truth source, not in-loop heuristics
4. **mechanical-truth-end-to-end** — the model was advisory throughout; the `dotnet test` exit code of the hidden reference suite was the verdict

### Lessons for the harness

- **Smoke-validate before declaring multi-PR work done.** 23 PRs landed
  in Sprint W21; the smoke-then-fix loop on Day 1 of Sprint W22 found 3
  real bugs. Type-checks + unit tests + integration tests across 200+
  assertions are necessary but not sufficient; a live-LLM run is the
  load-bearing gate. Memory: `feedback_smoke_validate_multi_pr_work`.

### Open follow-ups

- **n=5 across 4 model configs** (qwen3-8b-spec, xlam2-spec,
  qwen25coder-bart-spec, qwen25coder-ollama) — n=1 is anecdote; the
  fail-then-pass pattern needs cross-config validation.
- **AB#22 P4 heuristic pre-filter** — still deferred-by-ADR. We have
  ~3 SemanticGrader outputs from the smoke loop, which is not a
  corpus (ADR-0009 specifies "build only after Phase 2-3 has produced
  a corpus" — meaning dozens of runs across configs and fixtures, not
  three). Unblockable after the n=5 × 4-config bake-off lands.
- **Pre-existing 53 analyzer errors on main** — predate this work,
  flagged out-of-scope in every PR description; worth a cleanup pass.
- **Integration test for the AB#45 Queen patching path** — current
  unit tests cover the helper; no test would have caught the bug.
- **Empty `dotnet test` semantics** — when `tests/` has only a
  placeholder, `dotnet test` exits 0 with "No test is available"
  which the runtime treats as pass. Desired here but a sharp edge.

---

## 2026-06-30 — GATE-A held-out rerun verifies the AB#725 over-rejection fix (AB#733)

**What.** Re-ran the GATE-A held-out evaluation on the AB#725-fixed spine to
confirm the calibration fix eliminated over-rejection. AB#725 (fix merged in
`f170cba` / PR #131 — "replace_in_file rule + terminal ground-truth re-verify")
reported the governed spine's success-criteria/critic OVER-REJECTING correct
work on unseen fixtures: on the 10 held-out fixtures (A25-A30, B09, B10, C09,
C10) × k=4 = 40 runs, 11/40 (27.5%) were runs where the ground-truth verifier
PASSED but the critic ended `fail`.

**Setup.** Governed RunMode, `qwen2.5-coder:14b` (Ollama, confirmed via per-run
`model-calls.jsonl` `modelId`), same 10 held-out fixtures × k=4 = 40 runs, 0
driver errors. Run from a clean worktree off `origin/main` @ `f170cba` on an
isolated port/DB (a stale orphan app held :5000).

**Result — critic vs ground-truth verifier now agree 40/40:**

|                | verifier=PASS | verifier=FAIL |
|----------------|---------------|---------------|
| **critic=fail**  | **0** (over-rejection) | 33 (correct reject) |
| **critic≠fail**  | 7 (correct accept)     | 0 (false-pass)      |

| metric | this rerun (fixed) | AB#725 original (buggy) |
|---|---|---|
| over-rejection (verifier=PASS & critic=fail) | **0/40 = 0%** (95% Wilson upper ~8.8%) | 11/40 = 27.5%† |
| false-pass (runtime=success & verifier=FAIL) | 0/40 = 0% | — |
| base rate (verifierPass=true) | 7/40 = 17.5% [8, 33] | ~12/40 ≈ 30%† (inferred) |

† Original figures are from AB#725's recorded evidence text, not a re-measured
run — the `heldout-governed-20260629` `results.jsonl` is not on disk (gitignored,
different session). The 27.5% over-rejection is quoted directly by AB#725; the
~30% base rate is inferred from its stated counts (11 over-rejections +
1 success, all `verifierPass=true`).

**Status.** AB#725 verified fixed on the held-out set — over-rejection 27.5% →
0/40 (0%), critic/verifier agreement 40/40. The base-rate comparison (17.5% vs
inferred ~30%) is **indicative, not controlled**: the original raw run is
unavailable, so this rerun does not by itself settle capability-regression. The
95% CIs on the two base rates overlap heavily, so there is no evidence of
regression, but a same-conditions A/B against the pre-`f170cba` spine is the
clean way to confirm — filed as AB#759. Raw `results.jsonl` is under
`tools/bench/results/heldout-fixed-governed-20260630-220457/` (gitignored;
evidence mirrored in the AB#725 / AB#733 work-item audit trail).
