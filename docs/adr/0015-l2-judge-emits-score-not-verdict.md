# ADR 0015 — L2 judge emits a score, not a verdict (score-on-floor hybrid)

- Status: **Accepted**
- Date: 2026-06-30
- Deciders: Serg
- Tracking: AB#756
- Relates: `docs/03-execution-truth.md` §9 (deterministic-oracle boundary),
  `Engine/Repair/Critic.cs` (`ComputeFloor` / `ClampToFloor`), external:
  `D:/ideas/new/AQueen_bundle/02_acceptance_protocol/SPEC.md` §3, §12
- Unblocks: AB#749 (holdout criteria), AB#750 (ensemble judges)
- Implemented by: AB#751 (Evidence Bundle + Acceptance Decision + score-based L2)

## Context

The AQueen Dual-Gate Acceptance Protocol (external bundle, SPEC §3) fixes a
**determinism boundary**: the LLM judge proposes only a numeric `score ∈ [0,1]`
plus a rationale; deterministic code compares `score ≥ threshold` and issues the
verdict. The model never sees the threshold and never emits accept/reject.
Rationale: the acceptance history is trustworthy only if every `accepted` is
re-derivable from recorded gate results, and the policy (thresholds, holdout
sets, ensemble aggregation) is governance-controlled, not model-controlled.

The running code (`Critic.cs`) diverges in shape while honouring the same core
invariant. Its L2 judge is tool-forced to emit a **discrete** verdict
`{pass, concerns, fail}`, which `ClampToFloor` (Critic.cs:184-192) then raises to
the deterministic floor (`ComputeFloor`, :132-150) and caps at `Concerns` on a
Pass floor. The floor **is** the hard L1 guarantee — it runs on 100% of reviews,
fails fast before the LLM is consulted, and the LLM can never move correctness
past it. This clamp is battle-tested: it was added because two successive LLM
Critic runs confabulated a `Fail` on a Pass floor with hallucinated reasoning
(Critic.cs:180-183). We are **not** discarding it.

The divergence only becomes a problem for two queued mechanisms:

- **Ensemble judges (AB#750)** need to aggregate multiple judge signals
  (`min` / `median`). A discrete three-value verdict aggregates poorly; a
  continuous score aggregates cleanly and deterministically.
- **Holdout criteria (AB#749)** and **risk-class-tiered thresholds (AB#715)**
  need a tunable knob. A hard-coded discrete clamp offers no threshold to tune
  per risk class; a score + governance threshold does.

So the question is narrow: keep the discrete clamped verdict, adopt the bundle's
pure score-only judge, or a hybrid.

## Decision

Adopt a **score-on-floor hybrid**. The deterministic floor stays exactly as the
authoritative L1. The L2 judge is changed to emit a **score, not a verdict**.

1. **L1 unchanged.** `ComputeFloor` remains the hard, deterministic,
   run-on-everything correctness oracle. `Fail` and the Pass/Stopped
   distinction are decided by mechanical criteria, never by the model.
2. **L2 emits `score ∈ [0,1]` + `rationale`.** The `submit_verdict` tool is
   replaced by a `submit_assessment` tool whose schema carries a numeric
   `score` and a `rationale` string. The judge never sees the threshold and
   never emits accept/reject/pass/fail.
3. **Code derives the L2 contribution and combines with the floor.** Given a
   governance `l2_threshold` (default `0.8`, in `AcceptancePolicy`):
   - Floor `Fail` ⇒ `Fail` (score ignored for correctness; recorded for audit).
   - Floor `Pass`/`Concerns` and `score ≥ threshold` ⇒ that floor stands
     (accepted / concerns).
   - Floor `Pass`/`Concerns` and `score < threshold` ⇒ raised to **`Concerns`**
     (never a standalone `Fail` — the anti-confabulation cap survives as a
     property of code, not prompt text).
   The comparison is done by code; the model output is data.
4. **Policy is governance-controlled and versioned.** `l2_threshold`,
   `sample_rate`, `ensemble_for_high_stakes`, and `aggregate` live in
   `AcceptancePolicy`; `policy_version` is stamped into every emitted
   `AcceptanceDecision` (`decided_by.policy_version`) so any `accepted` is
   re-derivable from `(floor inputs, recorded score, policy_version)`.
5. **Ensemble = aggregate scores, then apply step 3.** Multiple judges produce
   multiple scores; code aggregates (`min` default) into one score before the
   threshold comparison. This is what AB#750 builds on.

## Consequences

- The bundle's determinism-boundary property is now fully satisfied **and** the
  proven floor is preserved — the clamp's guarantees become code properties of
  the combine step rather than prompt instructions.
- AB#749 (holdout) and AB#750 (ensemble) are unblocked: both assume a numeric,
  aggregatable, thresholdable L2 signal, which now exists.
- The judge prompt gets simpler (assess quality, emit a score) and the
  anti-confabulation rules that used to live in `SystemRole` prose move into the
  deterministic combine step — less surface for the model to violate.
- A migration cost: `Critic.ReviewAsync` return shape and `submit_verdict`
  callers/tests change. The `CriticVerdict` enum is retained as the *output* of
  the combine step (the rest of the pipeline still consumes a verdict).
- Existing recorded verdicts remain valid; new runs additionally record the raw
  score and policy version.

## Reversal

Low cost. The score→verdict combine is a single deterministic function; to
revert, re-instate the discrete `submit_verdict` tool and drop the score field.
The floor and the pipeline's `CriticVerdict` consumption are untouched either
way, so reversal is local to `Critic` and its tests.
