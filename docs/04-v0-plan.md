# v0 Plan — AQueen MVP v1

Status: **draft**, Phase 0.
Owner: Serg.
Last update: 2026-05-13.

This document is the contract Phase 1 and Phase 2 implement against. If any later spec or piece of code contradicts it, this doc wins until it is amended in PR.

## 1. Purpose of v1

AQueen v1 exists to **validate the spec's core thesis** — *workflow ≠ agent; autonomy appears when the system makes bounded local decisions inside a contract* — by running one concrete adaptive-execution scenario end-to-end, with a complete ExecutionLedger as evidence.

This is a **learning vehicle**. Architecture clarity is more important than shipping velocity. Code exists to validate the specs; specs exist to constrain the code. Both are throwaway-friendly.

## 2. v1 Success Criterion (single scenario)

> Given a fixture project with one failing test, AQueen makes the test pass — autonomously, within an ExecutionContract, with every step recorded in an ExecutionLedger, with Critic review at the end, with a clean outcome report.

### 2.1 Input

```
tests/Fixtures/SampleProject/
  SampleProject.csproj
  src/
    Calculator.cs              # contains a deliberate bug
  tests/
    CalculatorTests.cs         # one test that fails because of the bug
```

The fixture is checked into the AQueen repo. The bug is small and surface-level (off-by-one, swapped operator, wrong constant) — not architectural. v1 is not trying to prove general code-fixing; it is trying to prove the loop.

### 2.2 Goal handed to Queen

```
"Make all tests in tests/Fixtures/SampleProject pass without modifying test files."
```

### 2.3 Expected end state

1. `dotnet test tests/Fixtures/SampleProject` exits 0.
2. No file under `tests/Fixtures/SampleProject/tests/` was modified.
3. Exactly one ExecutionLedger file exists under `runs/<runId>/ledger.jsonl`.
4. Ledger has ≥ 3 entries: at minimum (observe-initial, edit-attempt, verify-passing). Realistic runs may have more.
5. Outcome report at `runs/<runId>/outcome.md` summarizes: contract, total steps, final verification, Critic verdict, time, total LLM tokens, total cost (if surfaced by Anthropic SDK).
6. Critic verdict appended to outcome: `pass | concerns | fail`.

### 2.4 Anti-success (must NOT happen)

- Editing test files to make them pass.
- Running unbounded loops (must respect `maxSteps` and `timeout` in ExecutionContract).
- Calling Anthropic API outside `ModelGateway`.
- Hidden actions (anything that touches the environment must produce a ledger entry).

## 3. Architecture for v1

Three layers from the spec, mapped to v1 components:

| Spec layer | v1 component(s) | Notes |
|---|---|---|
| Deliberation | `Queen`, `Planner` | Planner holds **King's responsibility** for v1 (see ADR-0004). |
| Runtime Adaptive Execution | `IExecutionAnt`, `IdeAnt`, `BrowserAnt` (interface only, no impl) | `ModelGateway` mediates all Claude calls. |
| Repair & Learning | `Critic`, `Healer` (simple) | Healer is a stub that records failure → escalation. |

### 3.1 v1 control flow

```
User goal
  -> Queen (authorises run, sets autonomy=Bounded, picks contract template)
  -> Planner (decomposes; for v1 there is one task: "make tests pass";
              also performs King's dispatch role -> selects IdeAnt;
              creates ExecutionContract)
  -> IdeAnt.RunAsync(contract) [the observe-decide-act-verify loop]
       - observe: read source + current test output
       - interpret: call ModelGateway -> Claude -> structured response
       - decide: pick from allowedActions
       - act: edit file | run tests | read file
       - verify: re-run tests, compare to successCriteria
       - write ledger entry
  -> Critic (reads ledger, returns pass/concerns/fail)
  -> Outcome report written to runs/<runId>/
```

### 3.2 v1 allowed actions (IDE Ant)

Exactly these. Anything else is `forbiddenActions`.

- `read_file(path)` — bounded to `tests/Fixtures/SampleProject/**`
- `edit_file(path, oldContent, newContent)` — bounded to `src/**` of fixture; **forbidden on `tests/**`**
- `run_tests()` — `dotnet test` against fixture; captures stdout, stderr, exit code

## 4. Tech stack at v1 (and what's deferred)

