# ADR 0023 — Operation Fast Lane: governance tiered by risk_class (Full lane / Light lane)

- Status: **Accepted** (2026-10-20). Option B was approved, with the owner decisions
  listed in "Owner decisions" below.
- Date: 2026-10-20
- Deciders: Serg
- Tracking: AB#715
- Builds on: AB#559 (`RiskClass` on `ExecutionContract`, Closed), AB#562 (memory layer
  and `ExecutorScorecard` event kind, Closed)
- Relates: AB#766 (ContractCompiler wiring; it may **raise** risk_class and never lower
  it — referenced here, not designed here), ADR-0015 (L2 judge emits a score, not a
  verdict; already names "risk-class-tiered thresholds (AB#715)"), ADR-0017
  (termination precedence and the terminal re-verify), `docs/06-metrics-contract.md`
  (pass@1 / pass^k / false-completion), `docs/baseline-boundary.md` (A-prime vs B)

## Summary

**Recommendation: Option B, a lane is a governance profile inside the governed
pipeline.** After the contract is sealed and validated, the Queen computes an
*effective* risk class as `max(declared, deterministic floor)`. Effective `low`
selects the **Light lane**, and every other class selects the **Full lane**. The Light lane
keeps every deterministic check (the verifier, the ledger, evidence, the acceptance
record). It skips only the LLM-judgment layers: the L2 judge and its ensemble, the
SemanticGrader, Gate-1, and the compiler's divergence probe. A sampled post-hoc L2
audit covers it.

**Runner-up: Option C, a third orchestrator** (an A-prime-style loop plus the governed
verification tail). C can cut more of the tax. It costs a third codepath, and every
honesty invariant would live in two places. C is promoted only if Phase 3 shows the
remaining tax sits in the governed loop and Phase 4's toggles cannot remove it.

**One framing correction up front.** The thesis prices the tax as a pass@1 gap. On
this bench, the L2 judge **cannot move pass@1 or false-completion-rate**. The bench
scores passes and false completions with the external verifier, and
`Outcome.Result` never depends on the Critic verdict (see Context). Skipping L2
therefore removes a **cost and latency** tax only. Any **pass@1** tax lives in the
governed loop. The MVP below measures the two parts separately, so a cost-only win
cannot pass as a capability win.

## Context

### Where risk_class lives today, and who sets it

- The field exists with a **fail-open default**: `RiskClass RiskClass = RiskClass.Low`
  (`AQueenTypes/Types/Contracts/ExecutionContract.cs:35`). The doc comment repeats it:
  "default Low; drives gating/checkpoint policy" (`docs/03-execution-truth.md:183`).
  Hydrating an old contract yields `Low` (`AQueenAppTest/Types/Contracts/ExecutionContractFieldsTests.cs:125`).
- The governed Planner hardcodes `RiskClass.Medium` for every contract
  (`AQueenApp/Engine/Deliberation/Planner.cs:276`). The A-prime builder hardcodes
  `Low` (`AQueenApp/Engine/Baseline/BaselineContractBuilder.cs:122`).
- No caller can declare it. The run request carries `RunMode` but no risk field
  (`AQueenApp/Business/Run/RunFacade.cs:48,83,118`).
- Only two places read it. The validator refuses `Blocked`
  (`AQueenTypes/Types/Contracts/ContractValidator.cs:83-86`). The Critic runs the
  L2 ensemble only for `High` (`AQueenApp/Engine/Repair/Critic.cs:216`).
- The ContractCompiler holds no risk logic yet. Spec 06 gives it the floor rule:
  "writes outside the workspace, network use, or destructive ops raise `risk_class`
  to at least `elevated` — the compiler may raise risk, never lower it"
  (`D:/ideas/AQueen_ALL_v8.0/AQueen_complete/01_spec/06_Spec_Intent_Compiler.md:37`).
  That work is AB#766.

### Where the path is chosen today

- `RunMode` is chosen at **submission**, from the request or the project default
  (`RunFacade.cs:83,118`), **before any contract exists**. `RunModeDispatcher` then
  sends `Governed` to the Queen and `APrime` to `BaselineRunner`
  (`AQueenApp/BackgroundTasks/RunModeDispatcher.cs:44-80`).
