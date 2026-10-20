# AQueen Spec — Termination & Progress Semantics (v1.0)

Status: Canon (Tier 1.3) · Layer: Process/Execution (M1) · Formalizes the done-predicate, no-progress detection, and guard ownership.

---

## 1. The done-predicate

`done(contract, evidence) := all machine-checkable acceptance_criteria pass over the evidence bundle`, evaluated by L1 — never by the agent. `prose_only` criteria are excluded from `done` and routed to L2/Human Gate; a task with prose criteria can therefore never self-terminate as completed — its terminal state is `awaiting_verification`. The agent's own claim (`self_reported_status`) has exactly one use: computing the false-completion flag.

State rule restated: the lifecycle has **no in_progress -> completed edge**. The only path to `completed` runs through `awaiting_verification` -> verdict `pass`.

## 2. No-progress detection (ledger-observable, deterministic)

A step is **state-advancing** iff its ledger entry contains at least one of:
- a new artifact hash not previously seen in this run,
- a tool action with an effect signature (file digest change, test-count change, new external response hash),
- a checkpoint event,
- a transition in the contract lifecycle.

Everything else (re-reads, repeated identical commands, model calls with no consequent action) is **non-advancing**.

**Rule:** `no_progress_limit` consecutive non-advancing steps -> the runtime (not the agent) fires `progress.stalled`, halts the loop, and transitions the run to `stalled`. Identical-action repetition (same cmd_hash 3x consecutively) fires early regardless of the limit — this is the anti-loop tripwire (MAST step-repetition, 15.7% of design failures in the field).

Ownership: the **runtime loop** owns detection (it writes the ledger and can count); the agent is never asked whether it is making progress.

## 3. Stop conditions and budgets

Precedence when multiple fire in one step: **budget exhaustion > stop_condition > no-progress > done-predicate check**. Rationale: budgets are hard resource facts; stop conditions are contract-level aborts; both outrank a possibly-passing done check discovered in the same step (the next k-run will confirm a genuine pass cheaply; an overrun never gets cheaper).

Budget exhaustion (steps, tokens, cost, wall time) transitions to `aborted_budget` with the ledger tail as evidence. All abort states are terminal for THIS contract; recovery is a new contract with `parentContractId` (replan), optionally proposed by the Healer post-GATE B.

## 4. False-completion guard placement

The guard lives in the **ledger appender** (already BUILT in the Critic-Ledger adapter): `false_completion := (self_reported_status = done) AND (verdict = fail)`. Neither the agent, nor the Critic, nor the compiler ever sets this flag. Additionally: a `stalled` or `aborted_*` run whose agent last claimed `done` is ALSO flagged (claim-then-stall is a false-completion variant) — this closes a gap where aborts escaped the join.

## 5. Saga interaction (C-category)

If a run with `idempotency_required_for` entries aborts or stalls after side-effecting steps, compensation runs **before** the terminal state is written: terminal event carries `compensation: {attempted, succeeded[], failed[]}`. A failed compensation is `gate_critical` and routes to the Human Gate — a half-rolled-back world is the one state that must never be silent.

## 6. Ledger events

`progress.stalled {consecutive_non_advancing, last_advancing_seq}`, `run.aborted {reason: budget|stop_condition, budget_snapshot}`, `compensation.result {...}` — scope-tagged, chained.

## 7. Acceptance

- Loop fixture: an agent scripted to repeat one command must be stopped by the tripwire in <= 3 repeats.
- Stall+claim fixture: agent claims done then stalls -> false_completion flag set.
- Precedence fixture: budget and done fire in the same step -> `aborted_budget` (and the k-run design proves the real pass on the next run).
- Compensation fixture (C-category): failed compensation reaches the Human Gate queue as gate_critical.

## 8. Checkpoint rule: non-persistable regions (v7.5)

Checkpoints are legal ONLY at ledger-event boundaries. Two regions are non-persistable: (a) mid-stream of a model response, (b) the window between dispatching a side-effecting tool call and appending its result. A crash inside (b) is bridged by idempotency keys (idempotency_required_for): on resume, the runtime re-issues with the same key and reconciles, never blindly re-executes. A checkpoint policy without this rule is unsound.
