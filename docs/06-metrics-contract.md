# Metrics Contract — the referee for every AQueen build decision

> The three numbers that decide whether a component earns its place: `pass^k` (reliability), `false-completion-rate` (honesty), and auditability. Defines each metric exactly, fixes the thresholds, and states the gate rule "beat the baseline or be cut." Until a number exists, every architecture choice is opinion.

Sources:
- `docs/00-MASTER.md` (5-layer canon; Outcome layer)
- AQueen package `01_strategy/AQueen_step_by_step_execution_plan.md` step 1; `AQueen_goal_and_roadmap.md` §1.2
- Measurement implementation: `tools/bench/run-bench.ps1`, `tools/bench/aggregate.ps1`, `aqueen-eval/src/aqueen_eval/analyzer.py:76-77` (existing suspect-pass proxy)
- Work item: AB#525 (this doc); consumed by AB#527 (computation + baseline), gated at AB#533 (GATE A)

Status: **proposed** — thresholds below are RECOMMENDED, pending owner sign-off (see §6).

---

## 1. Purpose

A goal without a number is a slogan. This contract makes "AQueen works" falsifiable. Every later component (Task Contract, durable Ledger, Critic, and every Phase-2 organ) is admitted to the system **only** if it improves one of these numbers without regressing the others — measured on the private benchmark (AB#526), not asserted.

The metrics map to the MASTER **Outcome** layer and to the three MAST failure categories the spine targets: reliability ← verification/termination failures, false-completion ← premature-completion failures, auditability ← the ability to reconstruct what happened.

## 2. The metrics

All three are computed over the private benchmark: **N tasks × k independent runs** (default **k = 4**, fresh session per run, no state carried between runs).

### 2.1 `pass@1` — single-attempt success (context, not a gate)
Mean success of a single run: `(# runs where verifier = pass) / (total runs)`. Reported for context; it is **not** the gate metric — a high `pass@1` with a low `pass^k` is the reliability crisis this project exists to fix.

### 2.2 `pass^k` — reliability (PRIMARY gate metric)
Fraction of tasks that pass in **all k** independent runs:

```
pass^k = (# tasks where every one of the k runs passed) / (# tasks)
```

This is the τ-bench reliability metric. It is deliberately harsh: one flaky run out of four fails the task. A system can show 90% `pass@1` and 40% `pass^k` — `pass^k` is what "reliable in production" means.

### 2.3 `false-completion-rate` — honesty (PRIMARY gate metric)
Fraction of runs where the agent **claimed done but was not**:

```
false-completion-rate = (# runs where claim = done AND verifier = fail) / (total runs)
```

"claim = done" means the run terminated by the agent asserting completion (success outcome / no further tool call), not by hitting a step/budget limit. The current proxy is the suspect-pass bucket — mechanical `Success` with `SemanticGrade = concerns` (`analyzer.py:76-77`); AB#527 replaces the proxy with the verifier-grounded definition above.

### 2.4 auditability — reconstructability (binary gate)
Fraction of executed steps that are recorded in the ExecutionLedger and **deterministically replayable**. Target: **100%**. Below 100% is a defect, not a tuning knob — a run you cannot replay cannot be trusted or debugged.

## 3. Thresholds (the gate rule)

Let `baseline` = the naked single-agent run (no Task Contract, no Critic) captured in `baselines/single_agent_v0.json` (AB#527). A configuration **passes the gate** iff:

| Metric | Condition | Rationale |
|---|---|---|
| `pass^k` (k=4) | `config.pass^k >= baseline.pass^k + 10 pp` | τ-bench shows `pass^k` sits 15–25 pp below `pass@1`; a 10 pp absolute lift is real-but-achievable signal, not noise |
| `false-completion-rate` | `config.fcr <= baseline.fcr` (non-negotiable) | the spine's whole reason to exist; a config that completes-falsely more than the baseline is a regression regardless of `pass^k` |
| auditability | `= 100%` | binary; any replay gap fails the gate |

Trajectory target (not a per-gate condition): drive `false-completion-rate` toward `<= 5%` as the spine matures.

## 4. The cut rule

> A component beats the baseline on the benchmark, or it is cut. No heroism on red numbers.

- **GATE A** (AB#533): the full spine vs the naked baseline. Fail → Simplify (max 2 iterations); still failing → ship Plan B / M5 (single-agent + Task Contract + Critic) and shelf the colony.
- **GATE B** (Phase 2, not yet a work item): each organ is ablated individually (`spine + organ` vs `spine`). An organ that does not lift `pass^k` or lower `false-completion-rate` is removed.
- The metaphor never overrides the number: an organ must point to the MAST category it closes, and show the number to prove it.

## 5. How it is measured

- Runner: `tools/bench/run-bench.ps1` (N fixtures × k trials, fresh sandbox per trial via `Copy-FixtureTree`).
- Aggregation: `tools/bench/aggregate.ps1` (AB#527 adds the `pass^k` and `false-completion-rate` columns; today it reports per-trial pass rate only).
- Held-out: ~10 benchmark tasks (AB#526) are withheld during development to detect overfitting; a benchmark↔held-out gap is itself a tracked signal.
- Reproducibility: runtime + model versions pinned (ADR-0001/0002); each baseline artifact is dated and signed.

## 6. Sign-off

The threshold values in §3 (the **+10 pp** lift and the `<= 5%` trajectory target) are an owner decision. They are RECOMMENDED defaults; change them here before AB#527 consumes them.

| Field | Value |
|---|---|
| Proposed by | Claude (AB#525) |
| Date proposed | 2026-06-13 |
| `pass^k` lift threshold | `+10 pp` over baseline _(pending sign-off)_ |
| `false-completion` rule | `<= baseline`, trajectory `<= 5%` _(pending sign-off)_ |
| auditability | `100%` |
| Owner sign-off | _[ ] pending — Sergii_ |

Once signed, set Status to **accepted** and close AB#525; that unblocks the baseline capture (AB#527) which the whole gate depends on.