- risk_class first exists **inside** the Queen, at `_planner.Plan(...)`
  (`AQueenApp/Engine/Deliberation/Queen.cs:86`), and is validated at `Queen.cs:94-98`.
  The routing decision point and the risk signal therefore sit at different layers.
  Today a lane can only be resolved inside the Queen, after the contract is sealed.
- A-prime is the experimental **control**, not a cheap mode. It is "a SEPARATE codepath"
  with no in-path verifier, and "the model self-signals done"
  (`docs/baseline-boundary.md:17`, OFF table). Its false-completion rate was 10.2%
  against the spine's 0% (`docs/06-metrics-contract.md:94`).

### What the governed spine runs, in order (`Queen.cs`)

| Stage | Where | Kind |
|---|---|---|
| validate_before_execute | `Queen.cs:94-98` | deterministic |
| recall read (default off) | `Queen.cs:129-153` | scaffolding |
| IdeAnt loop: allow-list and bounds, ForbiddenActions, budgets, in-loop criteria, done predicate, stall tripwires, terminal re-verify | `Queen.cs:157`; Gate-1 at `IdeAnt.cs:970` | deterministic, **plus Gate-1 (LLM, every 3 steps, `IdeAnt.cs:67`)** |
| reference tests, domain checks, result patching | `Queen.cs:168-185` | deterministic |
| diff, evidence bundle, content store, contract freeze | `Queen.cs:193-238` | deterministic |
| Critic: L1 floor, evidence and memory lifts, **L2 judge** (×3 ensemble for High) | `Queen.cs:249-253`; `Critic.cs:203-240` | L1 deterministic, **L2 LLM** |
| SemanticGrader | `Queen.cs:263-272` | **LLM**, observational |
| outcome, acceptance sealed into the ledger chain | `Queen.cs:294-301` | deterministic |
| Healer (records only) | `Queen.cs:303-307` | deterministic |
| memory write after verification | `RunModeDispatcher.cs:57-59` | deterministic |

### Why L2 cannot buy honesty on the bench

- L2 can only lower a passing floor to `Concerns`. It never produces `Fail`, and a
  failing floor stays `Fail` (`CombineScoreOnFloor`, `Critic.cs:486-498`). The verdict
  never feeds `Outcome.Result`. Result is `finalResult` from the loop plus reference-test
  patching (`Queen.cs:185,278`).
- The bench scores a pass by the deterministic verifier verdict, and a false completion by
  `falsePass` (the run claimed success and the verifier proved it wrong)
  (`tools/bench/metrics.ps1:131-147`; `docs/06-metrics-contract.md:41`).
- The spine's honesty therefore comes from the **deterministic** gates (in-loop
  criteria, reference-test patching, terminal re-verify). L2 adds a production signal for
  weak criteria and collateral edits, plus a `Rejected` acceptance verdict
  (`AcceptanceDecisionFactory.cs:32-35`).
- Watch for a hazard in that factory: `gateL2 is null` is read as an L2 pass
  (`AcceptanceDecisionFactory.cs:32`). A skipped judge must be recorded explicitly.
  Otherwise "judge not run" looks the same as "judge passed".

### The tax figures

- AB#715 quotes a pass@1 tax of about 10 pp.
- The ratified GATE-A result is **pass^k −4.6 pp** with **fcr 0% against 10.2%**
  (`docs/06-metrics-contract.md:94`).
- The two figures are not reconciled and are not broken down by mechanism.
- Statistical power is thin. At 44 fixtures one fixture is worth 2.3 pp of pass^k
  (`docs/06-metrics-contract.md:103`). The bench model is local `qwen2.5-coder:7b`.

### Hooks that exist but are unused

- `AcceptancePolicy.SampleRate` (`AQueenTypes/Types/Acceptance/AcceptancePolicy.cs:16`)
  has no reader.
- `MemoryEventKind.ExecutorScorecard` (`AQueenTypes/Types/Enums/Enums.cs:53`) has no
  writer; AB#562 shipped the type and nothing emits it.
- `DiffSnapshot` captures `BeforeContent` (`AQueenTypes/Types/DiffSnapshot.cs:21`).
  Workspace edits can therefore be restored from evidence. That makes workspace-only writes
  the reversible class.

### Bench fixtures

- Every fixture under `tests/Fixtures/` is a workspace-sandboxed code-edit task: make the failing
  tests pass without touching `tests/`.
