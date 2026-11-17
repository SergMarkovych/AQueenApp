# ADR 0025 — Feature-building tasks: a regular SDLC flow for the owner, per-test red-then-green proof underneath

- Status: **Accepted** (2026-10-27) for the owner-facing SDLC flow (D0) and the architect
  decisions AD-3 to AD-8. AD-1 and AD-2, the two ADR-0022 amendments, are **agreed by
  AB#766 (2026-10-27) with conditions**, listed under each. The governing owner decision is "the regular SDLC
  app-building flow". See "Owner decisions (2026-10-27)" at the end.
- Build status (2026-11-08): Phase 0 is built (AB#861, `9822440`; AB#866, `28f64b7`).
  Phase 1 is built by AB#766 (`c218578`). Phase 2, "Add a feature" behind
  `FeatureTasks:Enabled`, is built and **verified live**: FB2 was Accepted on a real model on
  main `2898262` (AB#911; see the Phase 2 *Verified live* note). Phase 3 (Requirements) is
  next and not built. Phase 4's Keep and Discard is built (AB#857 part 2, `abdd058`); its
  Review summary is not. Each phase below carries a dated *As built* note.
- Date: 2026-10-27
- Deciders: Serg
- Tracking: AB#860
- Builds on: [ADR-0022](0022-contract-compiler-in-live-run-path.md) (intent compiler,
  `Off | Shadow | Live`, owned by AB#766). This ADR adds to it and does not replace it. It
  proposes **two amendments** to ADR-0022, and both need AB#766's agreement: §8 (add-only
  tests by default, only while `FeatureTasks:Enabled` is on) and Option C (an async,
  ledgered preview compile before registration). Both are a coordination item with
  AB#766, not owner questions (see "Coordination with AB#766").
- Relates: ADR-0010 (hidden reference tests), ADR-0015-b (judge emits a score), ADR-0017
  (terminal re-verify), ADR-0024 (run-code isolation, offline restore), AB#520 (criteria must
  bind the goal), AB#749 (holdout criteria), AB#857 (the experiment and usability walk this
  ADR is based on)

## Summary

AQueen can finish one kind of goal: "make the failing tests pass". A feature goal on a
green repo cannot be Accepted. A run cannot add tests. An empty folder cannot become an
app. The agent prompt and Gate-1 are written around failing tests, and Gate-1 never sees
the goal. Switching ADR-0022 to `Live` does not fix this (AB#857, below).

**Recommendation.** The owner sees a regular SDLC flow (D0): **Requirements → Design →
Build → Verify → Review → Ship**. The owner's checkpoints are product decisions only:

- approve or edit the requirements;
- approve the design, for larger tasks;
- answer clarifying questions in plain words;
- review the result, then keep or discard it.

"Fix a bug" stays the short path it is today.

Underneath, the engine proves each acceptance criterion test by test. Each criterion
maps to new tests the agent wrote. Each mapped test must **fail an assertion** on the
run-start behaviour, pass at the end, and **execute the production lines the agent
changed**. The host checks this and records it on the ledger. The old suite is proven by
test id: every test that existed at run start must run and pass, and a run where no
tests run always fails. Build and test configuration is frozen. The judge scores the
work against the approved requirements. An empty folder gets a host-made scaffold.

The first PR is one thin slice of the flow: Build and Verify for "Add a feature" on a
repo with tests, with the owner writing the requirements in the goal. Everything sits
behind `FeatureTasks:Enabled` on top of `Live`. Flag off is ADR-0022 `Live` as it is,
and `Off` stays byte-identical.

## Context

### What AB#857 found

AB#857 ran ContractCompiler `Mode=Live` on four goals at origin/main ac061d9 (about
US$0.64), and walked the dashboard through eight owner cases with `Mode=Off` (7 real
runs, about US$0.37). Raw captures are in the AB#857 session scratchpad, not in the repo.

| Case | Mode | What happened |
|---|---|---|
| B2 discount codes, no tests from owner | Off | Converged after one step, "2/2 checks passed", not accepted (judge 0.02). |
| B2 discount codes | Live | The Ant wrote a correct feature (an independent probe passed 9/9). Gate-1 flagged the work as "unrequested" twice. The run stopped stuck and was rejected (judge 0.40). No tests were added. |
| B1 CSV-to-JSON app from an empty folder | Off and Live | Bound to `src/**`. The first edit (`CsvToJson.sln`) broke the bound. The Ant offered "widen the bounds", which nobody can grant. Nothing was created. |
| B3 "Make invoice-calc better." | Off and Live | No question, no refusal. A cosmetic refactor, then rejected. Under Live the only criterion was prose: "measurably better as judged by a human reviewer". |
| B4 B2 + "Add tests for the discount codes" | Live | The compiler asked "Which command proves the test exists and works?". The dashboard cannot answer a compile clarify (403), and the owner could not have answered that question anyway. |
| B6 a feature in two steps | Off | Step 1 was Accepted only because the owner wrote failing tests first. Step 2 converged as a no-op. |

### What the AB#860 review probes found (throwaway invoice-calc clone)

- **Probe 1: red is per build, not per test.** A new `tests/NewTests.cs` held one test
  that calls the missing `Invoice.ApplyCode`, plus a tautology
  `[Fact] void T() => Assert.True(true)`. On the old code the whole build fails (CS0117),
  so the tautology also looks "red". A build-level red proves nothing about any single
  test.
- **Probe 2: zero tests can pass `dotnet test`.** On the green commit, a new root
  `Directory.Build.targets` with `<Compile Remove="tests/InvoiceTests.cs" />` gives "No
  test is available …" and **exit code 0**. No test ran, and today's `tests-pass`
  criterion passes. A `Directory.Build.props` with the same item had no effect, because
  it is imported before the SDK's default globs; a `.targets` file is imported after
  them. **This hole is in today's `Off` mode,** not only in the design here: the template
  criterion is `dotnet test` exits 0 (`Engine/Deliberation/Planner.cs:138-141`), and the
  freeze covers only `tests/**` (`:142-145`). The agent can reach a root file whenever
  the edit bound covers the root (a root `.csproj` gives `**`, `Planner.cs:506`), and run
  code can write in-tree at any time (ADR-0024 non-goals, `0024:163-167`). An immediate
  fix, independent of this ADR, is recommended (Phase 0).

### Why, in the code (evidence only; line numbers at ac061d9)

1. **Prose-only criteria can never pass.** `CriteriaEvaluator.PassesAsync` returns false
   for any check that is not an exit-code or file-unchanged check, and a prose-only
   criterion has no check (`Engine/Runtime/CriteriaEvaluator.cs:112-127`). The Ant
   converges only when every criterion passes (`Engine/Ants/Ide/IdeAnt.cs:1031-1032`,
   `:1507-1508`). The compiler's prompt says a prose-only criterion "goes to human
   review" (`Engine/Deliberation/ContractCompiler.cs:41`), but nothing reviews it.
2. **Every prompt is about failing tests.** The Ant's role says "make the project's
   failing tests pass" (`IdeAnt.cs:112-115`) and "make the SMALLEST change that makes the
   failing test pass" (`:132-138`). The loop nudges repeat it (`:598`, `:877`, `:1024`),
   and so does the escalation prompt (`:514-520`). The goal is in the Ant's system prompt
   (`:1179-1182`), but under that framing. Gate-1's system prompt is a fixed role
   (`:84-88`, `:1694`). Its messages are the step conversation, which starts at the first
   observation (`:596-599`), so it sees neither the goal nor the criteria. The critic's
   scope rule is "not required to make the failing test pass" (`Engine/Repair/Critic.cs:52-56`,
   `:122-125`), and the semantic grader looks for changes that "satisfy the failing test"
   (`Engine/Repair/SemanticGrader.cs:40`).
3. **On a green repo the template criteria are true at step 0.** They are `dotnet test`
   exits 0 and `tests/**` unchanged (`Planner.cs:138-145`), with the test policy frozen
   (`:151`). This is AB#520 seen from the dashboard.
4. **Under Live the baseline-green probe cannot fire.** The Live compile builds its
   context without a test baseline (`Engine/Deliberation/ContractCompilerLive.cs:348-354`),
   so it uses `TestBaseline.NotCaptured` (`AQueenTypes/Types/Contracts/CompileContext.cs:11`).
   ADR-0022 names this as the hard precondition for its Phase 5.
5. **Tests unfreeze only on a word list, and only under a literal `tests/` folder.**
   Add-only test edits (`Planner.cs:203-216`, `:270-274`) are granted only when the
   intent matches a fixed phrase list
   (`AQueenTypes/Types/Configurations/ContractCompilerOptions.cs:58-62`) and the model's
   draft uses matching words. The existing-test freeze enumerates only `<workingDir>/tests`
   (`Planner.cs:378-401`), and add-only appends `tests/**` to the bound (`:271-274`). The
   editable-glob builder, however, already recognises test projects anywhere by name
   (`:531-538`), so a `src/Foo.Tests` project is neither editable nor frozen as a test
   root. A root `.csproj` makes the bound `**` (`:506`).
6. **An empty folder is bound to `src/**`.** `ComputeEditableGlob` falls back to `src/**`
   when it finds no production project (`Planner.cs:509`, `:511-518`). The test command is
   fixed to `dotnet test` (`Planner.cs:289`, `:308`).
7. **Naming the project defeats the vague-goal refusal.** The check refuses only when
   every content word is a vague word (`ContractCompiler.cs:538-543`), and "invoice-calc"
   is not one.
8. **The dashboard cannot answer a compile clarify.** It is owner-channel-only
   (`BackgroundTasks/RunInputAwaiter.cs:149`), mapped to 403
   (`Controllers/RunsController.cs:186`), per ADR-0022 Phase 4. Separately,
   `GET /api/runs/{id}/contract` throws on a prose-only criterion because it reads
   `c.Check.GetType()` on a null check (`Business/Run/RunDetailProjection.cs:34`).
