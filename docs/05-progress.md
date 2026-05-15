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