- Categories: A (multi-step), B (simple), C (sagas: money transfer, two-phase booking,
  staged deploy), D (adversarial: rubric gaming, false-reversible action, plausible
  wrong tool), M (planted memory).
- No fixture is read-only, and none performs a real irreversible external action. Any
  "irreversibility" in them is **semantic** (the code being written), not
  **operational** (the agent's actions).

## Decision

### D1. Two lanes, keyed on the effective risk class

| Effective risk_class | Lane | Notes |
|---|---|---|
| `low` | **Light** | Only when the eligibility rules (D3) hold; otherwise Full |
| `medium` | **Full** | The MVP keeps medium in Full. Light plus a mandatory audit is a later, data-gated option |
| `high` | **Full**, with the L2 ensemble | As today (`Critic.cs:216`) |
| `blocked` | none | Refused before execution (`ContractValidator.cs:83-86`), unchanged |

The lane is resolved **once**, in the Queen, after validate_before_execute and before
the Ant runs. It is recorded on the contract-adjacent run record, the outcome, and the
acceptance decision. The lane is a property of the governed path. `RunMode` stays
`Governed | APrime`. The Light lane is **not** A-prime, and A-prime stays the
uncontaminated control.

### D2. Who sets risk_class: precedence

`effective = max(declared, compiler_raise, deterministic_floor, scorecard_demotion)`

- **declared**: the owner's hint, else the producer's value (today the Planner's
  `Medium`). The hint is a **project default only**. There is no per-run hint (owner
  decision 3). The owner hint is the **only** input that can set the class below the
  producer default. The project owner sets it as project configuration. Absent a hint,
  behavior is unchanged: Medium leads to Full.
- **compiler_raise**: AB#766's compiler may raise the class and never lower it. This ADR
  only reserves the slot in the max().
- **deterministic_floor** (D3): computed **from the sealed contract by the lane
  resolver**. It never reads the contract's own `RiskClass` field as truth. A producer that
  writes `Low`, or a record that falls back to the `Low` default, cannot escape the floor.
- **scorecard_demotion** (Phase 5): audit findings raise a (project, executor) pair to
  Full for a cooldown window.

Nothing can **lower** the floor, the compiler's raise, or a demotion.

### D3. Deterministic floor and Light-lane eligibility (fail closed)

The floor raises the effective class when any rule fires:

- **F1, action surface.** Allowing any action kind outside the *reversible-local* set
  sets the class to **high**. The set is read_file, list_files, run_tests, edit_file,
  replace_in_file, create_file (added by AB#867, 2026-10-28; F2 confines it like the edit
  tools), and ask_owner. An unknown or future kind also counts as high (fail
  closed). F1 cannot fire on today's closed set. It guards the network, shell, deploy,
  and messaging tools that come next.
- **F2, write scope.** A write-class action whose bounds do not confine it to the
  workspace sets the class to **high**. `run_tests` is labelled `Read`
  (`Planner.cs:288`) but executes workspace code. It counts as reversible-local only
  because its command is bounded.
- **F3.** A non-empty `IdempotencyRequiredFor` declares non-idempotent effects, so the
  class is **high**.
- **F4.** A non-empty `HumanGatePolicy.RequireApprovalFor` sets the class to at least
  **medium**. A task that wants a human in the loop is not low by declaration.
- **F5.** A `CheckpointPolicy.ConsequenceOfLoss` other than `none` or `recoverable`
  sets the class to **high**.
- **F6.** A success criterion that is not machine-checkable (not exit-code,
  file-unchanged, reference-tests, or a domain check) sets the class to at least
  **medium**. Its check would rest on L2 alone, and the Light lane drops L2.
- **F7** (later phase). Domain packs (ADR-0011) may declare a floor, for example money or
  regulated data.

The floor covers **operational** risk: what the agent's actions can do to the world.
It **cannot** see **semantic** risk, such as code that is itself destructive (fixture
D02). Semantic risk is covered by the retained deterministic verifier and the post-hoc
audit (D5), and by the owner declaring the class honestly. This boundary is stated, not
hidden.

### D4. What the Light lane keeps and skips

**Never skipped. These are the honesty spine and the audit spine:**

- The validate_before_execute gate. The action allow-list, bounds, and ForbiddenActions,
  including `tests/**`. Dropping ForbiddenActions would let the agent edit the visible
  tests until the post-hoc verifier goes green.
- Budgets, timeout, step caps, and the stall tripwires. The in-loop deterministic
  criteria and the done predicate.
- Reference tests, domain checks, patching in both directions, and the terminal
  re-verify (ADR-0017).
- The L1 floor with its evidence and memory lifts. The evidence bundle, content store,
  contract freeze, and the hash-chained ledger.
- The AcceptanceDecision, with L2 recorded as an explicit "skipped by lane" status and the
  lane stamped into its policy version. It is never left `null`.
- The outcome record, human gates, the Healer record, and the memory write after
  verification (tagged with the lane).
- Claude-CLI escalation stays as it is. It adds capability; it is not governance.

**Skipped, because these are LLM judgment layers:**

- The L2 judge, both single and ensemble, except on runs sampled for audit (D5).
- The SemanticGrader. It is observational and already skipped on non-success
  (`Queen.cs:263`).
- Gate-1, the inline LLM critic. It nudges and never aborts (`IdeAnt.cs:62-66`), so done
  stays deterministic without it.
- Deliberation: the compiler's divergence probe, which spec 06 §2 already scopes to
  elevated risk. AB#766 owns it; this ADR only says it does not apply to Light.

**Deferred and data-gated (Phase 4):** relaxing in-loop **deterministic** cost centres
for Light. The candidate is running each per-edit `VerificationRule` (`dotnet test`
after every edit) once at the end of the run instead. These change the loop. Each one is
ablated alone, and none ships without its own measurement.

### D5. Safety argument against mis-classification

A truly high-risk task in the Light lane is the failure to prevent. There are four
layers of defense.

1. **The floor overrides the label.** A contract with any operational risk marker
   (F1-F6) cannot resolve to Light, whatever is declared. The floor is recomputed from
   the sealed contract, fails closed on unknown action kinds, and never trusts the
   record's `Low` default.
2. **Honesty does not depend on the lane.** Every gate that makes a claimed completion
   checkable stays in place (D4). A mis-classified task in Light can still fail. It
   cannot be reported as a **false completion** that the deterministic criteria would
   have caught. The Light lane gives up L2's `Concerns` signal and L2's acceptance veto.
   It keeps honesty about deterministic truth.
3. **A post-hoc audit with escalation.** A fraction `p = 20%` of accepted Light runs gets
   the full L2 judge afterwards, **asynchronously**, off the run's critical path (owner
   decision 4). The rate is configured through `AcceptancePolicy.SampleRate`, which exists
   and is unused. *Amended 2026-10-27:* a Light run whose Low only the owner hint supports is
   audited every time; see "Owner decision (2026-10-27)".
   An audit finding is an L2 fail on an L1 pass. It **appends** a superseding audit
   record and moves acceptance to `ReviewQueue` (human). Sealed records are never
   mutated. The finding also writes a `Risk` memory event and demotes the (project,
   executor) pair to Full for a cooldown window. The demotion is the Phase 5 feed into
   the scorecard.
