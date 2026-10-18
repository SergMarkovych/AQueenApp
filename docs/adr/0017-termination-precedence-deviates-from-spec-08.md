# ADR 0017 — Termination precedence: a verified pass outranks a stall (deviation from spec 08 §3)

- Status: **Accepted**
- Date: 2026-10-17
- Deciders: Serg
- Deviates from (external): AQueen v8.0 spec 08 — Termination & Progress
  Semantics v1.0, **§3 "Stop conditions and budgets"**
  (`D:/ideas/AQueen_ALL_v8.0/AQueen_complete/01_spec/08_Spec_Termination_Progress.md`)
- Tracking: AB#791; updated by AB#794 (2026-10-18)
- Relates: AB#532 (stall detector, `e29850d`), AB#725 Part B (terminal re-verify,
  `f170cba`), AB#777 (interleaved repeat-failure tripwire, `3777c83`), AB#767
  (shadow-mode no-progress measurement, `7c2f2b6`)

## Context

Spec 08 §3 fixes the order when several terminal signals fire in one step:
**budget exhaustion > stop_condition > no-progress > done-predicate check**. Its
rationale is that a possibly-passing done check discovered in the same step
should lose, because "the next k-run will confirm a genuine pass cheaply; an
overrun never gets cheaper". §7's precedence fixture restates it: budget and
done in the same step must end `aborted_budget`.

`IdeAnt` (`AQueenApp/Engine/Ants/Ide/IdeAnt.cs`) does not follow that order. The
ordering predates the spec: AB#532 placed the success check before the stall
detector on 2026-06-13, and the v8.0 spec was canonized on 2026-07-10. No ADR
recorded the difference. What the code does, step by step:

| Order | Check | Where | Spec 08 position |
|---|---|---|---|
| 1 | Timeout (live elapsed) | `IdeAnt.cs:601-604`, step start | budget, first — **matches** |
| 2 | Token / cost budget after the model call | `IdeAnt.cs:626-634`, re-checked after Gate-1 spend at `:967-975` | budget, first — **matches** |
| 3 | No-tool-call turn: done check before the nudge / `VerificationFailed` stop | `IdeAnt.cs:651-655`, stop at `:672` | done ahead of the nudge cap |
| 4 | Done evaluated on this step's verification | `IdeAnt.cs:940-941` | — |
| 5 | `FailureConditions` (saga abort, `ContractViolated` + rollback) | `IdeAnt.cs:1005-1019` | stop_condition, ahead of done — **matches** |
| 6 | **Converged → `Success`** | `IdeAnt.cs:1021-1024` | done, **last** in spec |
| 7 | Shadow no-progress observation (never stops) | `IdeAnt.cs:1026-1033` | no-progress — not enforced |
| 8 | Repeated identical action ×3 → `Stuck` | `IdeAnt.cs:1035-1057` | stop_condition / no-progress tripwire — **after done** |
| 9 | Same failing action ×3, interleaved → `Stuck` (AB#777) | `IdeAnt.cs:1059-1071` | no-progress tripwire — **after done** |
| 10 | Loop exhausted → `MaxStepsExceeded` | `IdeAnt.cs:1080` | budget (steps) |

The code comment states the intent: the stall check is "placed after the success
check so a converging run is never mislabelled stuck" (`IdeAnt.cs:1038-1039`).

On top of the in-loop order, **AB#725 Part B** added a terminal re-verify in
`RunAsync` (`IdeAnt.cs:262-297`). When the loop ends non-success, it re-runs the
contract's real test command once, reloads the run-start `tests/**` baseline
from the journal (not a fresh capture), and promotes to `Success` only if every
success criterion passes (`TryTerminalReverifyAsync`, `IdeAnt.cs:336-375`;
`AllPass` gate at `:364`). It runs before, and short-circuits, the claude-cli
escalation (`:281-295`). It is eligible for every stop condition **except**
`AwaitingInputTimedOut`, `ModelError` and `ContractViolated`
(`IsTerminalReverifyEligible`, `IdeAnt.cs:313-323`). That meant `Stuck`,
`MaxStepsExceeded` and `VerificationFailed` could be promoted to `Success`, and so
could the resource caps `TimeoutExceeded`, `TokenBudgetExceeded` and
`CostBudgetExceeded`. The comment at `IdeAnt.cs:300` listed "resource caps" as
eligible on purpose. AB#794 has since excluded the resource caps; see the update
at the end of this ADR. Reference-test contracts are skipped
(`IdeAnt.cs:341-345`); the Queen's post-Ant promotion handles those and only
promotes `VerificationFailed` (`Queen.cs:458-459`).

**AB#767** added no-progress measurement in shadow mode. `ProgressTracker` counts
consecutive non-advancing steps (`ProgressTracker.cs:9-11`: "it only measures;
nothing reads it to stop a run"), `RunCoreAsync` stamps the longest streak onto
every result (`IdeAnt.cs:476-484`), and it is persisted as
`Outcome.MaxNonAdvancingStreak` (`AQueenTypes/Types/Outcome.cs:30-33`, mapped at
`Queen.cs:268`). Contracts already carry `ProgressGuard(NoProgressLimit: 3)`
(`Planner.cs:262`, `BaselineContractBuilder.cs:113`), but `IdeAnt` never reads
it. So spec 08 §2's `progress.stalled` stop does not exist yet. The only
no-progress stops in force are the two identical-action tripwires (rows 8-9).

## Decision

**Keep the deviation. Do not reorder to spec 08 §3.** Within a step, a
deterministically verified pass outranks the stall tripwires, and a terminal
ground-truth re-verify can promote a walled run to `Success`.

1. **Budgets and contract failure conditions still outrank done in the loop.**
   Timeout and token/cost caps fire before the step's action is dispatched or
   evaluated (rows 1-2). A triggered `FailureCondition` aborts and rolls back
   before the converged return (row 5). This part of spec 08 §3 holds.
2. **Done outranks the stall tripwires in the same step.** When the step that
   would trip `Stuck` is also the step whose verification passes every success
   criterion, the run ends `Success`. A real pass found in the same step as a
   stall is evidence that the work is finished, not that the loop is stuck.
   Discarding it costs a full re-run. The spec's argument that "the next k-run
   will confirm a genuine pass cheaply" assumes k-run re-execution is cheap. On
   local models a re-run costs minutes and many steps, and a re-run is not
   guaranteed to converge again.
3. **The terminal re-verify does not break spec 08 §1.** §1 says done is
   "evaluated by L1 — never by the agent". The re-verify uses no agent claim and
   no model call. It is a deterministic re-run of the contract's own test
   command, judged by the same `EvaluateCriteria` + `AllPass` gate a converged
   loop step uses, against the journaled run-start baseline, with the
   `FileUnchangedCheck("tests/**")` anti-gaming guard in place. Promoting on it
   is L1 evaluating `done`, which is exactly what §1 asks for. It was added
   because the in-loop exit code went stale after `replace_in_file` fixes, which
   over-rejected 27.5% of correct held-out work (`f170cba`).
4. **Control-plane stops are never overridden.** `ContractViolated` (approval
   denial, forbidden action, triggered failure condition) is excluded from the
   re-verify, so a human or policy refusal cannot become `Success`
   (`IdeAnt.cs:304-312`; regression test
   `IdeAntVerificationGateTests.cs:162`).
5. **Budget-cap promotion was recorded, not endorsed. Superseded by the AB#794
   update: the resource caps are no longer promotable.** Re-verify eligibility for
   `TimeoutExceeded` / `TokenBudgetExceeded` / `CostBudgetExceeded` follows from
   AB#725's exclusion-list design. It is the furthest departure from spec 08 §3
   and §7, which require `aborted_budget`. The defence is narrow: the cap was
   spent on the attempt, the re-verify spends no tokens, and its overrun is
   bounded by one test-command run. That defence was never weighed on its own.
   It is the first item under the review trigger below.

## Consequences

- (+) Correct work is not thrown away. A step that both passes and trips a
  tripwire ends `Success`, and a stale exit code no longer turns correct work
  into a non-success. This is AB#725's measured recall gain, with no
  false-completion added by the runtime: promotion needs a real-test pass with
  `tests/**` unchanged.
- (+) The spec 08 §1 invariant still holds: `Success` is only ever issued by
  deterministic criteria evaluation, never by the agent's self-report.
- (−) **A run can be reported `Success` after hitting a stop condition.** (The
  missing marker is addressed by the AB#794 update: `Outcome.PromotedFrom`.)
  Promotion sets `Result = Success` and `FailureHandling = null`
  (`IdeAnt.cs:369-374`), so `outcome.json` loses the original `StopCondition`.
  Unlike the claude-cli path (`Escalated = true`, `IdeAnt.cs:459`), no field marks
  a re-verify promotion. A reader cannot tell a promoted `Stuck` / `MaxSteps` /
  budget run from an in-loop convergence except by reading the ledger: the last
  entry is not a passing step, and `TotalSteps` reaches the stop point.
- (−) **The bench sees promotion as a pure-spine success.**
  `tools/bench/run-bench.ps1:412` reads only `escalated`, and
  `tools/bench/metrics.ps1:150-152,175` segregates only escalated runs from
  pass^k. A re-verify promotion therefore counts toward pure-spine pass@1 and
  pass^k. The honesty metric is still guarded, because `falsePass` is
  `runtime success AND independent verifier fail` (`run-bench.ps1:447-452`) and
  pass is verifier-based when a verdict exists (`metrics.ps1:121-125`). A
  promotion that the hidden verifier rejects shows up as a false completion, as
  an in-loop success would. Promotion can move the runtime `result`; it cannot
  hide a wrong one.
- (−) Spec 08 §7's precedence fixture ("budget and done fire in the same step →
  `aborted_budget`") would fail at the `RunAsync` boundary whenever the disk
  already passes and the in-loop exit code was stale. In the loop, the budget
  stop still wins. (Since AB#794 the timeout, token and cost caps also win at the
  `RunAsync` boundary; the step cap does not, see the update.)
- (−) Test coverage of promotion is narrow. The promotion test
  (`IdeAntVerificationGateTests.cs:81`) reaches the re-verify through the
  no-tool-call `VerificationFailed` path. Promotion from `Stuck`,
  `MaxStepsExceeded` and the budget caps is implied by the eligibility rule but
  has no direct test. Non-promotion is tested for a failing working dir
  (`:102`), a tampered `tests/**` file (`:121`) and an approval denial (`:162`).
  (AB#794 added the `Stuck`, `MaxStepsExceeded` and resource-cap tests.)
- (−) A knowing spec deviation. Until spec 08 is annotated to point here, a
  reader of the spec will judge the runtime non-conforming.

## Review trigger

Re-open this ADR when either of these happens:

- **AB#767's no-progress stop is enabled.** That means `ProgressGuard.NoProgressLimit`
  is read and stops a run as spec 08 §2 `progress.stalled`. A third stall path
  then competes with done, and the order between budget, stall and done has to
  be decided across all three paths together, including whether a
  `progress.stalled` run is re-verify eligible.
- ~~**Budget-cap promotion is challenged.**~~ Resolved by AB#794 (2026-10-18):
  the resource caps are excluded from `IsTerminalReverifyEligible`.

Either way, also decide then whether a re-verify promotion should be marked on
`Outcome`, as `Escalated` is, so the bench can segregate it. The budget-cap
decision, the missing promotion tests and the outcome marker are tracked in
AB#794.

## Reversal

Low cost, local to `IdeAnt`. To conform to spec 08 §3: move the converged return
(`IdeAnt.cs:1021-1024`) below the two stall checks, and remove the stop conditions
that should not be promoted from `IsTerminalReverifyEligible` (or drop the
terminal re-verify). The cost is the recall AB#725 recovered: correct runs walled
by a stale exit code or a same-step tripwire go back to non-success.

## Update 2026-10-18 (AB#794)

**Resource caps are not promotable.** `IsTerminalReverifyEligible`
(`IdeAnt.cs:317-331`) now also excludes `TimeoutExceeded`,
`TokenBudgetExceeded` and `CostBudgetExceeded`. A run that stops on one of them
ends `Stopped` with its `FailureHandling` intact, even when the working dir
already passes the real test. Why: spec 08 §3 ranks budget exhaustion above
done, and §3 and §7 require such a run to end `aborted_budget`. A cap is a
resource stop that has to stay visible. Promoting it reports `Success` and hides
the overrun; Decision 5's defence (the extra cost is one test-command run) did not
address that. The claude-cli escalation does not fire on a cap with the default
list (`DefaultWalledConditions`, `IdeAnt.cs:153-159`), and startup now rejects an
`EscalationSettings:WalledConditions` that names one
(`ServicesExtensions.ValidateEscalationWalledConditions`), which closes the
configured route to the same promotion.

Still promotable: `VerificationFailed`, `Stuck` and `MaxStepsExceeded`. Decisions
2 and 3 stand for them. Spec 08 §3 lists steps among the budgets ("steps, tokens,
cost, wall time"), so promoting `MaxStepsExceeded` remains a deviation. It is
kept because the step cap is the loop running out of turns, not a resource
overrun the re-verify would hide.

**Promotion is now marked on `Outcome`.** `Outcome.PromotedFrom`
(`AQueenTypes/Types/Outcome.cs:38`, a `StopCondition?`) holds the stop condition a
run ended on before a ground-truth re-verify promoted it to `Success`. It is set
by the terminal re-verify (`AntRunResult.PromotedFrom`, `IdeAnt.cs:381`) and by
the Queen's reference-test promotion (`Queen.ResolvePromotedFrom`,
`Queen.cs:467`, mapped at `:269`). It is null for an unpromoted run, a normal
success, an escalated success (marked by `Escalated`) and any final non-success.
Like `MaxNonAdvancingStreak`, a null value is omitted from `outcome.json`, so
unpromoted outcomes are byte-identical and older files hydrate to null. The
bench does not read it yet: `tools/bench/` still segregates only `escalated`
runs from pass^k.

Tests: `IdeAntVerificationGateTests` covers non-promotion for each cap, and
promotion with `PromotedFrom` for `VerificationFailed`, `Stuck` and
`MaxStepsExceeded`, plus a null marker on in-loop convergence.
`QueenSynthesizeFailureTests` covers `ResolvePromotedFrom`, and
`OutcomePromotedFromFieldTests` covers the JSON shape. Line references above this
section are as of 2026-10-17.
