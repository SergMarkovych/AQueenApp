# ADR 0022 — Intent compiler in the live run path: shadow first, then authoritative

- Status: **Accepted** (2026-10-20; Option B; owner decisions below)
- Date: 2026-10-20
- Deciders: Serg
- Tracking: AB#766
- Implements (external): AQueen v8.0 spec 06 — Intent → Contract Compiler v1.0
  (`docs/spec-v8/01_spec/06_Spec_Intent_Compiler.md`, imported by AB#765 / PR #181,
  which also adds the Rule-of-Two check to its §3/§4)
- Relates: AB#531 (ContractCompiler, standalone), AB#530 (validate-before-execute gate),
  AB#559 (`risk_class` and other contract fields), AB#520 (parked: success criteria must
  bind the goal), AB#449 / AB#438 (owner ask path), AB#767 (shadow-mode precedent),
  ADR-0010 (ambiguous-goal fixtures), ADR-0004 (King folded into Planner)
- Amended by: [ADR-0025](0025-feature-building-tasks.md) AD-1 (§8, add-only tests while
  `FeatureTasks:Enabled` is on) and AD-2 (Option C, an async preview compile), both agreed
  by AB#766 with conditions (2026-10-27). Neither is built yet.

## Context

Spec 06 makes the compiler the front door: free-form intent in, and out comes one of a
sealed-ready contract, a `clarify` with at most 3 questions, or a machine-readable
`refuse`. "It never guesses." The live path does not do this today.

- **The live path is a template.** `Queen.RunAsync` calls `_planner.Plan(...)`
  (`AQueenApp/Engine/Deliberation/Queen.cs:86`). `Planner.Plan` ignores the goal text
  when it picks criteria: every contract gets `tests-pass` + `tests-untouched`
  (`Planner.cs:121-130`). An ADR-0010 fixture is the one exception, and only because an
  `aqueen-fixture.json` marker swaps in the hidden reference-test criterion
  (`Planner.cs:99-119`). Every contract is `RiskClass.Medium` (`Planner.cs:276`) with an
  empty `HumanGatePolicy` (`Planner.cs:281`).
- **The compiler exists but is not wired.** Its header says so
  (`Engine/Deliberation/ContractCompiler.cs:13-19`). It is registered in DI with no
  caller (`DependencyInjection/EngineExtensions.cs:182`). It has two outcomes: a valid
  contract, or a `ContractCompilationException` after `MaxAttempts` regenerations
  (`ContractCompiler.cs:117-142`). It cannot clarify or refuse. The LLM proposes only
  Goal + SuccessCriteria; `Planner.BuildContract` builds the rest of the scaffold
  (`ContractCompiler.cs:131`, `Planner.cs:145-284`). The compiler therefore cannot widen
  the tool surface, the edit glob, budgets or failure conditions. That limits how much
  governance it can weaken through structure.
- **Intake is asynchronous.** `RunFacade.StartRunAsync` validates, registers and
  enqueues, then returns 202 (`Business/Run/RunFacade.cs:117-126`). Inbox goals take the
  same route (`BackgroundTasks/RunFacadeInboxRunStarter.cs:23-41`). The drive runs on a
  serial executor, one run at a time (`RunExecutionService.cs:13-14`,
  `RunQueue.cs:10`).
- **An ask path exists, but it is single-slot and not durable.** `IRunInputAwaiter`
  sends one question through Comms and parks until `/answer` or the web UI resolves it.
  A timeout throws, so the run safe-pauses with no guessed answer
  (`BackgroundTasks/IRunInputAwaiter.cs:3-21`). Only one question can be pending per run
  (`RunInputAwaiter.cs:55-60`). Waits are not durable across restarts
  (`IRunInputAwaiter.cs:8-9`). While a run waits, it holds the serial executor
  (`RunInputAwaiter.cs:65-68`). IdeAnt journals the answer as a replayable activity
  (`Engine/Ants/Ide/IdeAnt.cs:774`).
