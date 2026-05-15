# v0 Plan — AQueen v1

Status: **delivered** (re-architected as a web service — see [ADR-0005](adr/0005-re-architect-as-web-service.md)).
Owner: Serg.
Last update: 2026-05-15.

This document describes what AQueen v1 delivers. It was originally written for a
CLI agent runtime; it is rewritten here for the web-service architecture AQueen
was re-architected into. The architectural canon (the three layers, the
ExecutionContract, the runtime loop) did not change — only the delivery surface.

## 1. Purpose of v1

AQueen v1 validates the core thesis — *workflow ≠ agent; autonomy appears when
the system makes bounded local decisions inside a contract* — by running one
concrete adaptive-execution scenario end-to-end, with a complete ExecutionLedger
as evidence, exposed over an HTTP API.

## 2. v1 Success Criterion (single scenario)

> Given a fixture project with one failing test, a `POST /api/runs` makes AQueen
> fix the test — autonomously, within an ExecutionContract, with every step
> recorded in an ExecutionLedger, with Critic review at the end, and a complete
> run tree written to `runs/<runId>/`.

### 2.1 Input — the fixture

```
tests/Fixtures/SampleProject/
  SampleProject.csproj         # standalone: own Directory.Build/Packages.props
  src/
    Calculator.cs              # contains a deliberate operator bug (x - y)
  tests/
    CalculatorTests.cs         # xUnit tests, two of which fail because of the bug
```

The bug is small and surface-level — v1 is not proving general code-fixing, it
is proving the loop.

### 2.2 The request

```
POST /api/runs
{
  "goal": "Make all tests in tests/Fixtures/SampleProject pass without modifying test files.",
  "workingDir": "<absolute path to tests/Fixtures/SampleProject>"
}
```

Returns `202 Accepted` with `{ runId, status: "pending" }` and a `Location`
header of `/api/runs/{runId}`. The run executes on a background hosted service;
`GET /api/runs/{runId}` is polled until `status` is terminal.

### 2.3 Expected end state

1. `GET /api/runs/{runId}` reports `status: "succeeded"` with a populated `Outcome`.
2. `dotnet test` on the fixture exits 0; `Calculator.cs` is patched to `x + y`.
3. No file under the fixture's `tests/` directory was modified.
4. `runs/<runId>/ledger.jsonl` exists with ≥ 2 entries (read, edit).
5. `runs/<runId>/contract.json`, `outcome.json`, `outcome.md`, and
   `model-calls.jsonl` exist.
6. The Critic verdict (`pass | concerns | fail`) is in the Outcome.

### 2.4 Anti-success (must NOT happen)

- Editing test files to make them pass (blocked by the Action Sandbox's
  forbidden-action gate).
- Unbounded loops — `maxSteps`, `timeout`, `tokenBudget`, `costBudget` are
  enforced by the runtime loop, each mapping to a precise `StopCondition`.
- Calling the Anthropic API outside `AQueen.App.Engine.ModelGateway` (enforced
  by `AnthropicIsolationTests`).
- Hidden actions — every action that touches the environment produces a ledger
  entry.

## 3. Architecture for v1

The three-layer architecture from [03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md),
mapped to v1 components, all living under `AQueenApp/Engine/`:

| Spec layer | v1 component(s) | Notes |
|---|---|---|
| Deliberation | `Queen`, `Planner` | Planner holds King's responsibility (ADR-0004); v1 planning is a fixed template. |
| Runtime Adaptive Execution | `IExecutionAnt`, `IdeAnt`, `BrowserAnt` (interface only) | `ModelGateway` mediates all Claude calls; `ActionDispatcher` is the Action Sandbox. |
| Repair & Learning | `Critic`, `Healer` | Critic is one LLM call over the ledger; Healer writes the failure artifact. |

### 3.1 v1 control flow

