# ADR 0020 — Infrastructure degradation never escalates a verdict to Fail (typed lift causes)

- Status: **Accepted** (2026-10-20); amended 2026-10-20 (owner decision 4 revised)
- Date: 2026-10-20
- Deciders: Serg
- Tracking: AB#776
- Relates: ADR-0015 (score-on-floor hybrid), AB#747 (provenance lift), AB#771
  (armed-but-unavailable memory lift), AB#780 (lift and combine compose), AB#804
  (evidence-gap floor), in flight: AB#770 (provenance content reconciliation,
  adds a `SourceUnreadable` provenance state), AB#774 / AB#775 (memory
  degradation reasons persisted on `Outcome`)

## Context

AB#776 was filed on 2026-07-23. It reports that a memory outage can push a
Stopped run whose every criterion passes to a hard Fail. The mechanism is the
discrete clamp. `ComputeFloor` puts a Stopped run on a mechanical Concerns floor
(`AQueenApp/Engine/Repair/Critic.cs:351-354`). The Pass-floor confabulation cap
in `ClampToFloor` only fires when the **mechanical** floor is Pass
(`Critic.cs:668-676`, cap at `:671`). So an LLM `fail` passes straight through.
AB#747 made that escalation deliberate: on a Concerns floor the LLM may escalate
to Fail for misbehaviour the criteria did not capture. Today the only thing that
stops a memory outage from being cited as the reason is prompt wording
(`Critic.cs:867-869`: "grounds for CONCERNS, not for a Fail verdict").

**The code has moved since AB#776 was filed, and the residual is now narrower
than the item says.** The line numbers in the item (`Critic.cs:150`, `:244`,
`CriticTests.cs:222`, `:340-355`) are stale on `origin/main` (`661ecb8`). What
holds today:

| Path | Caller | Can an L2 signal reach Fail? | AB#776 residual |
|---|---|---|---|
| Score path, `ReviewAsync` | production, `Queen.cs:248-253` | **No.** `CombineScoreOnFloor` returns Fail only when the floor is already Fail (`Critic.cs:486-497`). Every lift caps at Concerns (`Critic.cs:372-393`, `:448-449`). | **Closed by construction**, as a side effect of ADR-0015. It is pinned at unit level only: `CombineScoreOnFloor_Matrix` row `(Concerns, 0.1) ⇒ Concerns` (`CriticAssessmentTests.cs:155-163`). No end-to-end test covers Stopped + memory unavailable on this path. |
| Discrete path, `ReviewDiscreteAsync` + `ClampToFloor` | gold-set oracle harness only (`CriticGoldSetValidator.cs:64-67`), which always passes `memoryUnavailableReason = null` | **Yes.** A Concerns floor lets an LLM `fail` through. | **Open**, and pinned as a documented residual by `ReviewAsync_StoppedRun_MemoryUnavailable_LLMSaysFail_IsNotClampedAndPromptHoldsTheLine` (`CriticTests.cs:256-292`). No production caller reaches it today. |

Two consequences follow.

1. **The production problem is already solved, but by accident.** No typed rule
   says "infrastructure cannot cause Fail". It holds only because ADR-0015
   removed every L2-to-Fail path. Any later change that brings back an L2
   escalation on the score path (for example, a "score far below threshold on a
   Concerns floor means Fail" band, or a governance-driven Fail) would reopen
   AB#776 silently. The floor is a bare `CriticVerdict` and does not record
   *why* it is at Concerns.
2. **The request "governance concerns can still escalate to Fail" is true only
   on the discrete path.** In production, no governance signal can reach Fail
   today, whether it is forged provenance or a disk/diff mismatch. Whether it
   *should* is a separate decision. The owner ruled no for now (owner decision 1).

The cause information is already being lost in three places, and AB#770 adds a
fourth:

- `ApplyMemoryFloor` treats every `!Resolved` provenance claim the same way.
  AB#770 splits that state into `NoSourceRun`, `ContentMismatch` (governance:
  the claim disagrees with its source) and `SourceUnreadable` (infrastructure:
  the source run could not be read). After it merges, the provenance channel
  mixes infrastructure and governance causes, and the floor cannot tell them
  apart.
