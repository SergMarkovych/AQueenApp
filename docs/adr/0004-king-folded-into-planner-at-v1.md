# ADR 0004 — King folded into Planner at v1

- Status: **Accepted**
- Date: 2026-05-13
- Deciders: Serg

## Context

The Runtime Adaptive Execution Layer spec ([docs/03-runtime-adaptive-execution.md](../03-runtime-adaptive-execution.md) §14) defines six roles: **Queen, King, Planner, Execution Ant, Critic, Healer**. King is the per-step dispatcher: it decides whether a task uses workflow-mode or adaptive-mode execution, creates the ExecutionContract, and assigns the appropriate Execution Ant.

At v1:

- There is **exactly one Ant type** (IDE Ant). Browser Ant exists as an interface implementation that throws `NotImplementedException`.
- There is **exactly one execution mode** (adaptive). Workflow-mode execution is not implemented at v1.

In this state King's logic is degenerate: every dispatch resolves to "adaptive mode, IDE Ant." Making it a separate class buys nothing real — it adds ceremony without exercising a seam, and a seam that no test stresses is a fiction. This is the trap the spec itself warns against in §2.

## Decision

For v1, King's responsibility is **folded into Planner**. The Planner:

1. Decomposes the goal (Planner's existing role).
2. Selects execution mode (King's role; trivially `adaptive` at v1).
3. Constructs the ExecutionContract (King's role).
4. Selects the Execution Ant (King's role; trivially `IdeAnt` at v1).

There is **no `King` class** in v1 code. The role still appears in `docs/03-runtime-adaptive-execution.md` because that document is the canon; we do not edit it to match what code currently does.

## Extraction trigger

King is extracted from Planner into its own component when **either** of the following is true:

- AQueen supports **≥ 2 Execution Ant types** with non-trivial selection logic (i.e., selection requires reasoning, not a `switch` on environment kind).
- AQueen supports **≥ 2 execution modes** (adaptive vs workflow) and the choice between them is non-trivial.

At that point a follow-up ADR documents the extraction and references this one.

## Consequences

- Fewer moving parts at v1; cleaner end-to-end demo of the loop.
- `Planner` will hold logic that does not belong to it long-term. This is acceptable for v1 because it is a learning vehicle ([docs/04-v0-plan.md §1](../04-v0-plan.md#1-purpose-of-v1)) and reorganizing the seam later is cheap when there are only a handful of call sites.
- Tests target `Planner` for both planning and dispatch responsibilities at v1. When King extracts, tests split along the same seam.
- The mismatch between docs (King exists) and code (King does not) is acknowledged and bounded by this ADR. The mismatch is not allowed to grow.

## Reversal

Trivial. The extraction is mechanical: move King-specific methods from `Planner` into a new `King` class, inject it where `Planner` currently calls itself, update tests. Estimated effort: < 1 hour at v1 size; grows with code size, which is why the trigger conditions exist.