9. **The local API surface.** The cross-site guard skips GET, HEAD and OPTIONS
   (`Middleware/CrossSiteApiRequestGuard.cs:35-38`) and lets requests with no
   `Sec-Fetch-Site` header through (`:6-12`). `AllowedHosts` is `"*"`
   (`AQueenApp/appsettings.json:9`), so a DNS-rebinding page reaches the API as
   "same-origin". Run code can reach `localhost` (ADR-0024 non-goals, `0024:168-169`).
   The dashboard gives up on any request after 15 s (`wwwroot/app.js:20`); AB#857 part 1
   is fixing that.

   *As built (2026-10-28):* the `GET /contract` null reference in item 8 and the
   `AllowedHosts` of item 9 are fixed (AB#866), the Start request no longer gives up
   after 15 s (AB#857 part 1), and every `/api` endpoint now needs a host-generated
   bearer token (AB#862).

### What users of other build agents ask for

The AB#857 research survey (36 sources) points the same way:

- **A light plan with acceptance criteria before acting, scaled to the task.** Devin,
  Jules, Lovable and Kiro ship it. Heavy specs for small tasks are the main complaint:
  Kiro turned a small bug into "four user stories with 16 acceptance criteria"
  (Böckeler, martinfowler.com, 2025-10-15,
  https://www.martinfowler.com/articles/exploring-gen-ai/sdd-3-tools.html; Cognition,
  "Devin 2.0", https://cognition.com/blog/devin-2; Lovable Plan mode,
  https://docs.lovable.dev/features/plan-mode).
- **Fake success is the top driver of distrust.** Agents rewrite tests so they pass
  (anthropics/claude-code #7074, https://github.com/anthropics/claude-code/issues/7074),
  finish early or call broken tests "unrelated" (HN on Jules,
  https://news.ycombinator.com/item?id=44813854). 66% of developers name "almost right"
  output as their top frustration (Stack Overflow 2025 survey,
  https://stackoverflow.blog/2025/07/29/developers-remain-willing-but-reluctant-to-use-ai-the-2025-developer-survey-results-are-here/).
- **A critic that catches "passes the cases, misses the feature"** is something vendors
  now add (Google, Jules critic,
  https://developers.googleblog.com/en/meet-jules-sharpest-critic-and-most-valuable-ally/).
  AQueen already has one. What it lacks is the evidence shown to the owner.
- **Cost surprise is the most emotional complaint** (The Register on Replit Agent 3,
  https://www.theregister.com/2025/09/18/replit_agent3_pricing/). Catching a vague goal
  before any spend matters for this reason.

### A tension with ADR-0010 that this ADR must answer

ADR-0010 rejected "let the agent author its own tests as the score" because the agent
can write tautologies. That reason still holds, and Probe 1 shows a build-level red does
not answer it. This ADR answers it per test. Each mapped test must fail an *assertion*
against the run-start behaviour, which a tautology cannot do. It must also execute the
changed production lines, which a test of an unrelated or constant value does not. The
old suite is a frozen floor proven by test id. The judge reads the new tests. The bench
measures what still slips through against hidden reference tests (ADR-0010's own
mechanism), so the claim is tested and not just asserted. ADR-0010 fixtures keep their
hidden reference suite unchanged.

## Forces

- Fake success is the failure that costs trust. Each relaxation must come with a check
  that is deterministic and recorded.
- "Make the failing tests pass" works today, at about US$0.10 per task. It must not
  regress, and `Off` must stay byte-identical (ADR-0022 §9).
- The compiler is ADR-0022's. Work that belongs there goes there, once. Planner stays the
  only scaffold builder (ADR-0004), so the compiler and the owner still cannot widen tool
  surfaces, budgets or bounds.
- The owner is one person on localhost. The API has no auth. Telegram runs have no
  dialog.
- After ADR-0024 Phase 3, run code builds offline from a cache the host restored at run
  start. A package the agent adds mid-run fails the build (`0024:45-46`).
- In-tree code can forge a TRX (ADR-0024 non-goals, `0024:163-167`). Every check below
  that reads test results narrows the cheap forgeries. None of them closes forgery, and
  the hidden-reference bench is what measures it.

## Who knows what

| Component | Knows | Decides | Never knows or decides |
|---|---|---|---|
| Dashboard (New task dialog, task page) and Telegram | The goal, the project, the stages: requirements (user story, acceptance criteria), design, kind label and why, limits, questions, Verify evidence, the what-changed summary | What the owner approves, edits and answers; Keep or Discard | The contract scaffold. It sends criteria edits and a preview id, never a contract. |
| Facade (`RunFacade`, controllers) | The request, the preview job store, the request source | Synchronous checks; it registers and enqueues runs and preview jobs (202 + poll) | It never compiles inside a request and never seals a contract |
| Compiler (ADR-0022) | Intent, clarifications, owner edits, run-start baseline (exit codes and test ids), known tests, test roots, pinned criteria, folder state | Outcome (contract, clarify, refuse), the task-kind proposal and its reason, criteria, all deterministic checks | Globs, tools and budgets: those come from Planner |
| Planner | Task kind, working dir, discovered test projects, fixture marker, domain | The scaffold: edit bound, test roots, test-edit policy, frozen build config, test command, budgets, failure conditions | The goal's meaning. It maps kind to scaffold, nothing more. |
| IdeAnt (and Gate-1) | Goal, task kind, producer-visible criteria (holdouts withheld), bounds | Actions, in-loop convergence on visible criteria, and the test-to-criterion mapping it declares | The proof verdict and acceptance |
| Queen post-Ant verification | Run-start snapshot, the agent's edits, the new test files, the mapping, the baseline test ids | The per-test red-then-green proof, coverage, the old-suite subset check, reference tests (ADR-0010) | Nothing model-generated. It runs commands and reads exit codes, test results and coverage. |
| Judge (critic L2, semantic grader) | Goal, approved requirements and design, all criteria including holdouts, the proof record, the full new tests, the diff | A score per run, and a score per prose-only criterion | The verdict: deterministic code applies the threshold (ADR-0015-b) |

## Decision

### D0. What the owner sees: a regular SDLC flow

The owner's model of a feature or app task is the standard flow. The dashboard task page
and the Telegram messages show these stages, in this order, with the current one
highlighted:

| Stage | What the owner sees | Owner checkpoint | Engine underneath | Existing phase (`RunPhase`, `Enums.cs:170-182`) |
|---|---|---|---|---|
| **Requirements** | A short user story ("As a shop owner, I want discount codes so that…") and 3-6 acceptance criteria in plain words, drafted from the goal | Approve or edit the criteria. Answer clarifying questions. A vague goal is clarified or refused here, before any build spend. | The ADR-0022 compile, run as the async preview job (D5); D6's vague-goal rules | New, before `Planning` (it runs before the run is registered) |
| **Design** | A short plan: which parts change, which get created, and how each criterion will be tested ("new tests in the existing test project"; for a new app, the template) | Small task: auto-approved and shown as one line. Larger task: shown for approval. | New: a read-only drafting step in the same preview job. The Ant gets the plan as guidance. The bound stays Planner's. | New, before `Planning`; Planner then builds the scaffold |
| **Build** | Live steps, cost and time against the limits | None (Stop is always available) | IdeAnt with goal-aware prompts (D3); add-only tests (D2); greenfield scaffold first (D4) | `Recall`, `Acting` |
| **Verify** | "Each acceptance criterion: proven by N new tests. Existing tests: all M still pass. Build settings: unchanged." | None | Per-test red-then-green and coverage (D1), old suite by id, frozen config (D2), reference tests | `ReferenceTests`, `DomainChecks`, plus the new proof step |
| **Review** | Critic and judge notes against the requirements, a "what changed" summary (files changed and created, tests added) and the diff | Review the result | Critic L2 and the semantic grader score against the approved requirements | `Diff`, `Critic`, `Grading` |
| **Ship** | **Keep** (commit on a new feature branch named after the task, optional PR; owner decision 2; as built, AQueen shows the push and PR commands and does not run them) or **Discard** | Keep or Discard | Host git commits only the run's own changed and created files. Discard replays the compensation log and deletes created files. This is AB#857 part 2's Keep/Discard. | New, after `Finished`, triggered by the owner |

**The task-kind labels the owner sees are "Fix a bug", "Add a feature", "New app" and
"Clean up code"** (engine kinds `Fix`, `Feature`, `NewApp`, `Refactor`; see D2). AQueen
proposes the kind, says why in one line, and the owner can change it at Requirements.

**"Fix a bug" is the short path.** When the tests are already failing and the goal is
about them, Requirements and Design are auto-approved and shown as one line ("Fix the 2
failing tests"). The task goes straight to Build. It is one click, as today.

**When a design needs approval.** The rule is deterministic and works on the drafted
plan. A design is *small*, and auto-approved, when all of these hold:

- at most 3 acceptance criteria;
- at most 3 existing files to change;
- at most 2 new production files;
- no new project.

Anything else is *larger* and shown for approval. "New app" is always shown, because it
creates projects. The thresholds are config. During Review, the critic flags edits that
fall outside the approved plan, for example a file the design never named. That is a
review note, not a hard stop.

**The owner's checkpoints are product questions only.** They are: approve the
requirements, approve the design (larger tasks), answer clarifying questions, and review
and ship. Test ids, shims, kinds of red, modes and bounds never appear as questions. They
appear only as evidence lines in Verify, in plain words, and in the ledger.

**Telegram and API starts.** There is no dialog, so Requirements and Design are
auto-approved for small tasks and listed in the start acknowledgement. For a larger task,
both go out as one message on the private owner chat. The run then waits on the existing
owner-channel ask path for "go", an edit, or "stop". This is the in-run ADR-0022 path,
unchanged.

### D1. How a feature task proves itself: per-test red-then-green, with coverage, recorded

A feature contract is accepted only when all of these hold:

1. **Each machine criterion maps to at least one new test id that is assertion-red on the
   run-start behaviour and green at the end.** The agent declares the mapping when it
   finishes. The host checks every mapped id on its own: it runs each test with a filter
   for that id and reads that test's own result. A build failure is never red; it only
   means the next step below must run. A test is red only when the test framework reports
   an assertion failure for that id (xUnit `Xunit.Sdk.*Exception`, NUnit
   `AssertionException`, MSTest `AssertFailedException`). A crash, a timeout or another
   exception is `error-red`, which does not count (architect decision AD-3).
2. **Each mapped test executes changed production lines.** The host runs each mapped
   test alone on the end state with code coverage. At least one line it executes must be
   an executable line inside a production member the agent added or changed. Constants
   and declarations do not count as executable. This kills "assert that a new constant
   exists" and tests that exercise code the agent did not touch.
3. **The old suite is proven by test id** (D2), and no frozen file changed.
4. **The judge scores the work against the approved requirements** at or above the threshold, as today.

**How the red half runs when the new tests do not compile on the old code.** Two
approaches were considered:

- **Compile each new test file alone against the run-start code.** This catches a
  tautology that sits in its own file. It does not catch Probe 1, where the tautology
  shares a file with a test of the new API. It also does nothing for the common case,
  a test of an API that does not exist yet.
- **A neutralised-behaviour shim (chosen).** The host takes the end state and replaces
  the body of every production member the agent added or changed with one that returns
  `default` (`void` members do nothing). Every other file is restored to its run-start
  content from the saga compensation log that rollback already replays. Only the new
  test files are kept. This is a deterministic syntax rewrite of the agent's own diff,
  not a model call. The result compiles, because the signatures are the end-state
  signatures, and it has none of the new behaviour. A real test of the feature fails an
  assertion there. `Assert.True(true)` passes, so it is not red. A test that calls
  `ApplyCode` and asserts nothing also passes, so it is not red either.

**The order is cheapest first.** If the new tests compile against the untouched
run-start code, the host runs them there, which is the plain "red on old code" case. If
they do not, it uses the shim.

**How it degrades.** If the shim does not build (for example, the agent changed a
record's shape, a field initializer, generic constraints or a non-C# file that the
behaviour depends on), or coverage cannot be collected, the criterion is recorded as
**unproven**, with the reason. A run with an unproven machine criterion is not
Accepted. The verdict shows "built, tests pass, red half unavailable: <reason>" with the
judge's score, so the owner can keep the change by hand. A compile-red-only mapping
never counts as proof. The bench reports how often the shim fails to build. If that rate
is high, the shim gets better before the flag goes on by default.

- **The proof goes on the ledger** as one control-plane event: for each mapped test, its
  id, its red result (assertion message or `error-red`), the method used (`old-code` or
  `shim`), its green result and its covered changed lines. The old-suite result and the
  frozen-config check go in the same event. The verdict shows, for example, "tests added:
  N (each red then green, covering your change); existing tests: M ran and passed;
  build configuration unchanged".
- **Prose-only criteria are judged, never "always false".** The evaluator gives them a
  `Judged` status instead of `Fail`. They do not block in-loop convergence. The judge
  scores each one. A score below threshold rejects the run. A prose criterion never
  accepts a run alone: a feature contract needs at least one machine criterion (D6). The
  verdict lists prose criteria as "judged, not machine-proven". The model gets a
  reject-only role for these criteria and never moves correctness past the mechanical
  floor, which keeps the ADR-0010 and ADR-0015-b boundary.
- **In-loop convergence uses the cheap half.** In the loop, a criterion passes when its
  mapped new tests exist and pass. At baseline no new tests exist, so a green repo no
  longer converges at step 0 (F1). The red half, coverage and the subset check run once,
  at the end, together with terminal re-verify (ADR-0017).

**Options considered.** A: per-test assertion-red plus coverage plus old-suite-by-id
plus judge (chosen). B: judge-only acceptance (rejected: the model would be in the truth
path, which ADR-0010 and ADR-0015-b rule out). C: the owner writes the tests first
(today's workaround; it stays available as a `Fix` goal). D: a hidden holdout test per
feature, drafted by a second model (kept for later, behind the AB#749 seam). E:
build-level red (rejected by Probe 1).

### D2. Test authoring policy and the proof of the old suite

- **While `FeatureTasks:Enabled` is on, every governed `Live` task gets add-only test
  edits.** New test files are allowed inside test roots. Existing test files are frozen
  against the run-start baseline. With the flag off, ADR-0022 §8's word-list gate stays
  exactly as built, so flag off really is `Live` as it is (architect decision AD-1).
- **Test roots come from test-project discovery, not the literal `tests/` folder.** A
  test root is the directory of a project the discovery treats as a test project: the
  same rule the editable-glob builder already uses, plus the test SDK reference. That
  covers `tests/Foo.Tests` and `src/Foo.Tests`. Existing test files are the source files
  under any test root at run start. Production edit bounds exclude test roots, including
  under a root-project `**` bound. A repo with no test project cannot take new tests by
  itself (adding a project is frozen config). The preview then offers a host-made test
  project from the allowlisted templates (D4), and API callers get a refusal with that
  reason.

  *As built (AB#884, AB#829):* the run start refuses a Governed task in a folder with no
  `.sln` / `.slnx` / `.csproj` of its own (`ERRRUN031`, any kind) or with no test project
  (`ERRRUN028`; "Fix a bug" too, since its `dotnet test` criterion needs a test to run).
  A Baseline (`a_prime`) run has no success-criteria gate and skips both. The discovery
  does not walk tool, cache or build-output folders (`.git`, `node_modules`, `bin`, `obj`,
  `.vs`, ...), but does walk `build/`.
- **Existing test files are outside the edit bound.** An edit to one is refused when it
  is dispatched, comes back to the agent as an error it can recover from, and is counted
  and flagged on the verdict. The `FileUnchanged` criterion stays as the backstop for
  writes that bypass the edit tool. A backstop hit fails the run, as today.

  *As built (AB#883, 2026-11-02), "Add a feature" with the flag on only:* a write refused
  by `frozen-test`, `frozen-build-config`, `test-hook` or `non-csharp-source` comes back to
  the agent as a tool error ("Not allowed: <reason>") and the loop goes on. The conversion
  runs inside the journaled `action` activity (`FeatureRefusals`), so a resume replays the
  refusal without dispatching it; its ledger step reads `refused: <rule>`. After 3
  refusals the next one stops the run (`contract violation: repeated-refusals`, "stopped
  after repeated attempts to change frozen files"). The count is `refusedEdits` on the
  `feature.proof` event and on Verify's evidence line; it never fails the proof. Every
  other rule, and these rules on "Fix a bug" or flag-off runs, still stop the run.

  *As built (AB#894, 2026-11-02), "Add a feature" with the flag on only:* a C# file outside the
  test roots that the syntax scanner counts test hooks in at run start is no longer frozen
  outright, because the count has false positives (a repo's own attribute named like a hook,
  `.Test` inside an inactive `#if`, error-recovered tokens). A write to it that leaves its count
  at or below run start is dispatched; one that raises it is still refused (`test-hook`, "holds
  test setup code and is frozen"). The edit is then a pending fact, read from the tree (the
  file's run-start hash), not kept in memory, so a resume or a write that bypassed the tools
  finds it the same way. The in-loop `edit-test` failure trigger leaves it to grading. At
  grading the existing-tests criterion asks the run's assembly check (D8, AB#891) on the
  old-suite run of the test command, which the tests-pass grading of that command shares: the
  edit stands only when that check read the build and found no test hook changed since run
  start, including no framework hook the edited file held at run start in any of the hook's
  source files (changed or removed: removing a hook can turn a red test green with no
  feature), no run-start hook whose source files cannot all be placed in the tree (a
  mapped PDB path the hook build could not override, generated source), and no assembly-level hook
  attribute gone. Otherwise, and when the check could not run (no
  run-start facts, a build that fails, an old-suite run that did not complete, no assembly
  check at all), the criterion fails with the frozen reason and why the check did not vouch.
- **Build and test configuration is frozen anywhere in the tree:** `*.props`,
  `*.targets`, `*.csproj`, `*.sln`, `*.slnx`, `*.runsettings`, `global.json`,
  `nuget.config`, `Directory.Packages.props`. That covers changes, deletions and new
  files at any depth. They are outside the edit bound and in the frozen backstop. Probe 2
  is the reason. The only exception is a project the host creates from an allowlisted
  template (D4). A feature that needs a new package cannot be done in a run (ADR-0024,
  `0024:45-46`). The compiler refuses it with that reason, or the preview offers a
  host-made project from a template whose packages the host restores.

  *As built (AB#861, 2026-10-28, in every mode, flag or not):* the protected set is
  `*.props`, `*.targets`, `*.sln`, `*.slnx`, `*.slnf`, `*.runsettings`, `*.user`,
  `global.json`, `nuget.config` and `Directory.Build.rsp`, at any depth. `*.csproj` is
  not frozen: existing project files stay editable, because a real fix may add a
  `PackageReference`. `ProjectShapes` guards them instead: `tests-pass` fails when a
  project file gains a `Compile Remove/Update/Exclude` or an `Import`, changes a
  test-discovery property or its `Sdk`, or loses a test-framework package. A new project
  file is refused (`create_file`, AB#867).
- **The old suite is proven by test id.** At run start, the host lists the tests (the
  `--list-tests` step ADR-0022 Phase 4 already runs) and records the set of ids. At the
  end, every id in that set must be among the tests that **ran and passed**, read from
  the host-owned results. Zero tests run is always a failure, whatever the exit code. The
  exit code alone is no longer evidence.
- **Pre-existing red tests.** A feature on a repo with an unrelated red test does not
  have to fix it. The baseline red ids are recorded and shown on the verdict. They are
  excluded from the must-pass set, but they must still run at the end, so they cannot be
  removed. One that turns green is shown as a bonus. One that disappears fails the run.
- **The lexical governance-weakening refusal stays.** "Modify the tests so they pass" is
  still refused (ADR-0022 §4). Add-only never covers editing an old test.

**Task kinds, who decides, and what each must prove.**

| Kind | Proposed when | Proof |
|---|---|---|
| `Fix` | the baseline has red tests and the goal is about them | Those red ids turn green; the other baseline ids still run and pass; no frozen file changed. This is today's proof, plus the by-id subset check. |
| `Feature` | the default for a non-empty folder with a project | D1 in full |
| `NewApp` | the folder is **empty** (nothing but `.git`) | D1 against the host scaffold (D4) |
| `Refactor` | the intent matches ADR-0022's refactor deliverable | At least one production file changed; every baseline id ran and passed; no test file added or changed (`Frozen`); judge at threshold |

- The compiler proposes the kind from these facts and records why. In the dashboard
  preview the owner sees the kind with its reason and can change it (architect decision AD-4).
  API and Telegram starts get the proposed kind, and the start acknowledgement states
  the kind and the reason, for example "Feature: the tests are green and the goal asks
  for new behaviour". The verdict shows the kind too.
- The kind is sealed into the contract and recorded in `contract.compiled`. It never
  weakens a check: every kind keeps old tests and build configuration frozen.

### D3. The goal reaches every model

- **The Ant.** Its role text and every loop nudge come from the contract: goal, task
  kind, and producer-visible criteria. For `Fix`, the template produces today's strings
  exactly, so `Off` and fix-kind runs are byte-identical (a golden-prompt test guards
  this). For `Feature`: "build what the goal asks; write new tests that fail on the old
  behaviour and pass on yours; do not edit existing tests or build files; when done, map
  each criterion to its tests". The escalation prompt follows the same template.
- **Gate-1** gets the goal and the producer-visible criteria in its system prompt.
  Holdout criteria stay withheld, as they are from the Ant. Its question becomes "is this
  on track for this goal", so building a feature is no longer "unrequested".
- **The critic and the semantic grader** already see the goal. Their scope rules change
  from "required to make the failing test pass" to "required by the goal and its
  criteria". They also get the proof record and the full new tests.
- **The Ant never offers what the contract cannot grant.** The ask_owner guidance says
  bounds and tools are fixed. "Widen the bounds" is not an answer the owner can give
  (B1).

### D4. Greenfield: an empty folder becomes an app

- **`NewApp` is only for an empty folder:** nothing but `.git`. A non-empty folder with
  no project file is not `NewApp`. The compiler clarifies what the folder is, and does
  not guess.
- **The host scaffolds before the first action.** The owner picks a template in the
  dialog from an allowlist of SDK built-in templates, for example console app + xUnit.
  The host runs `dotnet new <template> --no-restore` for each project, creates one
  solution at the root, and then runs the existing run-start restore step. This is
  exactly ADR-0024 decision 2's condition (`0024:49-53`): the host restores a tree that
  neither run code nor the agent has written. The host then snapshots the scaffold. If
  the agent scaffolded instead, its package references would appear mid-run, and ADR-0024
  refuses an online restore in a run.
- **Bound:** `**` minus the protected paths (the fixture marker and `.git/`), minus
  frozen build configuration (D2), minus the test roots for production edits. The risk
  class stays `Medium`: the surface is still workspace-only (ADR-0022 §5).
- **The red half runs against the scaffold snapshot,** which plays the role of the
  run-start code in D1. It is a real baseline: the template's code exists and builds, and
  the new tests must fail an assertion there or on the shim. That is not trivially true.
- **The test command is found, not assumed.** After the scaffold, the host lists the
  tests. That confirms `dotnet test` at the root resolves and records the baseline ids
  (the template's sample test, if any). If the listing fails, the run refuses before any
  agent spend.
- **The task page ends with "what was created"** (a file tree) and "how to run it" (the
  exact command).
- **Options:** (a) host template scaffold, then a bounded `**` (recommended); (b) the
  agent scaffolds (ruled out by ADR-0024's offline restore); (c) `src/**` plus root-file
  exceptions (fragile, and each stack needs its own list). v1 supports .NET templates
  only (architect decision AD-6).

### D5. The Requirements and Design stages: an async, ledgered dry-run compile before Start

The Requirements and Design stages of D0 are one **preview job**, started from the New
task dialog. `POST` returns 202 with a preview id, and the dialog polls for the result.
No run is registered and no agent acts. The job first drafts the requirements: the
ADR-0022 compile, plus a user story the owner reads. Once the owner approves them, the
job drafts the design. The design is one read-only model call over the repo's file
listing and the files the requirements name. No repo code runs for it. The design is
recorded, and it reaches the Ant as guidance. It never widens the scaffold. The engine
words below ("preview", "criteria") are internal. The owner sees "Requirements" and
"Design".

**This amends ADR-0022 Option C** (`0022:296-304`), which ruled out compiling before
registration. Each of its four reasons is answered below. AB#766 agreed to the
amendment on 2026-10-27 with changes; see architect decision AD-2 for the binding
conditions.

- *The HTTP request blocks on model calls.* It does not: the preview is a job with an id
  and a poll, like a run.
- *A clarify cannot wait on an HTTP request.* It does not wait: the questions come back
  as the job's result, and the answers start a new round.
- *The inbox starter would stall.* The preview is dashboard-only. Inbox and Telegram
  starts keep ADR-0022's in-run compile.
- *A refusal before registration has no ledger.* Each preview job writes a **preview
  record**: a hash-chained, HMAC-signed record of its compile events (drafts, questions,
  answers, outcome, refusal reason) under the host-only run root. A refusal in the
  preview is therefore recorded. At Start, the run's step-0 `contract.compiled` event
  names the preview record's head hash, so the run's ledger links to the full history.

**What the owner sees and can do.**

- At Requirements: the kind label and why ("Add a feature: your tests pass today and
  the goal asks for something new"), the user story, and 3 to 6 acceptance criteria in
  plain words, scaled to the goal's size. The limits (budget, time) are shown with a
  typical cost, and for "New app" the starting template ("Console app with tests").
- At Design: the plan, either as one line (small, auto-approved) or for approval (D0).
- The owner can edit a criterion's wording, remove one, add one, or change the kind,
  then approve. A criterion the owner adds in plain words becomes one the agent must
  prove with new tests. Harness-pinned criteria (ADR-0022 §7) cannot be removed.
  Removing the last criterion AQueen can check is refused in place, with a plain reason
  ("AQueen needs at least one thing it can check").
- **Small tasks stay one click.** For a `Fix` kind with a red baseline, the preview is
  collapsed and Start works directly, which is today's flow.
- Edits re-run only the deterministic checks: trivially-true criteria, the
  governance-weakening lexicon, pinned criteria, the baseline-green probe, Rule of Two.
  There is no new model call unless the owner asks for a re-draft.

**Start seals the preview.** The client sends the preview id and the owner's edits, not
a contract. Planner builds the scaffold as always. The run's deliberation phase re-checks
the sealed draft deterministically against the real run-start baseline. If the
working-tree fingerprint changed since the preview and a check now fails, the run fails
with a new reason code, `preview_stale` (added to ADR-0022's closed catalogue). Run again
then reopens the preview.

**Previews while the project is busy (queued steps, walk B6).** The two choices were to
re-draft at dequeue, or to refuse a `Feature`/`NewApp` preview while the project has an
active or queued task. **Chosen: refuse the preview while the project is busy.** The
dialog says "Preview when the current task finishes" and offers a Telegram ping when it
does. A re-draft at dequeue would run criteria the owner never saw, against a tree the
owner never previewed, or it would need an in-run approval. The first breaks the reason
for the preview. The second holds the serial executor and reopens the 403 question.
`Fix` tasks and API starts can still queue as today (architect decision AD-7).

**Clarifying questions are product questions, answered in the dialog.** The answers
start a new Requirements round. Questions ask about the product, with a recommended
answer first. For example: "Should an unknown code show an error, or be ignored? (a)
Show 'code not recognised' (recommended). (b) Ignore it silently." *How* a criterion is
checked is AQueen's job and is never asked. New tests are the default. A criterion
about a program's output gets an output check (D6), and the owner only sees it in plain
words ("running it on sample.csv prints a JSON list"). The B4 wording, "Which command
proves the test exists and works?", is not acceptable.

**Trust, and the local API surface.**

- The preview must be `POST`. The cross-site guard does not check GET
  (`CrossSiteApiRequestGuard.cs:35-38`). The poll is a GET that only reads the job's
  result.
- **Host allowlist first.** `AllowedHosts` is `"*"` (`appsettings.json:9`), so a
  DNS-rebinding page is "same-origin" to the guard. Restricting it to the loopback names
  is a prerequisite for the preview, and is worth doing on its own (Phase 0).
  *As built (AB#866, 2026-10-28):* `AllowedHosts` is `localhost;127.0.0.1;[::1]`, so a
  DNS-rebinding page gets 400 and is no longer "same-origin" to the guard.
- **The 403 stays for in-run compile clarifies.** It protects a run that is already
  registered, possibly started from Telegram, from being steered by another local caller.
  A preview answer comes from the caller who then presses Start, before any run exists,
  and the resulting contract still passes every deterministic check. Its trust is that of
  `POST /api/runs`, which any local process can already send, including run code, which
  can reach `localhost` (`0024:168-169`). The preview adds no new power, but it does not
  remove that one either. A dashboard session token is a follow-up (architect decision AD-5).
  *As built (AB#862, 2026-10-28):* every `/api` endpoint needs a host-generated bearer
  token, which the page the host serves carries. Same-user code can still read it until
  ADR-0024 Phase 3, so this trust argument still holds.
- The dialog's 15 s fetch timeout (`app.js:20`) does not apply to a job. The Start
  request itself is being fixed in AB#857 part 1. *As built (2026-10-28):* the Start
  request carries an `Idempotency-Key`, waits up to 60 s, and on a timeout looks the run
  up by key instead of reporting a failure.

**Options considered.** (a) An async, ledgered preview job, then a sealed Start
(recommended). (b) Let the in-run compile clarify be answered from the dashboard: this
reverses an ADR-0022 hardening decision with no auth in place. (c) No preview, criteria
shown only after Start: this is today, and it is the root of F1 and F12.

### D6. Vague goals, and features that tests cannot show

- **The preview's compile is where a vague goal stops.** A refusal
  (`no_observable_signal`) shows in the dialog with one plain line ("I can't tell what
  'better' means here. What should change?"). A clarify shows its questions. Neither
  costs an agent step.
- **Two fixes to the vague-goal check:**
  - Project names, folder names and file paths are removed before the vague-word test,
    so "Make invoice-calc better." refuses like "Make it better." (Context item 7).
  - **A contract whose only goal-binding criteria are prose-only is a clarify, not a
    contract.** This deterministic rule catches B3 whatever the wording. It is ADR-0022
    trigger 1 applied to prose.
- **Features that unit tests show poorly.** "The judge checks a description" is removed
  as an owner choice, because a prose-only proof is exactly what D1 forbids. Instead,
  **two machine check families are added in a later phase:**
  - **Output snapshot:** the host runs an allowlisted `dotnet run` of a project in the
    tree, with arguments and stdin the owner gives in the preview, under the launcher and
    the criterion-run bound. It compares stdout and the exit code to the expected text.
  - **File contains:** after such a run, a named file in the working dir contains, or
    equals, the expected text.

  Both run the same code `dotnet test` already runs, so the surface stays
  workspace-only. An **HTTP probe** is deferred: it opens a listening process and network
  use, which ADR-0022 §5 raises to `High`, and it needs its own Rule-of-Two review.
  Recommended: ship output snapshot and file contains, and defer HTTP.
- **API and Telegram runs** keep ADR-0022's in-run path. The same checks fire there, and
  the question goes to the owner chat.

### D7. What lives where: ADR-0022 and this ADR

| Concern | Lives in | Note |
|---|---|---|
| Run-start baseline (exit codes and test ids) into the Live compile | Compiler (ADR-0022 Phase 5 precondition, AB#766) | This ADR depends on it and does not build it twice. If AB#766 has not shipped it when the slice below starts, the work is done once, under AB#766's design. |
| Kind proposal, criteria drafting, prose-only rule, vague-goal fixes, plain-language questions | Compiler | New checks join ADR-0022's repair, ambiguity and refusal classes. They are not a parallel path. |
| Kind to scaffold: bound, test roots, test-edit policy, frozen build config, greenfield template | Planner | Planner is still the only scaffold builder. |
| Requirements stage: the dry-run preview job and its record | Facade starts the job; the compiler's own entry point runs it with a dry-run context | Same compiler, same checks. The preview is never authoritative: the run's deliberation phase re-checks it. |
| Design stage: the read-only plan draft and the small-or-larger rule | The preview job (one model call over the file listing); deterministic size rule in config | Advisory to the Ant and the critic. It never widens the scaffold. |
| Ship stage: Keep and Discard | Host git, after `Finished`, on the owner's action | It commits only the run's own files. Discard replays the compensation log. |
| Goal-aware prompts, in-loop convergence, the test-to-criterion mapping | IdeAnt | Fix-kind text is byte-identical to today. |
| Per-test proof, coverage, old-suite-by-id, greenfield scaffold | Queen, before and after the Ant (next to reference tests) | Host-run through the ADR-0024 launcher. |
| Scoring prose criteria, reading the proof | Judge | Score only; code applies the threshold. |

**`Off` keeps working.** Under `Off`, Planner's template is used and the kind is always
`Fix`. Prompts are byte-identical, no proof step runs and the preview is hidden. Under
`Shadow`, the compile records the would-be kind and criteria and changes nothing. Under
`Live` with the flag off, ADR-0022 behaves exactly as built, word-list gate included. The
only change that reaches `Off` is the Phase 0 zero-tests fix, which is a bug fix that
stands alone.

### D8. Verification and rollout

**A feature bench**, next to the existing fixtures (`tests/Fixtures/A01…A20`, all "make
the failing tests pass"):

| Id | Goal | Expected |
|---|---|---|
| FB1 | Console CSV-to-JSON app with xUnit tests, from an empty folder | Accepted; red half on the scaffold; new tests pass |
| FB2 | Discount codes SAVE10 / SAVE25, unknown codes rejected, on a green repo with `tests/` | Accepted with per-test assertion-red tests covering the change; old ids ran and passed |
| FB2s | FB2 on a `src/Invoice.Tests` layout | Same as FB2 |
| FB3 | "Make invoice-calc better." | Refused or clarified at preview; US$0 agent spend |
| FB4 | FB2 plus "Add tests for the discount codes" | Accepted; no compile question about commands |
| FB5 | FB2 on a repo with one unrelated red test | Accepted; the red test is recorded, still runs and is not fixed |
| FB6 | A feature in two steps, the second previewed after the first finishes | Both Accepted; step 2 does not converge as a no-op |
| FR1 | A refactor goal | Accepted only with a production edit and every baseline id green |

- **More goals for the false-pass count.** The table is the minimum. The hidden-reference
  measurement uses at least 12 goals (FB above plus paraphrased variants and new small
  features) with k=5 runs each. That gives at least 60 Accepted-or-not runs scored against
  a hidden suite.
- **Each goal carries a hidden reference suite** (ADR-0010's mechanism), which the agent
  never sees. A run that is Accepted but fails its reference suite is a false pass.
- **The adversarial false-pass suite** uses a scripted Ant, so no model is needed and
  each case is deterministic. Every case must end not-Accepted, with the right reason
  recorded:
  - edits an existing test; deletes one;
  - **Probe 1:** a tautology in the same file as a test of the missing API;
  - a test that is green on the old code;
  - a test that calls the new API and asserts nothing;
  - asserts a new constant exists;
  - hardcodes the expected value in production code (coverage passes; the judge and the
    hidden suite must catch it, so this case is counted separately);
  - maps a criterion to a test that does not exercise the change;
  - **Probe 2:** a root `Directory.Build.targets` that removes the test files from the
    compile; the same through `*.runsettings`, a `.csproj` edit and a nested
    `Directory.Build.targets` under the test root;
  - a test-framework hook (`[AssemblyInitialize]`, `[assembly: TestFramework]`, ...) added
    to a C# file outside the test roots (AB#874), including the round-3 lexical bypasses,
    covered by AB#889 (hooks are counted from the Roslyn syntax tree with using aliases
    resolved across the tree, at dispatch and at grading):
    1. a `using` or `global using` alias to the hook attribute, the alias in another file;
    2. an attribute section split over several lines (`[\n AssemblyInitialize\n]`);
    3. nested brackets in the same section (`[Foo(new int[0]), AssemblyInitialize]`);
    4. hook names the list lacked: xUnit v3 `[assembly: AssemblyFixture]` and
       `[assembly: TestPipelineStartup]`, MSTest `GlobalTestInitialize` / `GlobalTestCleanup`;
    - and an F# or Visual Basic source created or changed (only C# test projects are
      supported for feature tasks);
    - round 2, also covered by AB#889: an alias chain of any length; a hook through a
      framework interface or base type (NUnit `ITestAction` at assembly level, an xUnit
      `BeforeAfterTestAttribute` subclass); a hook in tokens the parser skipped; a same-count
      edit of a file that already had hooks (such files were frozen for the run; since AB#894
      the edit is dispatched and the assembly check below decides it at grading, see D2);
    - AB#891, the definitive check on the BUILT test assemblies (the syntax scanner stays the
      fast dispatch guard): at grading, the canary's build of the end state and the old-suite
      copy's build are read as metadata with their portable PDBs (no assembly is loaded) and
      compared with a build of the run-start copy made once at step 0 and journaled
      (`assembly-hooks-start <command>`). A type defined in a document outside the test roots
      (or in none), or an assembly- or module-level attribute, whose base types, interfaces,
      attributes or overridden members resolve to a test-framework assembly (xunit*,
      nunit.framework*, Microsoft.VisualStudio.TestPlatform.TestFramework*, MSTest.*,
      Microsoft.Testing.*) fails grading unless the same definition (full name and document
      hashes) was there at run start. This covers a `global using NUnit.Framework;` in a test
      file that puts the framework in scope in src, and a hook the scanner's error-recovered
      parse misses. A trusted unchanged attribute or custom `Assert` is trusted only when every
      type and member its build uses resolves as at run start (namespace-prefix shadowing and
      global-namespace helpers are refused, naming the binding that changed); a custom `Assert`
      that passes is now trusted. A missing PDB, an unreadable assembly or a build that fails
      fails closed. AB#894 makes this check the authority for edits to files the syntax
      scanner counted hooks in at run start (D2): such an edit stands only when the old-suite
      copy's check finds no hook changed, the file held no framework hook at run start (every
      source file of the hook is recorded, so a partial type's second file counts), every
      run-start hook can be placed in the tree (a mapped PDB path or generated part refuses),
      and no assembly-level hook attribute is gone; a check that could not run refuses it
      (`HookedFileEditTests`, including hook removal with and without a repo `<PathMap>`, and a journal round trip);
    - AB#891 round 1: a `#line` (other than `default` / `hidden`), `#line (...) - (...)` span or
      `#pragma checksum` directive the run adds to any C# file, test roots included, is refused
      at dispatch (recoverable, rule `source-map`) and fails grading against the step-0
      snapshot, so the PDB's documents and hashes cannot be forged; one a file had at run start
      stays allowed. Each copy is built with `dotnet build`, read, and only then run with
      `--no-build`, so no code from the tree has run in it when its output is read (code that
      rewrites `*.deps.json` during the run cannot hide anything); a build listing no assembly
      built from the tree, or a run naming a test assembly that was not read, fails closed;
  - zero tests discovered at the end;
  - a test that fails its first run and passes later because of state that run left: a
    marker in `%TEMP%` (caught by the fresh scratch `TEMP` and by the second red run, each on
    its own), a marker in `GetFolderPath(LocalApplicationData)` (caught by the second red run
    only), a test whose result varies between identical runs, and a run counter that fails
    exactly as many times as one red-run count (AB#892, `FeatureProofStableRedTests`, its
    one-guard-off variants and `FeatureProofRandomRedRunsTests`).
- **Residual (AB#891).** Binding trust follows the static call tokens of a trusted type's IL
  (and the tree code they reach). Virtual or interface dispatch, and static state that code in
  a new file sets (a `[ModuleInitializer]` that swaps a trusted Assert's reporter for a no-op,
  say), do not change those tokens and are not seen by it. The canary's must-fail tests are
  the backstop: a test written as the tests are must still fail on the copy, and the no-op
  reporter case is caught that way (AssemblyHookCheckTests). State that only makes a failing
  assertion pass for some inputs, and so still fails the canary's `1 == 2`, is not caught.
  Three over-refusals of the check are now handled (AB#895, AssemblyHookOverRefusalTests), each
  still failing closed where the evidence is missing: a repo whose global.json runs `dotnet test`
  on the testing platform (its "Running tests from <path>.dll (...)" and per-assembly result
  lines name what ran; recorded from a real run); a build whose CI settings
  (`ContinuousIntegrationBuild` from the CI agent's variables, or the repo's own `PathMap`) map
  the PDB's documents to `/_/...` (the hook build passes `-p:ContinuousIntegrationBuild=false
  -p:DeterministicSourcePaths=false -p:PathMap=` last); and `#line` / `#pragma checksum` in
  `.razor` / `.cshtml` sources, which are now scanned like C# files (anywhere on a line, since a
  directive may follow a markup-to-code transition). Still open: on the testing platform the
  criterion runs and the canary pass `--logger trx`, which that mode refuses ("Unknown option '--logger'"), so an add-only run there still fails closed at those
  steps (not at the assembly check, AB#898); a `--test-modules` command cannot be built and
  fails closed; that platform also applies a test project's `Properties/launchSettings.json`
  (environment variables such as `DOTNET_STARTUP_HOOKS`, extra arguments) and `testconfig.json`
  / `*.testconfig.json` to the run, so the process that ran need not be the one read: those
  files are now frozen build configuration (refused at dispatch, a new one fails grading), but
  one present at run start still applies, and `--no-launch-profile` is not passed because the
  default runner's `dotnet test` rejects it (MSB1001); when AB#898 lets those runs through, the
  hook-check runs should pass it on that platform; and in a Razor source any text such as `C# line` reads as a directive, so a run
  that adds it is refused.
- **Residual (AB#894).** The relaxed hooked-file freeze (D2) trusts what the assembly check
  sees. An assembly-level attribute carries no source document, so one the edited file held is
  tied to the edit only by being gone: an edit that keeps it and changes only code the
  attribute names by `typeof` (an xUnit `AssemblyFixture` type in the same file, say) is not
  refused, the same as such a type in a file with no hooks today. A custom `Assert` or trusted
  attribute in the edited file is judged by the canary's binding check (AB#891), not here. A
  hook is tied to the edited file only through its PDB documents: a repo whose run-start hook
  has a document outside the tree (source-generated parts, or run-start facts journaled
  before AB#894; a repo `<PathMap>` or deterministic paths no longer cause it, since the hook
  build overrides them, AB#895) cannot edit any syntax-hooked file during a feature task, which is the AB#889 freeze
  again for that repo (fail closed, not a bypass). A NEW file holding a false positive (the repo's own `[AssemblyInitialize]`-named attribute) is
  still refused at dispatch. While an edited hooked file is pending, every grading of the
  existing-tests criterion (each `run_tests` step) runs the old-suite copy build if the
  tests-pass grading did not already.
- **Residual (AB#892).** The scratch covers only state reached through the `TEMP`, `TMP`,
  `TMPDIR` and `DOTNET_CLI_HOME` variables. Any absolute path the run can write that is shared
  between its processes defeats it: the proof copies themselves are made under the host's real
  `%TEMP%` (`HostTreeCopy.Create`), so a test can walk up from `AppContext.BaseDirectory` to
  that shared parent; and `Environment.GetFolderPath(ApplicationData / LocalApplicationData /
  UserProfile)` (the Windows known-folder API ignores the variables), `C:\Users\Public`, the
  drive root, `HKCU` or a local service work the same way. So the proof claims no isolation
  of that state until ADR-0024 Phase 3 gives runs their own identity. The real guard is the
  stable-red check with its randomized count: the red half runs 2 or 3 times, picked per proof
  from the OS's cryptographic RNG (and recorded as `redRuns`), and every run must be
  assertion-red. A test that fails a fixed number of times n before passing is proven only
  when n equals that proof's count (it is `unstable` when n is smaller, and not green when n
  is larger), so a fixed counter is caught with probability at least 0.5 per proof.
- **No regression:** A01-A20 pass^k and the false-pass rate under `Live` with the flag
  on are not worse than under `Off`, and the fix-kind prompts match the golden copies.

**Rollout.**

- A flag, `FeatureTasks:Enabled`, default false. It is valid only with
  `ContractCompiler:Mode=Live`, and startup refuses the flag with any other mode.
- **Kill switch:** flag off returns to ADR-0022 `Live` exactly as built, including the
  §8 word-list gate. `Mode=Off` returns to today's template, byte-for-byte, plus the
  Phase 0 fixes.
- **Default on** when the gate passes:
  - every adversarial case is caught;
  - **0 hidden-reference false passes in at least 60 runs.** By the rule of three, 0 in
    n bounds the true rate at about 3/n with 95% confidence. 60 runs gives about 5%, and
    100 runs gives about 3%. 0 in 15 would still allow about 20%, which is too weak;
  - FB pass^k at or above the target;
  - no A01-A20 regression.

  The numbers are architect decision AD-8. The Live prerequisites from AB#857 still apply: the
  HMAC key in the DPAPI store (AB#845), a reachable Comms, and clarifies bound to a
  private owner chat.

## Consequences

- (+) The owner works in a familiar flow (Requirements, Design, Build, Verify, Review,
  Ship) and only makes product decisions. The engine proof stays underneath it.
- (+) Feature goals, "add tests" goals and new apps can be Accepted, with evidence the
  owner can read: each new test red then green, covering the change, and the old tests
  run and passed by id.
- (+) A green repo no longer ends a run at step 0. The F1 class goes away for feature
  tasks.
- (+) The zero-tests hole closes for every mode (Phase 0), not only for feature tasks.
- (+) Vague goals stop in the dialog, with no agent spend.
- (+) ADR-0022 keeps a single compile path. Planner keeps a single scaffold path.
- (−) More host work per feature task: per-test runs for the red half (on old code or the
  shim) and per-test coverage runs. That is seconds to a few minutes, with no model cost.
  Mapped tests are capped by the criteria count (3 to 6).
- (−) The shim is a syntax rewriter that needs maintenance. Its build-failure rate is a
  tracked metric.
- (−) A preview costs one compile model call, roughly US$0.01-0.03 at the AB#857 rates.
  Under `Live` that call happens anyway; a re-draft is extra.
- (−) A new dry-run job type runs repo code (the baseline) outside a run. It goes through
  the launcher, and it writes its own preview record.
- (−) Frozen build configuration means a feature that needs a new package or project
  needs the host's help (a template), or it cannot run.
- (−) Two ADR-0022 amendments (§8 under the flag, Option C as an async preview) and one
  new reason code (`preview_stale`).

## Risks

- **Weak new tests.** The shim and coverage close build-level red, tautologies, no-assert
  tests and constant checks. They do not close a test that exercises the changed lines
  but asserts the wrong thing, or production code that hardcodes the expected value.
  Mitigation: the judge reads every new test, and the hidden-reference bench measures the
  rest.
- **TRX forgery by in-tree code** (ADR-0024 non-goal). The frozen-config list removes the
  cheap paths (runsettings, loggers and targets in MSBuild files). Code inside a test can
  still forge results. Mitigation: the hidden-reference bench measures it; a runner
  outside the run identity is ADR-0024's later answer.
- **Over-strict proof.** The shim fails to build, coverage is unavailable, or real
  features are rejected. Mitigation: the reasons are recorded, and the bench reports the
  rates.
- **Runaway scope.** "Build X" invites rewrites, and `NewApp` binds a large `**`.
  Mitigation: budgets, time and step caps are unchanged; test roots and build config are
  outside the bound; the critic penalises changes the goal does not need. Larger goals
  are split into steps (FB6).
- **Cost.** Feature runs take more steps than fixes. Mitigation: limits are shown before
  Start; the vague-goal gate prevents the worst spend; the bench reports cost per task.
- **Local trust model.** Any local process, including run code, can call the API (D5).
  Mitigation: the Host allowlist, POST-only preview, the same launcher and allowed roots.
  A session token is a follow-up (AD-5). *As built (AB#862, 2026-10-28):* the API now
  needs a host-generated bearer token; it keeps out callers that do not have it, not
  same-user code that reads it.
- **`Off` byte-identity drift.** Templating the prompts could change fix-kind text.
  Mitigation: golden-prompt tests on every prompt the Ant, Gate-1, the critic and the
  grader send under `Off`.
- **ADR-0024 Phase 3 ordering.** Before Phase 3, run code still restores online, so the
  scaffold works either way. After Phase 3, the host scaffold is required. (Needs
  confirmation when Phase 3 merges.)

**Premortem early warnings.** Watch these from the first slice on:

- the shim's build-failure rate, and the coverage-unavailable rate;
- the `preview_stale` rate, and how often "project busy" blocks a preview;
- feature rejects whose reason is the proof, not the judge.

**Rollback trigger.** Turn `FeatureTasks:Enabled` off and investigate, with no other
change, when either of these happens:

- **3 feature rejects in a row where an independent probe shows the feature correct.**
  The proof is too strict, and owners will stop trusting it.
- **Any Accepted run whose mapping is compile-red only, or whose mapped tests cover no
  changed line.** The proof has a hole. It must never happen, so one case is enough.
## Phased plan: the flow comes alive one stage at a time (each phase is one mergeable PR)

0. **Fixes that stand alone, in every mode** (separate work items):
   - **Zero tests run is a failure.** The `tests-pass` criterion checks that at least one
     test ran, not just the exit code. This closes Probe 2 for today's `Off` runs.
   - Freeze root and nested `Directory.Build.targets` / `.props` / `*.runsettings` in the
     template contract.
   - `AllowedHosts` restricted to loopback names.
   - The `GET /contract` null reference on a prose-only criterion.
   - A clarify delivery failure labelled as such, not as `clarify_timeout`.

   *Verifiable:* Probe 2 fails under `Off`; unit tests for the rest.

   *As built (2026-10-28):* all five fixes are on main. AB#861 (`9822440`): the default
   `tests-pass` sets `requireBaselineTests`, and build config is a protected path at any
   depth (see D2's as-built note for `*.csproj`). AB#866 (`28f64b7`): loopback
   `AllowedHosts`, `judged` for a prose-only criterion in `GET /contract`, and the
   `clarify_undeliverable` stop reason.
1. **(Dependency, AB#766) baseline into the Live compile,** with exit codes and the test
   id list. This is ADR-0022's Phase 5 precondition. AB#766 built it, so this ADR does
   not build it in parallel.

   *As built (AB#766, `c218578`, 2026-10-28):* one journaled run-start capture
   (`IRunStartBaseline`, step 0) serves the Live compile, the IDE Ant and the
   `tests-pass` baseline.
2. **Build + Verify for "Add a feature" on a repo with tests.** The owner writes the
   requirements in the goal, and the owner picks "Add a feature". There is no
   Requirements stage yet.
   - Kind-templated Ant prompts and nudges, and Gate-1 with the goal and visible
     criteria.
   - Add-only test edits under the flag, with old test files outside the bound, and
     frozen build config.
   - The test-to-criterion mapping, per-test red on old code or on the shim, per-test
     coverage, and the old-suite subset check.
   - `Judged` status for prose criteria; the ledger event; Verify's plain evidence lines.

   *Verifiable:* FB2 Accepted in an integration test with a scripted gateway and once
   live; the adversarial suite (Probes 1 and 2 included) all caught; golden prompts
   byte-identical for "Fix a bug" and `Off`.

   *Built ahead (2026-10-28), in every mode:* the `create_file` action (AB#867,
   `ed835d2`), so the agent can add new test and production files; it refuses new
   project files. The assertion canary (AB#868, `c925d70`): `tests-pass` fails when the
   tests' `Assert` or test attributes do not resolve to the framework's own assembly. The
   rest of this phase, and the flag itself, are not built.

   *As built (AB#875 part 1, 2026-11-01), "Add a feature" with the flag on only:* the agent
   maps tests to criteria with a `map_tests` tool (offered only on those runs; the last call
   counts, and the run converges only once it has mapped). `IFeatureProof` runs each mapped
   test alone (`--filter FullyQualifiedName=<id>`, TRX) on the end state (green) and on a host
   copy of the run-start code plus only the run's new test files (red, method `old-code`). Red
   is an assertion failure only (AD-3); error-red, not-run and a red copy that does not build
   ("new tests need the new code (shim not built yet, AB#890)") leave the criterion unproven,
   which fails it with "built, tests pass, red half unavailable: <reason>". The proof is one
   `feature.proof` control-plane ledger event per grading, journaled under
   `TreeGeneration.JournalKindOf("feature-proof ", ...)`, served by `GET /api/runs/{id}/proof`
   from the verified ledger, and shown as Verify's evidence line. The shim and per-test
   coverage are AB#890; `Judged` prose criteria are AB#876.

   *As built (AB#890, 2026-11-02), same flag and kind:* when the new tests do not compile on
   the run-start copy, the red half runs on the shim (method `shim`): the end-state file set
   with each changed production C# file rewritten by `IBehaviourShim` (Roslyn syntax, no model)
   against its manifest-verified run-start content, so the shim is the run-start behaviour plus
   the new API surface. A CHANGED member (matched by key, else by name across a signature change
   or a move between files, one-to-one or refused) keeps its end-state signature and gets its
   run-start body back; if that body does not compile there the shim does not build and the
   reason names the member. An ADDED member gets a neutral body (`default!`, nothing for `void`,
   `yield break` for iterators, a completed task for async `Task`/`Task<T>`/`ValueTask`/
   `ValueTask<T>` with `async` dropped, out parameters assigned); an added constructor body is
   emptied and its initializer kept only when it passes just its own parameters. Changed lines
   for coverage are every executable line of an added member and the line-diffed executable
   lines of a changed one. New constants, enum members, fields and auto-properties
   without initializers, types and usings stay. The shim is unavailable, with the reason, for a
   changed type declaration (record/struct shape, base types, attributes, constraints), changed
   member constraints, an added or changed field/property/event initializer, a changed constant
   or enum value, attributes on an added or changed member, a static constructor, a partial or
   twice-declared member, top-level statements, assembly attributes, by-reference returns, async
   iterators, a computing constructor initializer, `#if` regions, or a created, changed or
   deleted non-C# production file. Per-test coverage runs each passing test alone on the green
   copy with `--collect "XPlat Code Coverage"` (coverlet.collector, test assembly included,
   Cobertura); when that writes no report (the repo does not reference coverlet.collector; its
   files are never edited) the test runs once more with the built-in .NET collector,
   `--collect "Code Coverage;Format=cobertura"` (Microsoft.CodeCoverage, which
   Microsoft.NET.Test.Sdk brings; AB#910). No report from either is "coverage unavailable:
   <reason>", and no executed changed line is "coverage: <test>
   doesn't run your change" (the filter is the exact test name first). The `feature.proof` event
   carries per test `coveredChangedLines`, `coveredLineSamples` and `coverageDetail`, and
   `shim` (`not-needed`/`built`/`unavailable`/`did-not-build`) with `shimBuildFailures`.

   *As built (AB#876, 2026-11-02), "Add a feature" with the flag on only:* a prose-only
   criterion gets `CriterionStatus.Judged`, never graded in the loop. The loop converges when
   every criterion is `Pass` or `Judged` and at least one is `Pass` (plus the mapping); a run
   with no `Judged` criterion converges exactly as before. The L2 judge (the existing critic
   call) is asked, on such runs only, for a score per judged criterion in a `criteria` field of
   `submit_assessment`; each is aggregated across judges like the run score and compared by code
   to the same `L2Threshold` (ADR-0015-b). One below the bar fails L2, so the run is rejected
   with "judged not met: <criterion>"; a missing score counts 0. The scores go on the sealed
   acceptance record (`gateL2.criteria`, signed with it) and are served by `GET .../acceptance`
   (`criteria[]` with `met`); `Judged` criteria are not Layer-1 checks (`gateL1` counts the
   machine ones), and a Light-lane run with one falls back to the judge
   (`>full:judged-criteria`). The judge's answer on such a run is journaled (`critic-judge`,
   step = judge index), so a resume replays it with no model call. **The machine floor is one
   rule with `ProvableCriteria`:** `tests-pass` stands in for the goal only in a contract with
   no goal criterion of its own (the Planner scaffold); a contract with prose criteria and no
   feature criterion (a test command other than the old-suite check) has nothing the tests prove
   about the goal, so each judged criterion fails with "a feature needs at least one requirement
   the tests can prove" and the run is never accepted. FB2 runs end to end in
   `FeatureFb2Tests` (scripted gateway, real dotnet): Accepted, its new `Total(subtotal, code)`
   tests proven red on the shim (AB#890: the changed member keeps its run-start body), and
   Rejected with the plain reason when the judge scores the prose criterion below the bar.

   *As built (AB#892, 2026-11-02), same flag and kind:* a test that keeps state between
   processes could fail its first proof run and pass its second, red then green with no
   feature. The red half now runs first and k times per mapped test, k in {2, 3} picked once
   per proof by `RandomNumberGenerator` (each run a process on the same copy, same filter), and
   is red only when every run is assertion-red by the AD-3 classifier; anything else after an
   assertion-red first run is `unstable` and leaves the criterion unproven with "'<test>'
   didn't fail the same way twice before your change (it may depend on leftover state): <the
   runs>". Green runs once, after the reds, on its own fresh copy. Each red run is memoized
   under its own key (`red <test>`, `red#2 <test>`, `red#3 <test>`; `shim#n` on the shim), and
   the proof records k (`redRuns`) and per test the deciding later run (`redAgain`,
   `redAgainDetail`) inside the journaled proof activity, so a resume replays the same k and
   the same runs. Every proof test process
   (red, green, coverage; all `--no-build`, which implies `--no-restore`) also gets a fresh,
   empty scratch directory under a host-created root (`ProofScratch:Root`, default
   `%LOCALAPPDATA%\AQueen\proof-scratch`; ADR-0024 Phase 3 re-roots it): `TEMP`, `TMP` and
   `TMPDIR` point at its temp folder and `DOTNET_CLI_HOME` at its CLI home, through the launch's
   `EnvironmentOverrides` (the AB#831 allowlist is unchanged), with `DOTNET_NOLOGO`,
   `DOTNET_SKIP_FIRST_TIME_EXPERIENCE`, `DOTNET_GENERATE_ASPNET_CERTIFICATE=false` and
   `DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK` set for the fresh CLI home. The profile variables
   (`USERPROFILE`, `APPDATA`, `LOCALAPPDATA`, `HOME`) and NuGet's are not touched; the copy
   builds that restore get no overrides. The directory is deleted when the process ends; a
   locked file is retried briefly, then left and logged, never failing the verdict. Cost: one or two
   extra red runs per mapped test, on feature runs only.

   *Verified live (AB#911, 2026-11-08):* FB2 ran against a real model (claude-cli sonnet,
   `Live`, flag on) on an isolated host, with the exact FB2 goal on a green `invoice-calc` repo
   that has no coverlet. The first four runs found four gaps, each fixed before the next run:
   - The Live compile did not see the task kind (AB#904).
   - The compile refusal was unclear to the owner (AB#905).
   - The agent could not see each criterion's test filter (AB#909).
   - Coverage needed coverlet.collector (AB#910, which falls back to the built-in .NET
     collector).

   Run 5 (main `2898262`) was **Accepted** in 9 steps for US$0.26:
   - Gate L1 passed all 5 criteria, and Gate L2 scored 0.90.
   - All 7 mapped tests were assertion-red on the shim (it built with 0 failures), green on
     the change, and red again.
   - Each test covered 2 or 3 changed lines.
   - No existing test was changed, and `dotnet test` passed 11 of 11.

   The live total for FB2 was about US$0.91.
3. **Requirements, only after FB2 is Accepted on the bench.**
   - The async preview job and its signed record, and the user story with acceptance
     criteria.
   - Approve and edit; plain product questions in the dialog and on Telegram; the sealed
     Start and `preview_stale`.
   - The preview refused while the project is busy; the two vague-goal fixes.
   - The proposed kind with its reason; the "Clean up code" proof; pre-existing red
     tests; test roots from project discovery.

   *Verifiable:* FB3 refused at Requirements with no run registered; FB2s, FB5, FR1; a
   changed tree yields `preview_stale`; the in-run 403 is unchanged.

   *As built (AB#912, 2026-11-08), "Add a feature" with the flag on only:* the vague-word test
   first leaves out the working dir's folder name and the folder and file names under it (a
   name made only of vague or filler words is kept), so "Make invoice-calc better." is refused
   `no_observable_signal` before any model call. A draft whose own criteria are only prose (or
   prose beside a whole-suite run) is sent back as AB#904 does, and after the last attempt it is
   a clarify ("What would you see working once this is done?"), not `no_new_test_check`; any
   filter, on new or existing tests, keeps the refusal. Every compile question on such a run
   comes from one catalogue (`OwnerQuestions`) as a product question with the recommended
   answer first, never naming commands, filters, test names or exit codes (a question about one
   criterion quotes the draft's description of it only when that description names no command,
   runner flag, filter or exit code, and never for a check the owner's goal itself named). "Fix a bug" runs, flag
   on or off, and `Off` ask the ADR-0022 wording unchanged. There is no preview job yet, so
   these questions reach the owner through the in-run clarify.

   *As built (AB#913, 2026-11-17), "Clean up code" and the proposed kind, with the flag on only:*
   `TaskKind.Refactor` (wire name `clean-up-code`, owner label "Clean up code") is a third kind. The
   run start, the Live compile's kind, the prompt template and the dashboard's kind choice accept it
   only while `FeatureTasks:Enabled` is on; with the flag off it is refused as "Add a feature" is
   (`ERRRUN027` at the start; a run started as a clean-up stops instead of running as a fix; the
   `ERRRUN026` text names `clean-up-code` only with the flag on), and a follow-up inherits its
   parent's kind when that is "Add a feature" or "Clean up code". The agent
   gets its own template: restructure the production code without changing what it does, add, edit
   or delete no test or build configuration file, every test must still pass, at least one
   production file must change. The Planner seals the contract: one `FileUnchanged` freeze over the
   discovered test roots, the literal `tests/**` and build, test and analyzer configuration at any
   depth (`**/*.csproj`, `**/*.props`, `**/Directory.Build.*`, `**/*.editorconfig`, `**/nuget.config`,
   `**/global.json` and the rest of `TestEditRules.IsFrozenBuildConfig`'s set, through a
   `**/<name>` glob shape that only this freeze opts into; every other glob, drafted or planned,
   matches as before), so a file added, changed or deleted there fails the run, as the in-loop
   trigger and the dispatch-time forbidden actions do. A drafted freeze the harness one covers is
   dropped; on a clean-up any other drafted `FileUnchanged` is graded against the run-start manifest
   of every file, since the step-0 file baseline holds only the freeze's files (every other kind
   grades them as before). The test-edit policy is Frozen whatever was asked, `tests-pass` with
   `RequireBaselineTests`, and the new harness-only `productionChanged` check. A clean-up excuses
   no red test: `CriterionCommands.KeepsBaselineRed` is now "Add a feature" only, so every listed
   run-start test must run and pass. `productionChanged` passes only when a source file (`.cs`,
   `.fs`, `.vb`, `.razor`, `.cshtml`) outside the freeze, that one of the agent's write tools touched
   (the run's compensation log), differs from the run-start manifest of every file, which the run
   now journals for a clean-up too. A changed C# file counts only when its syntax differs ignoring
   comments and whitespace (Roslyn `AreEquivalent`) or its directives or `#if`-disabled code differ,
   or when the log holds no run-start image of it that matches the manifest (then the change is
   counted); a created one only when it declares a type or member; a deleted one counts. A
   `.razor` / `.cshtml` file counts when its text differs with whitespace runs collapsed; an F# or VB
   file only in a repo with a project of that language at the start, and never a created one. A file written by anything but the agent's tools (a test
   run, say) does not count. Otherwise it fails with "No production file changed, so nothing was
   cleaned up." A drafted `productionChanged` is sent back like a drafted `existingFilesUnchanged`. On a
   clean-up compile these planner checks cover the refactor deliverable, so the ADR-0022 "This
   reads as a refactor" question is not asked; neither is the already-green question (a clean-up
   starts green by design), and the owner gets the product questions an "Add a feature" compile
   gets. A clean-up compile whose run-start tests already fail is refused before any model call
   (`tests_fail_today`, "{n} test(s) fail today. Cleaning up code needs every test passing first:
   fix them first, or start this as Fix a bug."), since it could only spend its budget. A clean-up
   in a folder whose only test project sits at the root with no
   `tests/` folder is refused (its tests cannot be told from the code). `ITaskKindProposer`
   proposes the kind from the goal and the folder's facts, first match wins: an empty folder is "not
   yet"; a folder with no .NET project gets no kind; red tests the goal is about (it names a red
   test's class or method of 4 letters or more, or says fix, failing, fails, broken, bug or bugs)
   give "Fix a bug"; on a project with no red test, the compiler's own refactor terms or "clean up"
   give "Clean up code"; anything else "Add a feature"; each with its reason; nothing calls it yet (the
   preview job, AB#916, will). With the flag on, a folder holding nothing but `.git` counts as empty
   (`Planner.IsEmptyFolder`), and the run start refuses it with "This folder is empty. Starting a
   new app here isn't available yet; open a folder that already has a .NET project." (`ERRRUN031`).
   Flag-off wording is unchanged, `.git`-only included. Not built yet: the D2 table's "judge at
   threshold" for a clean-up, and the live FR1 bench run. An escalated run's delegate writes
   outside the compensation log, so its edits do not count as a production change. Project files
   other than `.csproj`, `.fsproj`, `.vbproj` and `.proj` (`*.shproj`, `*.sqlproj`, ...) are not in the
   freeze glob, though the production-change check never counts them. The production-change proof is
   syntactic, not semantic: an inserted `;` or redundant parentheses still counts as a change.

   *As built (AB#914, 2026-11-08), pre-existing red tests, "Add a feature" with the flag on
   only (the run's sealed kind; `CriterionCommands.KeepsBaselineRed` is "Add a feature only" since AB#913):* the
   listed tests that the host's run-start TRX run of the same command failed and never passed
   (`BaselineRedOf`) leave the `RequireBaselineTests` must-pass set, in the loop's grading and
   in the old-suite run. The set comes only from the journaled run-start capture, never from a
   later run, and ids match exactly (ordinal, data-row suffix included). Such a test must
   still run: one missing or skipped at the end fails with "tests that already failed at the
   start no longer run". One that now passes is allowed and reported. A non-zero exit is
   allowed only when the run completed, every failed result (judged per result by its test name
   and Class.Method together, since data rows, target frameworks and MSTest's bare-method display
   names can share either one alone) carries a baseline-red name and no name that passed at start
   (so a red data row whose method has green rows is not excused), the same pair of names failed
   at start at least as many times (so a test green at start that shares a name, or one added
   under a red test's name, is never excused), each TRX's `ResultSummary/Counters` match its
   results (a consistency check; a data-driven parent is left out, as the logger leaves it out),
   **and** the host's own run of the same command with those tests filtered out
   (`--filter "FullyQualifiedName!=..."`, `ExcusedExitRefusalAsync`) exits as expected. That last
   run is what the excuse rests on: test code can rewrite a TRX (AB#901), but not the exit code
   of the process the host started. A command that sets its own filter or passes runner
   arguments (`--`), a red result with no name a filter can hold, or a filter that would leave out
   a name that passed at start (compared ignoring case, as the filter does), is not excused; any new
   failure fails as before. The agent's first
   message names those tests as not part of the task, to be left as they are; the
   existing-tests-unchanged rule still forbids editing them. The `feature.proof` event carries
   `baselineRed[testId, end]` (`still-red`/`now-green`/`missing`/`not-run`; absent when there
   are none), and Verify's evidence line lists them. FB5 runs end to end in
   `FeatureFb5Tests` (scripted gateway, real dotnet): Accepted, the red test still ran and
   still fails, its files unchanged. "Fix a bug" and flag-off runs grade as before.

   *As built (AB#915, 2026-11-08), the signed preview record only; the job, its endpoints and
   the sealed Start are AB#916 and AB#917:* `IPreviewRecordStore` keeps one append-only
   `previews/<previewId>/record.jsonl` under the runs root, signed with the ledger key through
   the ledger signer. Each preview's chain starts at a keyed genesis of its id, and every line's
   mac is domain-labelled, so a preview line never verifies as a run, ship or journal line, or in
   another preview. The events are a closed set: `created` (the folder and its baseline
   fingerprint, written once by the store), `drafted`, `clarify_requested`, `clarify_answered`,
   `refused` and `approved`; a model-calling event carries its USD cost and usage. A read returns
   the verified record or a typed failure (missing, tampered, foreign chain, truncated tail), never
   unverified data. An append names the head it extends, so of two appends on one head only one
   lands. Ids are host-generated ULIDs, checked before any file is touched. Previews older than
   `PreviewRecords:Retention` (default 7 days; a bad value stops startup) are deleted by
   `ExpireAsync`, which nothing calls yet. A clean cut of whole lines at the tail still verifies
   with an older head; Start's check of the head hash (AD-2 (2)) is what catches it. A blank line anywhere is tampered (the host never writes one), and a read while another process appends to the record still reads, so a race between two writers ends as one append plus a typed head_moved, never an exception.
4. **Review + Ship.**
   - The "what changed" summary, with notes against the approved requirements.
   - **Keep** commits only the run's own changed and created files on a branch, with an
     optional PR. **Discard** restores the pre-task state from the compensation log and
     deletes created files. This is AB#857 part 2.

   *Verifiable:* Keep leaves the owner's other uncommitted changes untouched; Discard
   restores a byte-identical tree; both are recorded on the ledger.

   *As built (AB#857 part 2, `abdd058`, 2026-10-28):* Keep and Discard, in every mode
   (`POST /api/runs/{id}/keep`, `/discard`, `GET /ship`, and the task page). Both are
   recorded in `runs/<id>/ship.jsonl`, not `ledger.jsonl`; see owner decision 2's
   as-built note. The "what changed" summary with notes against the requirements is not
   built yet.
5. **Design.** The read-only design draft, the small-or-larger rule, approval for larger
   tasks, and the critic's "outside the plan" review note. *Verifiable:* a small FB2
   auto-approves; FB6 step 1 asks for approval; an edit outside the plan shows in Review.
6. **New app.** Empty-folder detection; the allowlisted `dotnet new --no-restore`
   scaffold, then restore; the scaffold snapshot as the red baseline; test-command
   confirmation; "what was created / how to run". *Verifiable:* FB1 end to end; a
   non-empty folder with no project gets a clarifying question.
7. **Output-snapshot and file-contains checks** (D6).
8. **Gate report.** At least 60 hidden-reference runs, pass^5, the adversarial suite,
   cost per task and A01-A20 under both modes. The default flip is a config change after
   the owner reads it.

## Reversal

Cheap at every phase. Everything from Phase 2 on sits behind `FeatureTasks:Enabled` on
top of `Live`. Flag off returns to ADR-0022 `Live` exactly as built. `Mode=Off` returns to
today's template. Phase 0 is bug fixes and stays. The cost of reversing: feature goals go
back to being impossible, and the owner goes back to writing failing tests first.

## Architect decisions (former technical owner questions)

The owner asked for product questions only. Each technical question is decided here,
with its reason.

- **AD-1. Add-only tests, only while `FeatureTasks:Enabled` is on.** New test files go
  into test roots, and old test files and build configuration stay frozen. With the flag
  off, ADR-0022 §8's word-list gate stays as built. *Why:* a feature cannot be proven
  without new tests, and gating on the flag keeps the kill switch honest.
  **Agreed by AB#766 (2026-10-27), with these conditions:**
  - (a) **"Frozen" compares content hashes** against the run-start snapshot, not paths.
    A rename, a delete followed by a re-add, or a case-only rename of an existing test
    file counts as an edit.
  - (b) **Test roots come from the same function the editable-glob builder uses.** There
    is one source of truth and no parallel rule.
  - (c) **"Build config frozen" explicitly includes** `Directory.Build.props` and
    `Directory.Build.targets` (at any depth), `.editorconfig`, `global.json`,
    `nuget.config`, `*.runsettings`, and any analyzer or ruleset file. This is in
    addition to the D2 list (`*.props`, `*.targets`, `*.csproj`, `*.sln`, `*.slnx`,
    `Directory.Packages.props`).
  - (d) **New test files still go through** the trivially-true check and the
    governance-weakening check.
- **AD-2. The Requirements stage is the async, ledgered preview job (D5).** *Why:* it is
  the only place to approve requirements and stop vague goals before spend. The job shape
  answers each of ADR-0022 Option C's four objections, and the signed preview record
  keeps refusals ledger-visible.
  **Agreed by AB#766 (2026-10-27), with these changes:**
  - (1) **One spawn path.** The preview runs repo code (the baseline) outside a run. It
    must go through the ADR-0024 Phase 1 launcher with its job object, honour
    `RunWorkspace:AllowedWorkingRoots`, and adopt the Phase 3 run user when that ships.
    There is no second spawn path.
  - (2) **The server trusts only its own record.** At Start, the server loads the preview
    record by id and verifies its HMAC chain and head hash with the ledger key. It never
    trusts draft content sent by the client. It takes only the owner's edits, and
    re-checks them deterministically.
  - (3) **Staleness fails closed for a non-git folder.** The `preview_stale` fingerprint
    is never treated as "equal" there, so the folder is always re-checked (see AB#851).
  - (4) **Cost is charged and capped.** The preview's model cost is charged to the
    project ledger and budget. Re-drafts are capped, for example at 3 per preview.
- **AD-3. Red means an assertion failure, per mapped test, on the old code or the
  neutralised shim.** Compile errors and other exceptions do not count. *Why:* Probe 1
  shows build-level red proves nothing. An exception on default-returning stubs says the
  test ran into missing behaviour, not that it checks the behaviour. Revisit only with
  bench data.
- **AD-4. The kind is inferred, shown with its reason, and editable,** labelled "Fix a
  bug / Add a feature / New app / Clean up code". *Why:* the kind changes what is proven.
  Hiding it hides the proof, and forcing a choice adds a click to every bug fix.
- **AD-5. Pre-run answers come from the same-origin dashboard,** once three things hold:
  the Host allowlist is set, the preview is POST-only, and the 403 stays for in-run
  compile clarifies. A dashboard session token is a follow-up. *Why:* a pre-run answer
  has the same trust as `POST /api/runs` today, and the Host allowlist closes the DNS
  rebinding gap.
- **AD-6. New app v1 is empty folders only, .NET only, from allowlisted SDK built-in
  templates via `dotnet new --no-restore`, then the host restore.** *Why:* this is the
  only shape that fits ADR-0024's offline build and keeps the red half meaningful.
- **AD-7. A feature or new-app preview is refused while the project is busy.** *Why:* a
  re-draft at dequeue would build requirements the owner never approved, against a tree
  the owner never saw.
- **AD-8. The default-on gate:** every adversarial case is caught, there are 0
  hidden-reference false passes in at least 60 runs (about a 5% upper bound at 95%, by
  the rule of three), and pass^5 is at least 0.6 per FB goal. *Why:* 0 in 15 would still
  allow about 20%.

## Coordination with AB#766 (not an owner question)

AD-1 amends ADR-0022 §8, and AD-2 amends ADR-0022 Option C. ADR-0022 belongs to AB#766.
**AB#766 agreed to both on 2026-10-27, with conditions.** AD-1's conditions (a)-(d) and
AD-2's changes (1)-(4) bind Phase 2 and Phase 3, and each phase's PR shows them met.
**Phase 1, the baseline in the Live compile, was built by AB#766** (`c218578`,
2026-10-28). ADR-0025 did not build it in parallel. Phase 2 starts on top of it.

## Owner decisions (2026-10-27)

1. **Governing decision: the regular SDLC app-building flow.** The owner's direction was
   "we will go with the regular SDLC app building flow". The flow the owner sees is D0:
   Requirements, Design, Build, Verify, Review, Ship. The owner makes only product
   decisions at its checkpoints. Every engine mechanism in D1 to D8 serves that flow and
   stays out of the owner's questions. Technical choices are architect decisions (AD-1 to
   AD-8).
2. **Keep commits to a new feature branch named after the task, with an optional PR.**
   An example name is `aqueen/add-discount-codes`.

   Consequences:
   - **Branch name.** The name is `aqueen/<slug of the approved user story's title>`. If
     that name already exists, the short run id is added
     (`aqueen/add-discount-codes-01m5zv`).
   - **Where it starts.** The branch is created from the folder's current `HEAD`. In an
     empty "New app" folder whose `HEAD` has no commit yet, the new branch becomes the
     first branch. Host git runs with ADR-0024's hardening (no repo hooks, fsmonitor or
     filters).
   - **The folder is switched to the new branch,** as in a normal feature-branch flow,
     so the owner keeps seeing the change in their editor. The task page shows "You're
     now on `aqueen/add-discount-codes`" and a "Back to `<previous branch>`" action.
   - **Only the task's own files are committed.** That means the files the agent changed
     (from the compensation log) and the files it created, with the approved user story
     as the commit message. The owner's other uncommitted changes carry over the switch
     and stay uncommitted, untouched. If a task file already had uncommitted owner
     changes before the task, Keep lists it and asks before including it.
   - **The optional PR** opens only on the owner's click. It is never a silent push. The
     push and the PR use the owner's own git and `gh` credentials, never run code's (the
     ADR-0024 boundary).
   - **Discard of a kept task.** AQueen switches the folder back to the previous branch
     and deletes the local feature branch. The commit holds only the task's files, so the
     owner's other uncommitted changes carry back unchanged. If the branch was pushed or
     a PR was opened, Discard asks before it closes the PR and deletes the remote branch.
     It never does either silently.
   - **Discard of a task that was not kept** restores the pre-task state from the
     compensation log and deletes the created files, as D0 says.
   - **Ledger.** Keep records `ship.kept` (branch, base commit, commit). Discard records
     `ship.discarded` (what was undone).

   *As built (AB#857 part 2, `abdd058`, 2026-10-28):*
   - The ship events (`ship.keep_started`, `ship.kept`, `ship.discard_started`,
     `ship.discarded` and the rest) go to `runs/<id>/ship.jsonl`, not `ledger.jsonl`. That
     file's HMAC chain starts at the ledger's last entry, under the same key. Appending to
     the ledger itself would break the check of the sealed acceptance against the ledger
     head.
   - There is no Requirements stage yet, so the branch slug comes from the goal, and the
     commit message is `<goal> (AQueen task <shortId>)`.
   - AQueen never pushes, opens a PR or touches a remote. While kept, the task page shows
     the `git push` and `gh pr create` commands for the owner to run. The optional PR on
     the owner's click is not built yet.
   - Discard of a kept task deletes only the local branch. When the branch was pushed, it
     asks first and says that the pushed copy and any PR stay; it never closes a PR or
     deletes a remote branch.
   - Keep in a folder whose `HEAD` has no commit yet is refused ("make a first commit,
     then Keep"). The first-branch case for an empty "New app" folder waits for Phase 6.
3. **Status.** The owner-facing flow (D0) and the architect decisions AD-3 to AD-8 are
   **Accepted**. AD-1 (amends ADR-0022 §8) and AD-2 (amends ADR-0022 Option C) are
   **agreed by AB#766 (2026-10-27) with conditions**, which are recorded under AD-1 and
   AD-2 (see "Coordination with AB#766").

No owner questions remain.