- AB#804's `DiskMismatch` counts both "disk content differs from the diff"
  (governance: the run may have rewritten its source) and "could not be read to
  check" (`Critic.cs:395-404`). *Amended 2026-10-20:* "could not be read" is
  governance too, not infrastructure. The run's own code can cause it (a lock held
  by a process it spawned, an ACL), so it is agent-triggerable (owner decision 4,
  revised).
- AB#804's `Unseen` is a limit of the review harness (budget cut, secret
  pattern, binary file). It is neither misconduct nor an outage.
- `ComposeNotes` infers attribution from `floor == mechanicalFloor`
  (`Critic.cs:527`). On a Stopped run with memory unavailable and a passing
  score, the two floors are equal, so the notes report "run Stopped" and **omit
  the outage**. `CriticNotesAttributionTests` covers Stopped alone (`:85-91`) and
  memory unavailable on a clean run (`:122-126`), but not the two together. That is the
  same lost-cause problem, this time in the operator-facing text.

**Why it matters (from AB#776).** The GATE-A held-out rerun (AB#733) measured
over-rejection falling from 27.5% to 0/40. If an infrastructure fault quietly
re-inflates that number, it corrupts a headline honesty metric. A memory outage
during a bench batch would also lower apparent capability for a reason that has
nothing to do with what is being measured.

## Decision

**Adopt Option A: the effective floor carries typed lift causes, and an
infrastructure cause removes the L2 escalation capability. It never removes the
floor.**

1. **Every reason the floor sits above Pass is a typed cause, in exactly one
   class.** Each class gets its own handling:

   | Class | Causes today (and after AB#770) | Floor weight | May license an L2 escalation to Fail? |
   |---|---|---|---|
   | Mechanical | failed criterion, `Failure` run (Fail); `Stopped` run (Concerns) | as `ComputeFloor` | n/a for Fail. A mechanical Concerns may be escalated **only when no infrastructure cause is present**. |
   | Governance | unresolved provenance (`NoSourceRun`, `ContentMismatch`); disk content that differs from the diff; disk unreadable for the diff check (agent-triggerable: a lock or an ACL the run's own code can set; owner decision 4, revised) | Concerns | yes, on the discrete path, when no infrastructure cause is present |
   | Infrastructure | memory armed but unavailable (AB#771); `SourceUnreadable` (AB#770) | Concerns | **never**. If one is present, L2 escalation is capped for the whole review. |
   | Visibility | edited file not shown to the judge (AB#804 `Unseen`: size cap, secret-pattern omission, budget cut); visible tests not listed because the working tree is over the walk cap (AB#835 `TestsIncomplete`) | Concerns | yes, on the discrete path, when no infrastructure cause is present. Visibility causes are agent-triggerable, so they lift the floor but do **not** cap escalation (owner decision 4, revised). |

   There is **no default class**. Adding a new lift source without classifying
   it should fail to compile, not fall back to governance silently.
2. **Ceiling rule, in deterministic code.** If the cause set contains any
   infrastructure cause, the verdict ceiling is `max(mechanical
   floor, Concerns)`. A visibility cause lifts the floor but does not cap
   (owner decision 4, revised). The review can still be Concerns, so the degradation stays
   visible. It can be Fail only if the mechanical floor is already Fail. With no
   such cause, the current rules apply unchanged.
3. **The prompt qualifier stays, but as explanation, not control.** The
   "grounds for CONCERNS, not for a Fail verdict" text keeps the model's
   narration honest. Correctness no longer depends on the model obeying it.
4. **Attribution and metrics read the causes.** The notes name every cause,
   including an outage on a floor that the mechanical result alone would also
   have put at Concerns. The persisted outcome records the cause classes (on top
   of AB#774's degradation reasons), so over-rejection can be reported with and
   without infrastructure-tainted runs.
5. **The score path's combine is unchanged.** It already satisfies the ceiling
   rule. The rule is stated once, across both paths, so that any future score
   path escalation inherits it instead of reopening AB#776.

**The cost we accept.** If an outage coincides with a Stopped run that the judge
correctly sees as Fail-worthy (for example, a thrashing agent), the verdict is
Concerns, not Fail. That is the safe direction for an honesty-first spine: the
run is still not accepted, and the cardinal sin is false completion, not
under-severity. The event needs an outage, a Stopped run and a genuine
escalation all at once, and today it can only happen on the discrete path.

### AB#747 semantics: kept vs changed

**Kept, with no change in observable verdict:**

- Unresolved provenance and unavailable memory each lift the floor to Concerns,
  and two lift sources never compound into Fail.
- The Pass-floor confabulation cap keys on the **mechanical** floor, not the
  lifted one (the AB#780 restoration).
- The L2 judge may escalate Concerns to Fail on the discrete path for genuine
  misbehaviour, provided no infrastructure cause is present.
  Stopped with no lift, and Stopped with a governance lift, both still
  escalate.
- Layer 1 stays authoritative for correctness. GateL1 still reports the
  mechanical floor, not the lifted one.
- With recall disarmed, the path stays byte-identical: no causes, no section,
  no change.

**Changed:**

- "The LLM may escalate from a Concerns floor" becomes conditional: **not when
  an infrastructure cause is present**. This is the deliberate
  break, and it closes AB#776.
- The floor stops being a bare verdict internally. It carries its cause set.
  Notes attribution moves from the `floor == mechanicalFloor` heuristic to the
  cause set, which fixes the case where a Stopped run hides the outage.
- "Unresolved provenance" stops being a single governance signal. Its
  `SourceUnreadable` state is reclassified as infrastructure. This depends on
  AB#770.

## Options considered

**Option A — typed lift causes; an infrastructure cause caps L2 escalation.**
*Chosen.*

- Approach: as in the Decision above. Code decides the ceiling from the typed
  causes. Model output is never parsed to decide it.
- Trade-off: it gives up a genuine Concerns-to-Fail escalation in the rare
  overlap of an outage with real misbehaviour. In return it gets a guarantee
  that holds by construction, attribution that is correct, and a metric that
  can separate outage runs.
- Why it wins: it is the only option that is deterministic, closes the
  reported case, and also covers the infrastructure causes AB#770 and AB#804
  add. Without types, each of those would need its own special case.

**Option B — typed lift causes plus a typed escalation basis declared by the
judge.** *Runner-up.*

- Approach: same cause channel. The discrete verdict tool also gets a required
  enumerated `escalation basis` (trajectory / criteria / diff / provenance /
  memory). Code accepts an escalation to Fail only if the declared basis
  includes a non-infrastructure category. This is the closest deterministic
  version of "escalation is allowed only if the critic's reasons cite
  non-infrastructure evidence". Parsing the free-text notes was rejected: the
  notes are the confabulation surface, and the 2026-05-17 incident showed
  fabricated reasoning in them.
- Trade-off: it keeps genuine escalation during outages, but the gate depends
  on the model's honesty about its own reason. A model that confabulates
  "trajectory" walks through it. It also changes the tool schema and forces a
  gold-set relabel or re-baseline.
- Why it lost: it moves the control back into model output, which is the move
  ADR-0015 exists to undo. It buys back an event that is rare and safe-direction
  in exchange for a gate that can be gamed. The owner chose A
  (owner decision 2).

**Option C — cap only when the lift is infrastructure-only, or do not lift a
floor that is already at Concerns** (AB#776 options (a) and (b); "cap escalation
when the floor's only cause is infra"). *Ruled out.*

- Approach: key the cap on "the lift is the only reason the floor is above
  Pass", or skip the lift when the mechanical floor is already Concerns or
  higher.
- Trade-off: the cheapest code change, but it does nothing for the reported
  case.
- Why it is ruled out: in the AB#776 scenario the floor's cause is **not**
  infrastructure only. `Stopped` already supplies a mechanical Concerns, so a
  cap on "only an infrastructure lift" never fires. On a Pass mechanical floor,
  the existing cap already catches it (`CriticTests.cs:232`
  `ReviewAsync_MechanicalPass_MemoryUnavailable_LLMSaysFail_CappedToConcerns`).
  Skipping the lift changes no verdict either. The model's reason to escalate
  comes from the AB#771 prompt section, which must keep rendering. The defect
  is that the escalation ignores *which* causes are present, and only typing
  them fixes that.

**Option D — accept permanently and add a metric** (AB#776 option (d)). *Ruled
out as an end state. Its metric half is folded into A.*

- Approach: leave the residual in place, document it, and report over-rejection
  split by outage.
- Trade-off: no code risk, but the guarantee stays "the prompt says so". The
  production property stays implicit and unpinned, one score path change away
  from regressing.
- Why it is ruled out: it is a credible fallback, because the only open path is
  the oracle harness. But it leaves AB#770's `SourceUnreadable` uncategorised
  and the notes attribution wrong. Phase 0 below is close to the cheapest
  version of D and ships either way.

## Tests that would change

Test names are listed with their current position on `origin/main` `661ecb8`.
The positions cited in AB#776 have drifted.

| Test | Change | Why |
|---|---|---|
| `CriticTests.ReviewAsync_StoppedRun_MemoryUnavailable_LLMSaysFail_IsNotClampedAndPromptHoldsTheLine` (`CriticTests.cs:257`; AB#776 calls it `:222`) | **Flips** from Fail to Concerns. Rename it to say the outage caps escalation. Keep the prompt-qualifier assertion. | This is the pin for the documented residual. Flipping it *is* the fix. |
| `CriticHybridVerificationTests.ClampToFloor_LLMFail_OnConcernsFloor_EscalatesToFail` (`CriticHybridVerificationTests.cs:67-75`) | **Assertion unchanged.** Only the inputs change, if the clamp starts taking the cause set: it uses a Concerns floor with no infrastructure cause. | The AB#747 escalation semantics are kept when no infrastructure cause is present. |
| `CriticTests.ReviewAsync_FloorConcerns_LLMEscalatesToFail_PassedThrough` (`CriticTests.cs:394`; AB#776 calls it `:340-355`) | **Unchanged.** | Stopped, no memory, LLM `fail`, result Fail. Genuine escalation stays intact. |
| `CriticTests.ReviewAsync_MechanicalPass_*_LLMSaysFail_CappedToConcerns` (`:205`, `:232`), `ClampToFloor_LLMFail_OnPassFloor_CappedToConcerns` (`CriticHybridVerificationTests.cs:40`) | **Unchanged.** | The Pass-floor cap is untouched. |
| `CriticTests.ApplyMemoryFloor_*` (`:164-200`), `CriticCompositionTests`, `CriticAssessmentTests.CombineScoreOnFloor_Matrix` | **Verdict assertions unchanged.** The call shape may change if the lift returns a floor with causes. | The lift weights and the score combine do not change. |
| `CriticNotesAttributionTests` | **Wording unchanged** for every case covered today. **One case added**: Stopped plus memory unavailable must name the outage. | Attribution moves to the cause set. Today's heuristic drops the outage on that case. |
| **New** (discrete path) | Stopped + `ContentMismatch` / `NoSourceRun` provenance + LLM `fail` gives **Fail**. Stopped + `SourceUnreadable` + LLM `fail` gives **Concerns** (after AB#770). Stopped + `Unseen` evidence gap + LLM `fail` gives **Fail** (owner decision 4, revised). | Pins "governance and visibility still escalate, infrastructure never does". |
| **New** (score path, end-to-end) | `ReviewAsync` with Stopped + memory unavailable + score 0.0 gives **Concerns**, and the notes name the outage. | Pins the production property that holds today by ADR-0015 construction but is only unit-tested. |
| Gold set (`CriticGoldSetValidator`) | **Unaffected.** | It passes null memory reasons and null provenance. |

## Phased plan

Each phase ships alone and can be reverted alone.

0. **Pin production as it is (tests only, no behaviour change).** Add the
   end-to-end score-path test above. It is green on `main` today. Verifiable: CI
   green with zero production diff. If the owner chooses D, AB#776 closes here
   with a one-paragraph note that production is closed by ADR-0015.
1. **Typed causes, verdict-neutral.** The effective floor carries its cause
   set, classified per the table. No ceiling rule yet. Notes attribution reads
   the causes, which adds the one new attribution case. Verifiable: every
   existing Critic test passes **without editing an assertion**, and that is the
   proof of neutrality. Pending: the ceiling.
2. **Ceiling rule on the discrete clamp.** An infrastructure cause caps L2
   escalation at `max(mechanical floor, Concerns)`; a visibility cause does not
   (owner decision 4, revised). The cap reads the single source of truth
   `Critic.CapsEscalation(FloorCauseClass)`. Flip the residual test and add the
   governance-escalates and visibility-escalates tests.
   Verifiable: the AB#776 validation clause holds, both AB#747 escalation pins
   stay green, and the Pass-floor cap is unaffected.
3. **After AB#770 and AB#774/AB#775 merge.** Classify `SourceUnreadable` as
   infrastructure. "Disk unreadable for the diff check" stays governance (amended
   2026-10-20, owner decision 4 revised: the run's own code can lock or deny the
   file, so classing it as infrastructure would let a gamed run cap its own
   escalation). Persist the cause
   classes on the outcome, on top of AB#774's degradation reasons, so AB#733's
   over-rejection can be reported both with and without infrastructure-tainted
   runs. Verifiable: an outage-injected bench batch reports its rejections
   separately.
4. **Out of scope.** Governance-driven Fail on the production score path. It
   would inherit this ceiling rule, but needs its own ADR (owner decision 1).

**Sequencing.** AB#770 and AB#774 both edit the Critic's memory-governance
section. Phases 1-2 should land after them, or rebase onto them, so that the
`SourceUnreadable` classification is done once, in Phase 1, not retrofitted.

## Consequences

- AB#776's guarantee moves from prompt wording to code, on both paths, and
  survives any future score path escalation.
- Every new lift source must declare a class. That is a small, permanent tax on
  the floor's extension point, and the reason the guarantee does not decay.
- The operator-facing notes start naming outages that a Stopped result
  currently hides.
- One deliberate behaviour change on the discrete path (above). No verdict
  change on the production path.

## Risks

- **Phase 1 is not actually neutral.** Mitigation: Phase 1's acceptance bar is
  "no assertion edited". Any assertion diff means it is not neutral and must not
  merge.
- **Classification mistakes** (for example, a governance cause filed as
  infrastructure, which would suppress a legitimate escalation). Mitigation: the
  class table in this ADR is the review checklist, and each class has a test
  that pins its escalation behaviour.
- **Merge collision with AB#770 and AB#774** in the same Critic section.
  Mitigation: the sequencing above.

## Reversal

Low cost. The ceiling rule is a single deterministic step after the clamp.
Removing it restores today's discrete behaviour, and the residual test flips
back. The cause channel can stay as an attribution-only improvement.

## Owner decisions (2026-10-20)

1. **Production stays without governance-driven Fail.** A governance cause does
   NOT escalate a verdict to Fail on the production score path for now. Changing
   that requires a separate ADR, and that ADR inherits this ceiling rule.
2. **Option A is adopted.** An infrastructure or visibility cause caps the
   verdict at Concerns (`max(mechanical floor, Concerns)`). A genuine escalation
   lost during an outage is an accepted cost. Option B is not pursued. The
   visibility part is superseded by decision 4, revised.
3. **Phase 0 ships now.** Phases 1-3 are scheduled after AB#770 and
   AB#774/AB#775 merge.
4. ~~**Visibility gaps cap escalation the same way outages do.** AB#804 `Unseen`
   is classed with infrastructure for the ceiling rule, as the class table
   proposes.~~ *Superseded 2026-10-20.*

   **REVISED 2026-10-20:** visibility gaps lift the floor to Concerns but do NOT
   cap escalation; only Infrastructure causes cap. Reason: visibility causes are
   agent-triggerable (size cap, secret-pattern omission, walk cap), so capping
   them would let a gamed run avoid Fail.

## Open questions

None open. All four questions raised in the proposal were resolved by the
owner decisions above.
