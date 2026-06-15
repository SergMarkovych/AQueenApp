# ADR 0014 — Ratify the hand-rolled durable-execution substrate (supersede spec ADR-002)

- Status: **Accepted**
- Date: 2026-06-15
- Deciders: Serg
- Supersedes (external): AQueen Control Plane Architecture & Evaluation
  Specification v1.0 (final, 2026-06-14), **ADR-002 — "Adopt an existing
  durable-execution substrate"**
- Tracking: AB#566

## Context

The AQueen Architecture Specification v1.0 (§3.1, ADR-002, and §18 acceptance
check "Durable substrate") calls for adopting an existing durable-execution
engine — Temporal / LangGraph / DBOS / Azure Durable Task — and explicitly
forbids hand-rolled replay. Its reasoning: checkpoint, replay, suspend/resume,
and idempotency are commodity, so re-implementing them wastes months.

The running code does not match that. Durable execution in AQueenApp is
hand-rolled, and it is built and proven:

- **Orchestration + async dispatch** — `BackgroundTasks/RunExecutionService.cs`,
  `RunFacadeInboxRunStarter.cs`.
- **Crash/kill resume** — `RunResumptionService.cs` (startup-only) detects
  interrupted runs (index status Running/Interrupted, a journal exists, no
  outcome) and re-enqueues them; re-running under the same runId then replays the
  durable activity journal (AB#528), which skips already-landed side-effects.
  Detection lives here; the replay-and-skip lives in the journaling layer it
  relies on.
- **Persistence** — EF-Core SQLite run index + append-only JSONL ledgers
  ([ADR-0006](0006-hybrid-persistence.md)).
- **Idempotency + consequence-of-loss checkpointing** — activity journaling with
  idempotency key = (runId, stepNumber) (AB#528, closed).

This layer was built incrementally and tested: **AB#528** (journaled idempotent
activities + kill-mid-run resume) and **AB#537** (persistent run index +
host-startup auto-resume) are closed with tests — these are the substrate's
proof. (Separately, **AB#540** — a silent host exit under bench load — is a
*process-lifetime* bug, not a substrate failure: it is the kind of crash the
resume layer exists to recover from, not evidence for or against the substrate.)
No ADR ever recorded an adopt-vs-build decision for the orchestration layer —
ADR-0005 (web-service shape) and ADR-0006 (persistence) are both engine-agnostic
and decide neither. So the spec's ADR-002 and the code have been in unrecorded
conflict.

A decision is forced now because §18's "Durable substrate: an existing engine is
used; no hand-rolled replay" check fails as written, and two downstream tasks —
**AB#561** (versioning / replay-bundle) and **AB#563** (durable human-gate
suspend/resume) — must know which substrate they target before they can be built.

## Decision

**Keep the hand-rolled durable-execution substrate. Supersede spec ADR-002.**

ADR-002's load-bearing rationale is the *build cost* of durability primitives
("months saved"). For AQueenApp that cost is already sunk, and the result works
and is tested. Adopting Temporal/DBOS now would mean discarding working, proven
code and re-plumbing the engine onto a framework's execution model — to satisfy
a principle whose only payoff (avoiding the build) is no longer available. For a
single-operator, right-sized control plane (spec §3.2 — the explicit Vasa-trap /
over-engineering warning), that is the wrong trade.

Per spec §14 (a change to what an acceptance check *means* is itself
ADR-worthy), we also restate the §18 criterion:

- **From:** "an existing engine is used; no hand-rolled replay."
- **To:** "durability is proven by the resume + idempotency test suite, and the
  durability tripwire (below) is in place."

## Tripwire — when to re-open the adopt decision

This ratification is **conditional**. Re-open ADR-002 (adopt an external engine)
if any of these occurs:

- **Two or more durability-class incidents within one roadmap phase** — a *lost
  run despite resume*, a *failed or incorrect resume*, or a *double-executed
  side-effect the idempotency keys did not prevent*. (Note: a plain host/process
  crash like AB#540 is **not** a durability-class incident — resume is supposed
  to recover it; it only counts here if resume then fails to recover correctly.)
  A recurrence *pattern* is the signal, not a single bug.
- **Any data-loss or double-side-effect in a scenario with real external
  consequences** (a write / deploy / payment-class action that replayed) which
  the hand-rolled layer cannot structurally prevent.
- **Multi-operator or always-on hosting enters scope** — the right-sizing
  premise (§3.2) that justifies hand-rolled no longer holds.

Until a tripwire fires, no substrate-adoption work is undertaken.

## Consequences

- (+) No re-plumbing; the proven RunExecutionService / RunResumptionService /
  EF-index / JSONL-ledger stack stays. AB#561 and AB#563 are unblocked to build
  on it.
- (+) Honest acceptance: §18's "Durable substrate" check is restated to what we
  actually verify (resume + idempotency tests), not aspirational adoption.
- (−) A knowing deviation from the spec. The spec must be annotated that ADR-002
  is superseded by this code-ADR, or a reader will judge the system
  non-conforming.
- (−) We own durability correctness ourselves; the tripwire plus the resume +
  idempotency test suite are the safety net, not a vendor's battle-tested engine.
- Spec ADR-007 (idempotency keys + consequence-of-loss checkpointing): the
  idempotency-key half is implemented (AB#528); the consequence-of-loss
  checkpoint *scoping* is the intended policy and is not re-litigated here.

## Reversal

Medium cost, contained. The persistence split (ADR-0006: relational index + JSONL
ledgers) and the contract/ledger type set are engine-agnostic, so adopting an
external engine later means re-homing the orchestration/resume loop
(`RunExecutionService`, `RunResumptionService`) onto the engine's execution
model — not rewriting persistence or types. The tripwire defines the conditions
under which that cost becomes worth paying.