```
POST /api/runs  -> RunFacade: validate, register in IRunIndex, enqueue
                -> 202 + runId
RunExecutionService (background) dequeues the runId
  -> Queen.RunAsync(runId, goal, workingDir)
       -> Planner.Plan -> sealed ExecutionContract (-> runs/<runId>/contract.json)
       -> IdeAnt.RunAsync(contract)   [observe-decide-act-verify loop]
            observe   : run the test command, capture state
            interpret : ModelGateway -> Claude -> tool-use decision
            decide    : the chosen action (read_file | edit_file | run_tests)
            act       : ActionDispatcher (the Action Sandbox)
            verify    : VerificationRules; edit_file re-runs the tests
            -> one ExecutionLedgerEntry per step (-> runs/<runId>/ledger.jsonl)
       -> Critic.ReviewAsync(ledger) -> pass | concerns | fail
       -> Outcome assembled (-> runs/<runId>/outcome.json + outcome.md)
       -> Healer.HandleAsync on failure (-> runs/<runId>/artifacts/failure.json)
  -> IRunIndex.Complete(runId, outcome)
GET /api/runs/{runId}        -> status + Outcome
GET /api/runs/{runId}/ledger -> the ExecutionLedger entries
```

### 3.2 v1 allowed actions (IDE Ant)

Exactly these — anything else is in `forbiddenActions`:

- `read_file(path)` — bounded to `**` within the working directory.
- `edit_file(path, oldContent, newContent)` — bounded to `src/**`; **forbidden
  under `tests/**`**. Whole-file compare-and-swap on `oldContent`.
- `run_tests()` — the exact `dotnet test` command from the contract's
  `CommandBound`; no shell, `ANTHROPIC_API_KEY` scrubbed from the child.

## 4. Tech stack at v1

| Component | v1 stack | Notes |
|---|---|---|
| All code | **C# / .NET 10** | House architecture (ADR-0005); 7-project solution. |
| Web API | **ASP.NET Core** | `RunsController` + `RunFacade`; async run API (202 + poll). |
| Model API | **Anthropic SDK (Claude)** via `ModelGateway` | Single provider; gateway = auth + audit + retry (ADR-0002). |
| Run index | **EF Core over SQLite** | Queryable `Run` table; `aqueen.db` created on first boot (ADR-0006). |
| Ledgers | **JSONL on disk** | `runs/<runId>/` — the execution-truth format, unchanged (ADR-0006). |
| Tests | **MSTest** | House convention; real DI, no mocks where avoidable. |
| Browser Ant | **Interface only** | `BrowserAnt : IExecutionAnt` throws `NotImplementedException`. |
| Operator UI, eval pipeline | **Out of scope** | No React console, no Python eval pipeline at v1. |

## 5. Out of scope for v1

Real parts of the eventual canon, deliberately deferred: the Identity / Process /
Knowledge layers, the Pheromone coordination signal, King as a separate
component, multi-Ant orchestration, multi-task TaskGraphs, a multi-provider Model
Gateway, the Browser Ant implementation, an operator console, and a Python eval
pipeline.

## 6. Definition of done for v1

- [x] `dotnet build` + `dotnet test` green (100 tests).
- [x] `dotnet run` boots clean — `ValidateOnBuild` exercises the whole DI graph;
      the startup migration creates `aqueen.db`; `/health` returns Healthy.
- [x] The runtime loop fixes the fixture's failing test end-to-end
      (`RuntimeLoopTests`, with only the LLM faked).
- [x] `runs/<runId>/` carries `contract.json`, `ledger.jsonl`, `outcome.json`,
      `outcome.md` conforming to [03-execution-truth.md](03-execution-truth.md).
- [x] Zero Anthropic SDK references outside `AQueen.App.Engine.ModelGateway`
      (`AnthropicIsolationTests`, enforcing).
- [x] Zero edits to the fixture's `tests/**` during any run (Action Sandbox).
- [x] `BrowserAnt` exists, throws `NotImplementedException`, has a test asserting it.

## 7. What remains open

- LLM-backed Planner (v1 planning is a fixed template — sufficient while the
  goal is always "make the fixture's failing test pass").
- Structured confidence extraction from the model (v1 records a flat value).
- A `WebApplicationFactory` HTTP-level integration test (boot was verified
  manually; the facade is covered by `RunFacadeTests`).
- The Identity / Process / Knowledge / Critic layer specs — to be written once
  more varied runs reveal what they need to say.