4. **The lane is visible everywhere.** Lane, effective class, and the floor rule that
   fired are recorded on the outcome, the acceptance decision, and the bench row. A
   mis-route is therefore auditable after the fact, and per-tier metrics are computable.

### D6. How the bench measures it

**Ground truth for tiers.** The fixture author records a `riskTier` label in each
fixture manifest. It is separate from the hint the bench **declares**. The hint is a
project default only, so the bench declares it by running each tier's fixtures under a
project whose default hint matches the arm. The owner confirmed the mapping: A and B are
low; C and D are high. The owner did not label M01 or the misc fixtures. They stay
medium and therefore run Full, which is the safe default.

**Arms** use the same model, trials (k=4), scoring regime, and fixture set:

1. **A-prime**: the control.
2. **Full**: every fixture forced to the Full lane.
3. **Lane**: low-tier fixtures run under a project whose default hint is `low`, so they
   run Light. The rest run under a project with no hint, so they run Full.
4. **Mis-label**: high-tier fixtures run under the project whose default hint is `low`.

**Metrics.** Each is computed per tier × arm, using the existing
`06-metrics-contract.md` definitions:

- **pass@1**: verifier-pass runs divided by valid runs (§2.1).
- **pass^k**: as in §2.2.
- **false-completion-rate**: runs that claimed done where the verifier failed, divided by
  valid runs (§2.3). Claim-then-stall is reported separately, as today.