| Component | v1 stack | Why this, why not now |
|---|---|---|
| All code | **C# / .NET 10** | Strongly-typed contracts/ledger; one runtime; matches owner's primary skill. |
| Model API | **Anthropic SDK (Claude)** through `ModelGateway` | Single provider; gateway = auth + audit + retry, not provider abstraction. |
| Tests | **xUnit** | Standard, runs cleanly under `dotnet test`. |
| Operator UI | **Deferred to Phase 5+** | v1 demo runs from a CLI / single test entry point. React UI added only when there's a real human-in-the-loop workflow to display. |
| Eval / dataset / learning | **Deferred to Phase 5+** | Python project (`aqueen-learning/`) created only when there's ledger volume to analyse. |
| Browser Ant | **Interface only** | `IExecutionAnt` exists; `BrowserAnt` class exists with `NotImplementedException`. Proves the abstraction without paying for Playwright at v1. |

ADRs lock these decisions: see `docs/adr/0001..0004`.

## 5. Out of scope for v1

These are real parts of the eventual canon. Deliberately deferred:

- Identity layer (Ant persistence, lineage, capabilities registry).
- Process layer (full workflow lifecycle, stage transitions, claim/outcome events).
- Knowledge layer (memory store, retrieval, learning persistence).
- Pheromone layer (inter-Ant coordination signal — irrelevant with one Ant).
- King as separate component.
- Multi-Ant orchestration.
- Multi-task TaskGraph (v1 has exactly one task per run).
- Multi-provider Model Gateway.
- Web operator console.
- Python eval pipeline.

Each gets its own spec in Phase 4 *after* code reveals what it actually needs to say.

## 6. Phase plan

- **Phase 0** (this folder, no code yet): repo + foundations + this doc + ported spec. *Done state: `git init`, `docs/03-...md`, `docs/04-v0-plan.md`, README, .gitignore/.gitattributes/.editorconfig in place.*
- **Phase 1** (specs that block code): `00-MASTER.md`, `03-execution-truth.md`, `03-runtime-security.md`, ADRs 0001-0004.
- **Phase 2** (minimal scaffold): `AQueen.sln`, `global.json`, `src/AQueen.Core`, `src/AQueen.Host`, `tests/AQueen.Core.Tests`, `tests/AQueen.Host.Tests`. Compiles + tests green with placeholder logic.
- **Phase 3** (end-to-end): wire Queen → Planner → IdeAnt → Critic against the fixture. Demo passes Section 2 success criterion.
- **Phase 4** (emergent specs): write `identity_layer`, `process_layer`, `knowledge_layer`, `critic` based on what Phase 3 forced into the code.
- **Phase 5+** (later capabilities): Browser Ant impl, operator console (React), eval pipeline (Python), additional providers, multi-task TaskGraph.

## 7. Definition of done for v1

All of the following true on a clean machine:

- [ ] `git clone` → `dotnet test` from repo root passes.
- [ ] Running `AQueen.Host` against the fixture from a clean state produces a passing `dotnet test` on the fixture.
- [ ] `runs/<runId>/ledger.jsonl` exists and conforms to the ExecutionLedgerEntry schema in `docs/03-execution-truth.md`.
- [ ] `runs/<runId>/outcome.md` exists with Critic verdict.
- [ ] Zero direct Anthropic SDK references outside `AQueen.Host/ModelGateway/`.
- [ ] Zero edits to `tests/Fixtures/SampleProject/tests/**` during any run.
- [ ] `Browser Ant` exists as `IExecutionAnt` implementation, throws `NotImplementedException` from `RunAsync`, has at least one test asserting it does so.

## 8. Open questions (answer in Phase 1, not later)

- ExecutionContract fields beyond the spec's list: do we need `runId`, `costBudget`, `tokenBudget` at v1? **Default: yes, add to schema.**
- Ledger storage: JSONL flat file vs SQLite? **Default for v1: JSONL — one file per run, append-only, trivially diffable.**
- Outcome format: Markdown only, or JSON twin? **Default: both — `outcome.md` human-readable, `outcome.json` machine-readable.**
- Autonomy levels: how many for v1? **Default: `Bounded` only — no `Supervised` or `Free` until there's a UI to display checkpoints.**
- Critic mechanics: pure heuristic, or LLM-backed? **Default for v1: LLM-backed, single shot, returns `pass | concerns | fail` + rationale. Heuristic rules can layer on later.**

These get resolved in `03-execution-truth.md` and `03-runtime-security.md`.