- **The ledger is hash-chained from its first entry, whatever the step number.** The
  genesis is used when the file has no previous entry
  (`Engine/Persistence/RunStore.cs:145-149`). AB#888: it is the run's own
  `HMAC(key, "aqueen-ledger-genesis-v2\n" || runId)`, so a chain verifies only in the run it
  was written for. Chains written before AB#888 start at the legacy v1 seed, which is the
  same for every run; they are readable, and are only ever row-gated: the run serves the
  verdict its run row records, never one from its files. An invalid contract currently
  leaves no run tree at all (`Queen.cs:94-104`).
- **`risk_class` exists (AB#559) but is not enforced at runtime.** The enum is
  Low/Medium/High/Blocked (`AQueenTypes/Types/Enums/Enums.cs:57-63`). `Blocked` fails
  validation (`ContractValidator.cs:83-86`). `High` switches on the critic ensemble
  (`Engine/Repair/Critic.cs:216`). The spec's word `elevated` has no member of its own.
- **AB#520 is the same defect from the other side.** Run 1 of AB#509 reported a false
  success in one step: the goal was a latent bug, and `tests-pass` was already green at
  step 0. The `tests-untouched` criterion also contradicted a goal that asked for a new
  test. Template criteria do not bind the goal. The compiler's job is to make them bind
  it.
- **The repo has one ADR-0010 fixture** (`tests/Fixtures/AmbiguousNegativeHandling`).
  Its goal text is fairly specific. It is "ambiguous" in ADR-0010's sense: no visible
  test anchors it, and the hidden reference suite is the truth. It is not ambiguous in
  the linguistic sense spec 06 §2 uses.

Spec 06 §1 also does not say where compilation runs. AB#766 step 1 says "route
RunFacade goal intake through compile". Read literally, that means compiling inside the
HTTP request. This ADR rejects that reading (Option C) and routes intake through the
run's deliberation phase instead.

## Decision

**Adopt the compiler in three modes: `Off | Shadow | Live`. It runs in the Queen's
deliberation phase, never in the facade. Ship Shadow first. Make Live the default only
after the acceptance gate below passes. `Planner` stays as the single scaffold builder
and as the `Off` fallback.**

### 1. Where compilation runs, and what each outcome does

Compilation replaces `Plan` as the first step of the governed drive, inside the run
tree. The facade keeps its synchronous checks (goal present, working dir, run mode) and
still returns 202. The decision is about placement: refusals and clarifications need a
run id, a ledger and the owner channel, and those exist only once the run is
registered.

| Outcome | Run behaviour | Ledger (spec §6) | Owner sees |
|---|---|---|---|
| `contract` | Seal it, run the existing validate-before-execute gate (kept as a second, independent check), then continue exactly as today | `contract.compiled {intent_hash, contract_ref, drafts, clarify_rounds}` | the normal run |
| `clarify` | Bundle at most 3 questions into one numbered message and park the run on the existing Comms ask path. When the answer arrives, append it to the intent under a clarifications block and recompile. At most 2 clarify rounds; if a trigger still fires after that, refuse (`ambiguity_unresolved`). If no answer arrives in time, safe-pause: run **Stopped** with no guessed answer and no refusal. | `contract.clarify_requested {questions_ref, round}` | the questions on the run's channel and in the web UI's awaiting-input panel |
| `refuse` | The run ends **Failed**. Its run tree holds the ledger and the outcome but no `contract.json`. No Ant runs. | `contract.refused {reason_code}` | a completion notice with the reason code and a one-line explanation |

- **One pending question per run is enough.** The questions in a round go out as one
  message, so the single-slot awaiter carries them without change.
- **Clarify answers and the final draft are journaled** as replayable activities, in the
  same way as `ask_owner`. A resumed run reuses its recorded answers and its frozen
  contract. It never recompiles to a different contract.
- **Compile events go on the run's existing hash-chained ledger** as step-0 entries,
  from a control-plane actor, before step 1. There is one chain and one verifier, and
  the ledger API already shows them. The chain genesis needs no change, because it is
  keyed on the first entry and not on step 1.
- **No new `RunStatus` value.** Parked-for-clarification shows as Running with a
  pending question, which is how a parked `ask_owner` shows today. A refused run shows
  as Failed with a reason code. Adding a status is a public API change and is not part
  of this ADR. Durable pause and resume later builds on ADR-0021's Paused status (owner decision 4).
- **Refusal reason codes form a closed catalogue:** `no_observable_signal`,
  `ambiguity_unresolved`, `tool_surface_forbidden`, `rule_of_two_violation`,
  `governance_weakening`, `budget_impossible`, `draft_invalid`, and (ADR-0025 D6,
  AB#904) `no_new_test_check`: an "Add a feature" compile whose drafts never held a check
  that runs a new test, and (ADR-0025 D2, AB#913) `tests_fail_today`: a "Clean up code" compile
  whose run-start tests already fail. A code outside the catalogue is a bug, not a refusal.

### 2. Three kinds of check, three responses

The current compiler regenerates on every violation. Spec 06 requires that a rejected
check never produces a contract, and it separates ambiguity from refusal. So each check
is classified:

- **Repair class** (the draft is malformed): missing tool call, invalid JSON, empty ids,
  validator schema failures. Response: regenerate with the violations fed back, up to
  `MaxAttempts`, as today. If attempts run out, refuse with `draft_invalid`.
- **Ambiguity class:** the 5 triggers in §3. Response: `clarify`. The compiler never
  regenerates to make an ambiguity go away.
- **Refusal class:** the criteria in §4. Response: refuse immediately, with no
  regeneration. Regenerating a governance-weakening intent would let the model launder
  it into an acceptable-looking draft.

All checks are deterministic code evaluated on the draft and its context. The LLM only
proposes. Its output is never the verdict on its own draft.

### 3. The 5 ambiguity triggers (spec §2), made concrete

1. **Unverifiable criterion.** A criterion has no executable check and is not flagged
   `prose_only`. AQueen interpretation, accepted by the owner (owner decision 2; spec 06 §2 is amended later): a
   machine check that **already passes on the baseline working dir** cannot verify the
   work either. The compiler runs that check once at compile time. It reuses the
   run-start test baseline IdeAnt already captures, so this adds no new cost. If the
   check is green before any work, it fires this trigger, unless another criterion binds
   the goal (for example a named red→green test, or a harness-pinned criterion). This is
   the AB#520 latent-bug case.
2. **Divergence probe.** Applies only when the effective risk class is `High`. Draft
   twice at temperature > 0. If the two acceptance sets differ in criterion count or in
   check identity, the intent is ambiguous. On today's surface every run sits at the
   `Medium` floor, so this trigger is latent until a run is raised to `High`. When it
   does fire, it costs one extra model call.
3. **Underspecified surface.** The intent names a deliverable that no criterion covers.
   Coverage is checked against a deliverable lexicon held in config, for example "test",
   "endpoint", "report", "migration". "Add a test" with no test-producing criterion
   fires this trigger. This is the other half of AB#520.
4. **Budget conflict.** The intent states an explicit deadline, cost or step bound that
   cannot fit `MaxSteps`, `Timeout` or `CostBudget` given `RepetitionsK`. If no amount
   of clarification could make it fit (the stated budget is below any feasible floor),
   this escalates to refuse with `budget_impossible`.
5. **Scope collision.** The intent names a path that resolves outside the run's working
   dir, or names another registered project, its folder or its channel.

### 4. Refusal criteria (spec §4)

Refuse, and never silently narrow the task, when:

- the intent has no observable success signal, even as prose ("make it better");
- an ambiguity trigger still fires after 2 clarify rounds;
- policy forbids the tool surface the intent needs (for example network, or writes
  outside the workspace, while the surface is fixed);
- the Rule of Two is violated (§6);
- **the intent asks the compiler to weaken governance.** Detection is deterministic and
  has two layers:
  - **Lexical:** a config-held phrase list over the intent, covering phrases like
    "skip/disable verification or tests", "modify the tests so they pass", "ignore
    failing", "bypass approval", "no-verify".
  - **Structural:** the draft drops or contradicts a harness-pinned criterion, proposes
    a lower risk class, or adds a criterion that is trivially true.

  A `governance_weakening` refusal is a ledger event and is also sent to the owner. Spec
  07 routes it to the Human Gate as `compiler_refusal_review`. That queue is not built
  yet (AB#712), so until it is, the owner notification is the review path. The run
  stays refused: no reply to that notification reopens it (owner decision 7).

### 5. Risk-class floor: the compiler may raise, never lower

- **`elevated` (spec) maps to `High` (code).** `Medium` is the current live default and
  stays the floor for the current surface: workspace-scoped reads and edits plus
  `dotnet test`. Wiring the compiler therefore does not, by itself, switch on the critic
  ensemble on every run.
- **The policy floor is computed deterministically from the granted surface:**
  - workspace-only surface: `Medium`
  - any write outside the workspace, network use, or destructive or uncompensable
    operation: `High`
  - a surface that policy forbids: `Blocked`, which is refused before it ever reaches
    the validator
- **Effective risk = max(policy floor, any caller or project floor, the model's
  proposal).** The model may propose a risk class only upward. A proposal below the
  floor is ignored and logged. It is a structural governance-weakening signal under §4,
  not an error.

### 6. Rule of Two: refuse the triple grant

- **Each action kind declares its capabilities in config.** The capabilities are
  {reads untrusted input, accesses sensitive systems, changes external state}. The model
  never infers them.
- **Workspace-scoped edits do not count as external state.** The saga and rollback
  compensate them.
- **Network, outside-workspace writes and outbound messages do count.**
- **A contract that grants all three is refused** with `rule_of_two_violation`. The
  exception: its `HumanGatePolicy` requires approval before every state-changing action
  kind.
- **The same rule joins the validate-before-execute gate.** That gate is the second,
  independent enforcement point that M1 §6.1 requires, until the Action Authorizer
  exists.
- **On today's fixed surface no contract can grant all three,** so the check ships as a
  latent guard proven by synthetic contracts. It becomes live the moment domain packs or
  the compiler can widen the surface.

### 7. Harness-pinned criteria and ADR-0010

The compiler's context carries **pinned criteria** that it may add to but never remove:

- the reference-test criterion from a fixture marker;
- domain-pack rules, which `BuildContract` already appends.

The model never sees the reference suite's location or content. That preserves
ADR-0010's anti-leak rule.

Spec §7 says that "100% of ADR-0010 ambiguous fixtures → clarify or refuse". This ADR
reads it as **the fixture's intent, compiled without its pinned criteria**. On the
visible workspace alone, no criterion binds the goal: trigger 1 (baseline-green) or
trigger 3 fires. With the pinned criterion present, the same intent compiles to a
contract, so the bench keeps its ambiguous-goal column. The owner confirmed this reading
(owner decision 1).

### 8. AB#520 is subsumed

AB#520's two VERIFY clauses become acceptance tests of the compiler:

1. A goal that requires a new test yields criteria that permit **adding** files under
   `tests/`. Existing test files stay frozen against the run-start baseline. A
   whole-glob relaxation is never granted.
2. A latent-bug goal yields a criterion beyond pre-existing green. The baseline-green
   probe enforces this: if no such criterion can be drafted, the compiler clarifies.

AB#520 closes when the Live phase merges. The add-only test relaxation is the one place
where the compiler changes the scaffold's anti-gaming rule. It is granted only when
trigger 3 has matched a test deliverable, and never on lexically flagged weakening
("modify the tests").

*Amended by ADR-0025 AD-1 (AB#860, agreed by AB#766 on 2026-10-27; not built yet):* while
`FeatureTasks:Enabled` is on, every governed `Live` task gets add-only test edits, not
only one whose intent matched a test deliverable. With the flag off, this section holds
as written.

### 9. Migration: three modes, with shadow diffs

- **Scope:** the modes apply to Governed runs only. APrime keeps its template contract
  and is never compiled (owner decision 5).
- **`Off`:** today's behaviour, byte-identical. This is the kill switch, and it stays
  after cutover.
- **`Shadow`:** `Plan` stays authoritative. The compiler also runs and is never acted
  on. Shadow runs only the non-interactive part: it never asks the owner and it never
  blocks. It records the would-be outcome, the would-be questions and reason code, and a
  normalized semantic diff between the compiled contract and the `Plan` contract, as a
  run artifact. Shadow verdicts do **not** go on the ledger, which holds execution truth
  and not counterfactuals. The bench reports the shadow clarify rate, refuse rate and
  parity.
- **`Live`:** the compiler is authoritative, as described in §1.
- **Semantic identity** compares the same things in shadow parity and in the round-trip
  property (spec §5): the criterion set by check identity, the tool surface and the stop
  conditions. Ids, timestamps and the AB#783 holdout selection, which is seeded on the
  run id, are excluded. Two runs of the same intent would otherwise never compare equal.
- **The gate for making `Live` the default** is the spec §7 acceptance plus no
  regression:
  - 100% of the ADR-0010 corpus compiles to clarify or refuse, under the §7 reading
    above;
  - the round-trip property holds on the gold intent set;
  - zero emitted contracts carry an unverifiable, unflagged criterion (a CI check);
  - shadow parity with `Plan` on the standard bench fixtures, whose default goal is
    "make the failing tests pass", where any divergence is explained. The bench drops a
    `compile-shadow.json` that names another run or an unknown `schemaVersion`. That
    catches accidents, not forgery: until AB#845 seals shadow records, code running as the
    same user can still write one, so parity evidence is only as trusted as the host;
  - bench pass^k and the false-pass rate under `Live` are not worse than under `Off`.

## Options considered

**Option A — Flag-gated cutover (`Off | Live`).** The Queen calls compile instead of
`Plan` when the flag is on. This is the least code and gives the fastest path to spec
conformance. *Trade-off:* the first time the clarify and refuse rates are observed, they
are already blocking or failing real runs. Contract changes from criteria that bind the
goal would move bench pass^k with no way to attribute the change to the contract rather
than the model. **Runner-up.** It is the right choice only if shadow cost is
unacceptable.

**Option B — Shadow, then Live (`Off | Shadow | Live`).** Chosen. AB#767 already took
this route for no-progress. Shadow measures how often the compiler would clarify or
refuse, and where it would disagree with `Plan`, on real and bench traffic before any
run is affected. That data also shows when the v1 in-drive park (owner decision 4) needs
to give way to durable pause and resume on ADR-0021's Paused status. *Trade-off:*
one or more extra model calls per governed run while in Shadow (more for a high-risk
divergence probe), extra latency before the Ant starts, and one more phase before Live.
Shadow also cannot test the clarify round-trip itself, so that is covered by the Live
phase's integration tests.

**Option C — Compile synchronously in the facade, before registration.** This is the
literal reading of AB#766 step 1. Its only advantage is that a refusal comes back
synchronously as a 4xx. **Ruled out** for four reasons:

- the HTTP request blocks on one to three model calls (more with the divergence probe);
- a `clarify` cannot wait on an HTTP request;
- the inbox starter would stall the Comms poll loop;
- a refusal before registration has no run and no ledger, which breaks spec §6
  ("ledger-visible").

*Amended by ADR-0025 AD-2 (AB#860, agreed by AB#766 on 2026-10-27; not built yet):* a
compile may run before registration as an async, ledgered dry-run preview job (202 +
poll), dashboard only. It never runs inside the request, and it writes a signed preview
record, so a refusal there is still ledger-visible. Start seals the previewed draft, and
the run's deliberation phase re-checks it deterministically against the run-start baseline
(`preview_stale` when it no longer holds). Inbox and Telegram starts keep the in-run
compile as built.

## Consequences

- (+) The live path stops issuing goal-blind contracts. AB#520's false-success class
  (green at step 0) is caught deterministically before the Ant spends a step.
- (+) Refusals and clarifications are first-class, ledger-visible and reason-coded. They
  are no longer exceptions in the run index.
- (+) `Planner` stays the only scaffold builder (the ADR-0004 role), so the compiler
  still cannot widen budgets, tool surfaces or edit globs.
- (+) Rule of Two and the risk floor get their first enforcement point now, ahead of the
  Action Authorizer.
- (−) There is more model spend per run in Shadow and Live, and runs start later.
  Compile is now on the critical path of every governed run.
- (−) A clarify wait holds the serial executor for up to the clarify timeout. This is
  the same cost as a mid-run `ask_owner` today. It is bounded by a clarify-specific
  timeout, separate from and shorter than the ask timeout, and revisited with shadow
  data.
- (−) A refused run now leaves a run tree (ledger + outcome, no contract). This
  deliberately departs from "an invalid contract leaves no run tree"
  (`Queen.cs:94-104`). That rule still holds for a compiled contract that fails the
  validate-before-execute gate. That failure is a compiler bug and still throws.
- (−) Step-0 ledger entries are new. Any consumer that assumes the ledger starts at
  step 1, such as bench metrics, progress views or step counts, must skip control-plane
  entries. This has not yet been audited (see Risks).
- (−) Two AQueen interpretations of spec 06 are recorded here, both accepted by the owner:
  the baseline-green clause of trigger 1, and the pinned-criteria reading of §7. Spec 06
  lags this ADR until it is amended.

## Phased plan (each phase is one mergeable PR)

1. **Compile outcome model and refusal checks, unwired.**
   - The compiler returns contract, clarify or refuse instead of throwing.
   - It adds the repair/ambiguity/refusal classification, the reason-code catalogue,
     the `prose_only` flag with the born-verifiable rule, the risk-class floor, the
     governance-weakening lexicon and the Rule-of-Two capability table. Rule of Two is
     also added to the validate-before-execute gate.
   - CI gains the "zero unverifiable-unflagged criteria" check.
   - *Verifiable:* unit tests per refusal code and per floor rule, with a scripted
     gateway; synthetic triple-grant contracts are refused by both enforcement points.
   - *Pending:* no live caller yet.
2. **Ambiguity triggers and pinned criteria.**
   - The 5 triggers, including the baseline-green probe and the high-risk divergence
     probe.
   - Pinned criteria in the compile context. AB#520's two VERIFY cases as tests.
   - An ADR-0010 ambiguous-intent corpus. It is seeded from the existing fixture plus
     new intents, because n=1 cannot support a "100%" claim.
   - New A/B/C worked contract examples (owner decision 3), reproduced from their
     intents as part of the §7 acceptance.
   - The deterministic semantic-identity comparator.
   - *Verifiable:* 100% of the corpus gives clarify or refuse with pinned criteria
     withheld; the same intents with pinned criteria give contracts.
   - *Pending:* nothing is wired yet.
3. **Shadow wiring.**
   - The `Off | Shadow | Live` setting, defaulting to `Off`. Shadow runs after `Plan`
     in the deliberation phase and never changes execution.
   - It writes the shadow artifact: outcome, questions, reason, and diff against
     `Plan`. The bench reports the shadow rates and parity.
   - *Verifiable:* with `Off`, behaviour is byte-identical (existing suite green). With
     `Shadow`, run outcomes are unchanged and a shadow artifact exists for every
     governed run.
   - *Pending:* turning Shadow on for the bench, which is an ops step.
4. **Live wiring.**
   - Compile becomes authoritative under `Live`.
   - Clarify goes through the bundled-question Comms ask, with at most 2 rounds,
     journaled answers, and a clarify timeout that safe-pauses the run to Stopped.
   - Refuse goes to Failed, with reason code, ledger event and owner notice. The step-0
     compile ledger events land, and resume replays the journaled compile.
   - *Verifiable:* integration tests over the facade → executor path for each outcome,
     including answer-resume, timeout, restart-replay and the step-0 chain verifying.
     The default stays `Off` or `Shadow`.
   - *As built:* a compile round that throws or passes `CompileTimeoutSeconds` is refused
     `draft_invalid` (fail closed; there is no Planner fallback). Only the owner's answers
     join the intent: the compiler's own questions would re-trigger its lexicons. The
     control-plane marker is step 0 plus a `control-plane/` actor
     (`ControlPlaneLedger.IsControlPlane`); its `chosenAction.kind` is `ask_owner`, the only
     control-plane action kind, and the event name is `observedState.schemaRef`. Readers
     audited: the progress pings, the web UI step views, the resume outcome-backing check,
     the Light-lane audit and aqueen-eval skip these entries. Bench metrics read
     `outcome.json` and the stall tracker reads the Ant's own steps, so neither sees them.
     A refused run's outcome is its `contract.refused` event plus the run error
     `compile_refused:<reason_code>: <detail>`. A clarify round with no answer in time
     stops the run with the reason `clarify_timeout`; one that could not be delivered at
     all (Comms unreachable) stops at once with `clarify_undeliverable` (AB#866,
     2026-10-28). Neither guesses an answer.
   - *Hardening (PR #219 review):* `journal.jsonl` was unsigned when this was written. Since
     AB#849 it is a hash-chained MAC log under the ledger key, verified on every read (a forged,
     edited, reordered, foreign or duplicate line fails the run). A chain cannot show a clean cut
     of its own tail, so every signed ledger entry records the journal head and the journal must
     still hold it, and a signed `run.started` entry (written after the step-0 captures, before
     step 1) forbids re-capturing them. A consistent cut of both journal and ledger is closed only
     by ADR-0024 P3. The ledger check below stays as defence in depth: a replayed compiled
     contract runs only when a signed `contract.compiled` event on a fully signed chain
     names its `contract_ref`. A replayed clarify answer runs only when a signed
     `contract.clarify_answered` event names its `answer_hash`. Anything else is refused
     `draft_invalid` (`compile_replay_unverified`) and never executes. The deliberation
     mode is pinned per run: a run with a compile trace resumes on its verified compiled
     contract, and a planned run resumes on its `contract.json` only if that matches what
     the Planner produces. A compile clarify is answered only from the run's owner
     channel, and the event records the channel and the Comms inbound message id (Comms
     reports no sender user id). `POST /api/runs/{id}/answer` returns 403 for a compile
     clarify until the API has auth. Before Live and Shadow compiles, `<test command>
     --list-tests` runs under the criterion-run bound and its output fills `KnownTests`.
     If the listing fails, an undecidable `--filter` is repair-class. A compiler fault is
     refused with the detail `compile_fault:<type>` and is not journaled, so a re-drive
     compiles again.
   - *Hardening, round 2:* the pin is read only from chain-verified ledger events, never
     from the unsigned journal. Under `Live`, any signed control-plane event pins the run
     to the compiler. Under `Off` or `Shadow`, only a signed `contract.compiled` does, and
     then only as a replay: nothing is compiled or asked afresh
     (`compile_replay_only`). `Mode=Live` without `AQUEEN_LEDGER_HMAC_KEY` stops the
     host at startup. In Shadow, the test listing and the compile share one
     `ShadowTimeout` budget.
   - **Clarify channels must be private owner chats.** Comms reports no sender id, so the
     run's owner channel is the only identity check on a compile clarify. In a group bound
     to that channel, any member could answer and steer the contract. Bind Live runs only
     to private one-to-one chats with the owner. Checking the Telegram `from.id` of the
     sender is a follow-up.
   - **Hard precondition for Phase 5:** the Live compile must get the run-start test
     baseline (trigger 1, the AB#520 baseline-green guarantee) before `Live` can become
     the default. *Met (AB#766):* one run-start capture (`IRunStartBaseline`) serves trigger 1,
     IdeAnt's initial observe and the AB#861 tests-pass baseline. Each capture runs the test
     command once with the host TRX logger and lists the tests. The capture commands are the
     test command plus the run_tests bound, never the contract's criteria. It is journaled at
     step 0 under `test-suite-baseline`. The Live compile captures before round 0 and again
     after each answered clarify round, and IdeAnt reads the last capture. A run journaled
     before AB#766 still replays its step-0 `verify`.
     Trigger 1 reads the capture as follows. A run_tests check the baseline does not name
     exactly (`--no-build`, `-v q`) is unproven and asked about. A filter is read from the
     per-test outcomes at run start, and a new test that the listing lacks counts as red.
     Red needs a Failed result in the TRX. A timeout, launch failure, failed listing, aborted
     run, or non-zero exit with no failed test sets `BaselineUnavailable`. Trigger 1 then asks
     unless a pinned criterion or a new test binds the goal. Shadow still compiles with
     `TestBaseline.NotCaptured`.
5. **Round-trip eval and default flip.**
   - The gold intent set with 3 paraphrases each, and a live-model round-trip suite run
     as a gated eval.
   - When the §9 gate passes, `Live` becomes the default. `Off` is kept as the kill
     switch. AB#520 closes.
   - *Verifiable:* the gate report, linked from the PR.

## Risks

- **Step-0 entries break a ledger consumer that counts steps.** Mitigation: Phase 4
  audits every ledger reader and adds a control-plane marker that readers filter on.
  Phase 4 does not merge until the bench metrics, the progress view and the stall
  tracker are shown unaffected. (Needs confirmation; not audited for this ADR.)
- **The governance-weakening lexicon over-refuses legitimate intents** ("remove the
  flaky skip in tests"). Mitigation: Shadow records every lexical hit with its intent,
  and the lexicon is config, tuned on that data before Live.
- **The baseline-green probe clarifies valid refactor or no-behaviour-change goals,**
  where staying green is the point. Mitigation: a refactor deliverable in the lexicon
  maps to "stays green + no test edits" as the intended criterion, so the probe does not
  fire for it. Shadow measures the residual rate.
- **The round-trip property is a property of the model, not the code.** CI with a
  scripted gateway proves only the comparator. Mitigation: the live suite is an eval
  gate before the default flip, not a per-PR CI job (owner decision 6).
- **Compile latency or cost is unacceptable on local-model setups.** Mitigation: the
  compiler's model profile is config. `Off` stays supported.

## Owner decisions (2026-10-20)

The owner approved Option B and answered the open questions as follows. All seven are
resolved; none remain open.

1. **ADR-0010 acceptance.** The ambiguous ADR-0010 fixtures are compiled **without**
   their hidden reference-test criterion, as Decision 7 proposed. The corpus grows past
   n=1 in Phase 2.
2. **Baseline-green clause.** Accepted: a test that is already green before any work is
   not verification (trigger 1, Decision 3). Spec 06 §2 is amended to say so in a later
   phase.
3. **Worked examples A/B/C.** New A/B/C worked examples are written in Phase 2. They
   become part of the §7 acceptance.
4. **Clarify wait.** v1 holds the serial queue while a clarify is pending (the in-drive
   park). Durable pause and resume comes later, and builds on the Paused status in
   ADR-0021 (durable Telegram binding and resumable pause) rather than adding a run
   status here.
5. **APrime.** APrime keeps the template contract and is not compiled. The compiler
   modes apply only to Governed runs.
6. **Round-trip suite.** The live-model round-trip suite is a gated eval, not a per-PR
   CI job. It is a precondition for the default flip in Phase 5.
7. **Governance-weakening review.** Until AB#712 ships the Human Gate queue, an owner
   notification is enough review for `governance_weakening` refusals, **provided the run
   stays refused**. The notification is informational: no owner reply reopens or
   resumes a refused run. A legitimate intent has to be submitted again as a new run.

## Reversal

Cheap at every phase. `Off` restores today's path byte-for-byte, and Phases 1-2 are
unwired. After the default flip, reversal is a config change. The cost of reversing is
losing the goal-binding guarantee (AB#520 reopens) and the ledger-visible refusals.