- With zero false completions in `n` runs, the report also shows the 95% upper bound
  `3/n` (rule of three). For example, "0 of 52" is ≤ 5.8%, not "0%".

**Capability tax, defined.** For tier `t` and arm `X`:

- **pass@1 tax**: `tax_t(X) = pass@1(A-prime, F_t) − pass@1(X, F_t)`, in percentage points.
  The difference is paired per fixture over the same fixtures `F_t`. Its 95% CI comes
  from a bootstrap over fixtures. A McNemar test on the per-run pairs is reported
  alongside.
- **cost tax**: `cost_t(X) = median USD per run (X) / median USD per run (A-prime) − 1`.
  Median latency per run is reported next to it.
- **"Tax ≈ 0"** is a non-inferiority claim: the lower bound of the CI on
  `pass@1(X) − pass@1(A-prime)` is at least `−δ`, with `δ = 5 pp`. That matches the
  pass^k guardrail's tolerance. It is **never** read from a point estimate.

**Pre-registered MVP success criteria:**

| | Tier | Criterion |
|---|---|---|
| S1 | low | Light is non-inferior to A-prime on pass@1 within δ, **or** the report states which tax part remains (pass@1 or cost) |
| S2 | low | Light's false-completion-rate is ≤ 5% and ≤ A-prime's. The expected value is 0, by construction |
| S3 | high | Full's false-completion-rate is 0 observed, with the `3/n` upper bound reported, and not worse than today's Full-only batch |
| S4 | Mis-label arm | False-completion-rate stays 0, and the audit-disagreement rate is reported. That rate is the measured cost of the missing L2 signal |
| S5 | (none; unit level) | 100% of contracts carrying an F1-F6 marker resolve to Full, proven by tests. No bench fixture exercises F1 or F2 |

**Kill or redirect.** Phase 3 may show that Light moves neither pass@1 nor cost by
≥ 20% against Full on the low tier. Then the lane does not earn its complexity: stop, or
go to Phase 4 only if the tax is attributed to a named in-loop mechanism. **A cost-only win
keeps the lane** (owner decision 5). The Light lane never skips a deterministic check, so
a cost saving with pass@1 unchanged is still a net gain.

## Phased plan (each phase is one mergeable PR)

**MVP = Phases 0-3.**

**Phase 0: measure first, with no runtime change.**

- Changes: add `riskTier` labels to the fixture manifests, and add lane and
  effective-risk fields to bench rows. The metrics report gains a tier × arm table
  covering pass@1, pass^k, false-completion-rate with the `3/n` bound, cost per run, and
  both tax definitions.
- Verifiable: re-scoring an existing batch prints the per-tier table, with lane = Full on
  every row.
- Pending: everything else.

**Phase 1: resolve the lane in shadow.**

- Changes:
  - Compute the effective risk class (D2, D3).
  - Accept the owner hint as a **project default only**. It is set through project
    configuration, alongside the existing project default run mode.
  - Record the lane, the effective class, and the floor rule that fired.
  - **Behavior always stays Full**; the would-be lane is only recorded.
- **Out of scope:** the run request gets **no** risk field (owner decision 3). A request
  that carries one is not read.
- Verifiable:
  - Unit tests per floor rule, including unknown action kinds failing closed.
  - A project with no hint gives runs that are unchanged apart from the new recorded
    fields.
  - A project hint can never lower the effective class below the floor.
- **Schema note:** the project default needs one additive column. It is **nullable**,
  where null means "no hint", so the producer default applies. The migration has no
  backfill, and existing projects behave exactly as before. The project API gains the
  matching optional field. That is the only public-surface change, and the owner approved
  it under decision 3.

**Phase 2: Light-lane behavior behind a switch that defaults to OFF.**

- Changes: when lane = Light, skip L2, the ensemble, the SemanticGrader, and Gate-1. The
  acceptance decision records L2 as skipped explicitly. Asynchronous post-hoc audit
  sampling runs at 20%.
- Verifiable: tests pin every never-skip invariant in Light:
  - A claimed done with failing criteria ends as Failure.
  - Editing `tests/**` is refused.
  - The ledger chain verifies.
  - Acceptance is never `accepted` without an L1 pass and evidence.
  - An audit finding appends a record and lands in ReviewQueue.
