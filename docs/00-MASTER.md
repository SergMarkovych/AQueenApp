# AQueen — Master Index

> Single entry point to the canon. Start here.

Status: **Phase 1** (spec foundations). Code lands in Phase 2.

---

## 1. What AQueen is

AQueen is a from-scratch implementation of the **Ant Queen** architecture — a three-layer agent runtime that separates workflow orchestration from runtime agent behavior.

The thesis being validated: **autonomy is bounded local decisions during execution under an explicit contract**, not retry-on-failure orchestration. Planner + Healer is a self-improving workflow; autonomy only appears when the system observes the environment and decides what to do next under success criteria it cannot unilaterally rewrite.

AQueen is a **learning vehicle** ([04-v0-plan.md §1](04-v0-plan.md#1-purpose-of-v1)). Specs are the artifact; code exists to validate the specs; both are throwaway-friendly.

## 2. The three layers

```
+-------------------------------------------------------------+
|  Deliberation Layer                                         |
|    Queen  ->  Planner  ->  Critic  ->  TaskGraph            |
|    (thinking, planning, decomposition, success criteria)    |
+-------------------------------------------------------------+
                          |
                          v   ExecutionContract (sealed, immutable)
                          |
+-------------------------------------------------------------+
|  Runtime Adaptive Execution Layer                           |
|    Execution Ant  <->  Environment                          |
|    observe -> interpret -> decide -> act -> verify -> loop  |
|    (local, bounded, fast; writes ExecutionLedger)           |
+-------------------------------------------------------------+
                          |
                          v   ExecutionLedger (append-only)
                          |
+-------------------------------------------------------------+
|  Repair & Learning Layer                                    |
|    Critic  ->  Healer  ->  Memory / Process Improvement     |
|    (post-action; failure analysis; learning candidates)     |
+-------------------------------------------------------------+
```

Cross-cutting: **Model Gateway** mediates every LLM call from every layer. **Action Sandbox** sits at the Ant boundary inside the runtime layer.

## 3. Roles

The spec defines six roles. At v1, King's responsibility is folded into Planner (see [ADR-0004](adr/0004-king-folded-into-planner-at-v1.md)) — the role exists in docs, not in code.

| Role | v1 code? | Responsibility |
|---|---|---|
| **Queen** | yes (`AQueen.Host.Queen`) | Governance; authorises runs; sets autonomy level; approves policy envelope. Does not micromanage. |
| **King** | **no** (folded into Planner at v1) | Dispatcher: workflow-mode vs adaptive-mode per step; constructs ExecutionContract; assigns the Execution Ant. |
| **Planner** | yes (`AQueen.Host.Planner`) | Goal interpretation; task decomposition; success-criteria definition. At v1 also carries King's dispatch responsibility. |
| **Execution Ant** | yes — `IdeAnt` at v1; `BrowserAnt` is `NotImplementedException` | Runs the observe-decide-act-verify loop inside the contract; writes the ledger. |
| **Critic** | yes (`AQueen.Host.Critic`) | Pre-run contract review (when required); post-run ledger review; verdict `pass / concerns / fail`. |
| **Healer** | yes, minimal (`AQueen.Host.Healer`) | Post-failure analysis; proposes learning candidates. v1 implementation records the failure but does not auto-rewrite. |

## 4. Canon index

Phase 1 — specs that block code:

| File | Status | Purpose |
|---|---|---|
| [00-MASTER.md](00-MASTER.md) | Phase 1, draft | This document. |
| [01-identity-layer.md](01-identity-layer.md) | **deferred to Phase 4** | What an Ant *is* — persistence, capabilities, lineage. |
| [01-process-layer.md](01-process-layer.md) | **deferred to Phase 4** | Full workflow lifecycle, stage transitions, claim/outcome events. |
| [01-knowledge-layer.md](01-knowledge-layer.md) | **deferred to Phase 4** | Memory store, retrieval, learning persistence. |
| [02-critic.md](02-critic.md) | **deferred to Phase 4** | Critic review heuristics. |
| [02-pheromone.md](02-pheromone.md) | **deferred indefinitely** | Inter-Ant coordination. v1 has one Ant; not needed. |
| [03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) | **done** (ported from docx) | Canonical architectural spec — three layers, ExecutionContract, runtime loop, safety rules. |
| [03-execution-truth.md](03-execution-truth.md) | **done** | Typed schemas: `ExecutionContract`, `ExecutionLedgerEntry`, `FailureHandling`, `Outcome`. JSONL storage at `runs/<runId>/`. |
| [03-runtime-security.md](03-runtime-security.md) | **done** | Model Gateway surface, Anthropic SDK translation, prompt caching, secret broker, audit log, retry policy, Action Sandbox enforcement. |
| [04-v0-plan.md](04-v0-plan.md) | **done** | What v1 ships: failing-test → passing-test demo against a fixture; .NET 10 only; Claude only; phase plan. |

Specs marked "deferred to Phase 4" become real **only after** Phase 3 code reveals what they need to say. They are not pre-written placeholders.

## 5. ADR index

| ADR | Status | Decision |
|---|---|---|
| [0001](adr/0001-dotnet-10-only-at-v1.md) | Accepted | .NET 10 only at v1; Python and React deferred. |
| [0002](adr/0002-claude-only-via-anthropic-sdk.md) | Accepted | Claude-only via Anthropic .NET SDK; ModelGateway is auth+audit+retry, not provider abstraction. |
| [0003](adr/0003-markdown-specs-co-located.md) | Accepted | Markdown specs co-located with code; `.docx` originals remain as historical reference. |
| [0004](adr/0004-king-folded-into-planner-at-v1.md) | Accepted | King folded into Planner; extraction triggers documented. |

## 6. Implementation phases

| Phase | Output | Status |
|---|---|---|
| 0 — Foundations | Repo scaffolding, ported spec, v0-plan, README. | done — commit [`e895e29`] |
| 1 — Blocker specs | This index, execution-truth, runtime-security, ADRs 0001-0004. | done — commits [`067674e`], [`4c1e05d`], [`b13922e`], and this commit |
| 2 — Code scaffold | `AQueen.sln`, `global.json`, `AQueen.Core`, `AQueen.Host`, test projects. Compiles green; types-only logic. | next |
| 3 — End-to-end | Failing-test → passing-test scenario runs against `tests/Fixtures/SampleProject`. | |
| 4 — Emergent specs | `01-identity-layer.md`, `01-process-layer.md`, `01-knowledge-layer.md`, `02-critic.md` written from what Phase 3 forced into code. | |
| 5+ | Browser Ant impl, React operator console, Python eval pipeline, additional providers, multi-task TaskGraph, OS-level sandboxing. | |

## 7. Reading order for newcomers

For someone arriving at this repo with no prior context, in this order:

1. [README.md](../README.md) — what AQueen is in one minute.
2. [04-v0-plan.md](04-v0-plan.md) — what v1 ships and why.
3. [03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) — the architectural canon.
4. [03-execution-truth.md](03-execution-truth.md) — the typed schemas everything else binds to.
5. [03-runtime-security.md](03-runtime-security.md) — the two enforcement boundaries (Model Gateway, Action Sandbox).
6. [adr/](adr/) — locked v1 decisions, in numerical order.

For someone working on Phase 2 specifically, also re-read §9 of `03-execution-truth.md` and §13 of `03-runtime-security.md` — those sections preview the C# package layout that Phase 2 builds.

## 8. Open questions tracked at the project level

- **Pricing table format and source of truth for Claude model costs.** Lives in the Gateway resource file ([03-runtime-security.md §5](03-runtime-security.md#5-anthropic-sdk-translation-rules)). Update cadence and ownership: TBD in Phase 2.
- **Fixture project size.** v1 demo uses one tiny fixture; how many fixtures are needed for Phase 3 confidence is open. Defer until Phase 3.
- **Token/cost budget defaults.** v0-plan §8 sets 200k tokens / $1.00 USD as starting defaults. Real numbers come from observing actual runs in Phase 3.

## 9. Change discipline for this document

- Phase transitions update the table in §6.
- New ADRs append to the table in §5; superseded ADRs keep their row, with Status changed.
- Spec files moving from "deferred" to "done" in §4 update both Status and the link target.
- This file is the single source of truth for "what state is the project in." Other docs link **into** it, not the other way around (except this doc's own forward links to specs).