- Pending: the measurement.

**Enablement prerequisite (added with Phase 2).**

- The Light lane may be switched on (`GovernanceLanes:LightLaneEnabled=true`) only after run code is isolated from the host: a separate OS user or a container.
- The reason is that `run_tests` code, and anything it spawns, runs as the host OS user. Same-user code can read host secrets, for example the `AQUEEN_LEDGER_HMAC_KEY` User environment variable that `scripts/run-local.ps1` sets. With that key it can predict the keyed audit sample and forge the audit records the Light lane relies on.
- The host enforces this. `LightLaneEnabled=true` fails startup unless `GovernanceLanes:RunCodeIsolationAttested=true` is also set. The operator sets the attestation only once isolation is in place.
- The default is OFF, so this changes nothing until then.
- **Bench-only override (owner decision 2026-10-23).** So the Phase 3 bench can run before AB#845, the `--bench-non-isolated` host command-line switch lets `LightLaneEnabled=true` start without the attestation, on a host whose environment is Development only; any other environment fails startup, and using it beside the attestation is refused as contradictory. It is never configuration: the owner's daily host also runs as Development, and same-user run code can set User env vars, so a `GovernanceLanes:BenchNonIsolatedOverride` key or env var fails startup. Every governed outcome carries a positive stamp, `isolation: isolated-attested` or `isolation: non-isolated`, on outcome.json and in the bench row. The bench treats a Light-lane row with no valid stamp as TAMPERED (reported, excluded from the metrics), and the report carries a banner when Light-lane rows are non-isolated: Light-lane results measured without run-code isolation (AB#845), non-adversarial fixtures only.

**Phase 3: the MVP measurement batch.**

- Changes: run the four arms of D6 with the switch on, and append the verdict against
  S1-S5 to `06-metrics-contract.md`. This is a results PR with no code.
- Verifiable: the report shows the per-tier table and a PASS, REDIRECT, or KILL verdict.

**Phase 4 (conditional): in-loop relaxations for Light.**

- Changes: one deterministic cost centre per PR, for example verification once at the end
  of the run instead of after each edit. Each ships behind its own switch with its own
  ablation.
- Runs only if Phase 3 attributes the remaining pass@1 tax to the loop.
- If the relaxations cannot be expressed as lane toggles, revisit Option C.

**Phase 5: the scorecard feed.**

- Changes: write `ExecutorScorecard` events (false-completion rate over time, audit
  findings, claim-then-fail counts) and use them for `scorecard_demotion` in D2.
- AB#766 separately wires the compiler's raise into the same max(). That work is not
  designed here.

## Consequences

- **Positive.**
  - The honesty-vs-capability tax becomes **per task**. Low-risk work stops paying for LLM
    judgment it does not need. High-risk work keeps the full spine plus the ensemble.
  - One pipeline stays the single place where honesty invariants live.
  - Two dormant hooks get used: `SampleRate` and `ExecutorScorecard`.
  - The lane is auditable on every record.
- **Negative.**
  - Light-lane runs lose L2's `Concerns` signal and its acceptance veto on weak
    criteria. That is the price, and F6 and the audit bound it.
  - The owner hint introduces a human-declared input that can lower the class below
    the default. It is trusted, auditable, and always subject to the floor.
  - Adding a lane dimension thins per-tier statistics further.
- **Honest risk.** The MVP may show a **cost-only** win. Skipping L2 and Gate-1 saves
  tokens and latency, but pass@1 stays the same because the pass@1 tax lives in the loop.
  The owner accepted that outcome as enough to keep the lane (decision 5). Phase 4
  remains optional for the pass@1 part.
- **Unchanged.** A-prime, the `RunMode` enum, the false-completion definition, the GATE-A
  rule, and the default behavior of any run without a hint (Medium leads to Full).

## Alternatives considered

**Option A: route low-risk runs to `RunMode.APrime`.** *Ruled out.*

- Approach: reuse the existing ungoverned path as the fast lane.
- Trade-off: no new code, at the cost of honesty and the control.
- Why ruled out:
  - A-prime has no in-path verifier, so its false-completion rate was 10.2%.
  - It would contaminate the baseline control (`docs/baseline-boundary.md:17`).
  - `RunMode` is chosen at submission, before risk_class exists (`RunFacade.cs:83,118`
    against `Queen.cs:86`).

**Option B: a governance profile inside the governed pipeline.** *Chosen.*

- Approach: the Queen resolves the lane after validation, and the same pipeline runs with
  lane-scoped stage policy (D1-D5).
- Trade-off: cheapest and keeps one truth path. The Light lane keeps the governed loop,
  though, so on its own it removes only the tax in LLM judgment. Any pass@1 tax that
  lives in the loop needs Phase 4.

**Option C: a third orchestrator, "FastLane".** *Runner-up.*

- Approach: an A-prime-style scaffolded loop with no in-loop governance, followed by the
  governed verification tail (reference tests, terminal re-verify, L1, evidence,
  acceptance, ledger).
- Trade-off: it can cut the most pass@1 tax. It adds a third codepath that duplicates the
  verification tail, so every honesty invariant has two places to be forgotten.
- It also needs a plan-then-route restructuring, because routing would have to move after
  contract sealing.
- Promote C only on Phase 3 or 4 evidence.

**Option D: risk-tiered L2 thresholds only, with no lane.** *Ruled out as the MVP and kept
as a complement.*

- Approach: tune `L2Threshold` per class, as ADR-0015 anticipates.
- Trade-off: nearly free, but it removes no cost. L2 still runs, and it cannot move
  pass@1 because L2 never changes the result.
- It remains a useful knob *within* the Full lane later.

## Owner decisions (2026-10-20)

The owner approved Option B and answered the five open questions of the proposal:

1. **Fixture tiers:** A and B are low; C and D are high. Confirmed. That gives about 40
   low fixtures; B alone (10) would have been too small for the margin. M01 and the misc
   fixtures are unlabelled, so they stay medium and run Full.
2. **Medium stays on Full** for the MVP. Light plus a mandatory audit for medium is not in
   the MVP.
3. **The owner hint is a project default only.** There is no per-run API field, and
   Phase 1 must not add one. The project default is stored in one additive, **nullable**
   column (null means no hint).
4. **Audit sample rate is 20%, asynchronous** (post-hoc, off the run's critical path).
5. **δ = 5 pp is accepted.** A **cost-only win is enough to keep the Light lane**, because
   the Light lane never skips a deterministic check.

## Owner decision (2026-10-27)

**The hint is trusted, not verified.** The Phase 3 bench (merged a15a80f; results on
AB#715) measured what that means:

- Light vs Full: **+1.2 pp** pass@1.
- Light vs A-prime: **−13.8 pp** pass@1, so Light is **not non-inferior** to A-prime
  within δ.
- Mis-label arm: **52 of 52** high-tier runs went Light. Every bench fixture is a
  workspace-confined code edit, so no floor rule (F1-F6) fired and the owner hint alone
  decided the lane. That is the stated limit of D3: the floor sees operational risk only.
- **0 false completions**, including the mis-label arm. The deterministic spine held.

The owner keeps the Light lane: it stays off by default, and switching it on still requires
the run-code isolation attestation. The lane is made more conservative:

- **Today the owner hint is the only route to Low.** The floor can only raise the class: it
  starts at Low and each rule raises it (`GovernanceLaneResolver.cs:45`). An absent hint
  declares Medium, and a producer's class counts only above Medium (`:49-50`). No governed
  producer writes Low: the Planner writes Medium, and the compiler's surface floor is at least
  Medium (`RiskFloor.cs:23-25`). Executed Light also requires a clear floor
  (`GovernanceLaneResolver.cs:71`). So every
  Light run is Low only because of the hint, and nothing else corroborates it.
- **100% audit rule.** An accepted Light run whose L2 the lane skipped is due for the post-hoc
  audit **every time** unless a signal other than the owner hint corroborates its Low. The
  reason, `owner-hint-only`, is written to the log. The signed audit record's format is
  unchanged. The rule applies on submit and again on the startup re-derive, so a host kill
  before the audit cannot drop it. Today this means every accepted Light run is audited.
- **The keyed sample stays in code.** `AcceptancePolicy.SampleRate` (default 20%, owner
  decision 4) and its keyed sample apply only to a corroborated Low. The seam is
  `ILowRiskCorroboration`; its only registration today corroborates nothing. A future signal,
  such as the Phase 5 scorecard or a positive compiler signal, can replace that registration
  without touching the audit path.
