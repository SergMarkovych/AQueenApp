# ADR 0025 — Feature-building tasks: red-then-green proof, add-only tests, goal-aware agents, and a criteria preview before Start

- Status: **Proposed** (2026-10-27). Docs only; no code yet. Owner questions are listed at the end.
- Date: 2026-10-27
- Deciders: Serg
- Tracking: AB#860
- Builds on: [ADR-0022](0022-contract-compiler-in-live-run-path.md) (intent compiler, `Off | Shadow | Live`,
  owned by AB#766). This ADR adds to it and does not replace it. It proposes one amendment
  to ADR-0022 §8 (owner question 1).
- Relates: ADR-0010 (hidden reference tests), ADR-0015-b (judge emits a score), ADR-0017
  (terminal re-verify), ADR-0024 (run-code isolation, offline restore), AB#520 (criteria must
  bind the goal), AB#749 (holdout criteria), AB#857 (the experiment and usability walk this
  ADR is based on)

## Summary

AQueen can finish one kind of goal: "make the failing tests pass". A feature goal on a
green repo cannot be Accepted. A run cannot add tests. An empty folder cannot become an
app. The agent prompt and Gate-1 are written around failing tests, and Gate-1 never sees
the goal. Switching ADR-0022 to `Live` does not fix this (AB#857, below).

**Recommendation, in one paragraph.** A feature task proves itself with **new tests that
the agent writes, that fail on the run-start code and pass at the end**. The host checks
this after the Ant returns and records it on the ledger. All pre-existing tests must
still pass and stay unmodified. The judge scores the work against the goal. Under
`Live`, new test files are allowed by default and existing test files are frozen and
outside the edit bound. The goal and the criteria reach every model in the run. An
empty folder gets a host-made scaffold and an edit bound of `**` minus protected paths.
In the dashboard, the owner sees the drafted criteria before Start, can edit them, and
answers compile questions in the dialog. A vague goal is caught there, before any spend.
All of it sits behind a flag on top of `Live`. `Off` stays byte-identical, so "make the
tests pass" keeps working.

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

### Why, in the code (evidence only; line numbers at ac061d9)

1. **Prose-only criteria can never pass.** `CriteriaEvaluator.PassesAsync` returns false
   for any check that is not an exit-code or file-unchanged check, and a prose-only
   criterion has no check (`Engine/Runtime/CriteriaEvaluator.cs:112-127`). The Ant
   converges only when every criterion passes (`Engine/Ants/Ide/IdeAnt.cs:1031-1032`,
   `:1507-1508`). The compiler's own prompt says a prose-only criterion "goes to human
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
   exits 0 and `tests/**` unchanged (`Engine/Deliberation/Planner.cs:138-145`), with the
   test policy frozen (`:151`). This is AB#520 seen from the dashboard.
4. **Under Live the baseline-green probe cannot fire.** The Live compile builds its
   context without a test baseline (`Engine/Deliberation/ContractCompilerLive.cs:348-354`),
   so it uses `TestBaseline.NotCaptured` (`AQueenTypes/Types/Contracts/CompileContext.cs:11`).
   ADR-0022 names this as the hard precondition for its Phase 5.
5. **Tests unfreeze only on a word list.** Add-only test edits (`Planner.cs:203-216`,
   `:270-274`) are granted only when the intent matches a fixed phrase list
   (`AQueenTypes/Types/Configurations/ContractCompilerOptions.cs:58-62`) and the model's
   draft uses matching words.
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
can write tautologies such as `Assert.Equal(0, 0)`. That reason still holds. This ADR
does not make agent tests the score on their own. It requires each new test to be **red
on the run-start code**, which a tautology cannot be. It keeps the pre-existing suite as
a frozen floor, and the judge reads the new tests. The bench measures what slips
through against hidden reference tests (ADR-0010's own mechanism), so the claim is
tested and not just asserted. ADR-0010 fixtures keep their hidden reference suite
unchanged.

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
  start. A package the agent adds mid-run fails the build.

## Who knows what

| Component | Knows | Decides | Never knows or decides |
|---|---|---|---|
| Dashboard (New task dialog) | The goal text, the project, the preview: task kind, criteria, bound summary, limits, questions | What the owner edits, answers, and whether to Start | The contract scaffold; it sends criteria edits and a preview id, never a contract |
| Facade (`RunFacade`, controllers) | The request, the preview cache, the request source (dashboard or API) | Synchronous checks; it registers and enqueues the run, as today | It never compiles inside the Start request and never seals a contract (ADR-0022 Option C stays ruled out) |
| Compiler (ADR-0022) | Intent, clarifications, owner edits, run-start baseline, known tests, pinned criteria, folder state | Outcome (contract, clarify, refuse), task kind proposal, criteria, all deterministic checks | Globs, tools and budgets: those come from Planner |
| Planner | Task kind, working dir, fixture marker, domain | The scaffold: edit bound, test-edit policy, test command, budgets, failure conditions | The goal's meaning: it maps kind to scaffold, nothing more |
| IdeAnt (and Gate-1) | Goal, task kind, producer-visible criteria (holdouts withheld), bounds | Actions; in-loop convergence on visible criteria | The red-then-green verdict and acceptance |
| Queen post-Ant verification | Run-start snapshot, the agent's edits, the list of new test files | The red-then-green proof (host-run), reference tests (ADR-0010) | Nothing model-generated: it runs commands and reads exit codes |
| Judge (critic L2, semantic grader) | Goal, all criteria including holdouts, the proof record, the full new tests, the diff | A score per run, and a score per prose-only criterion | The verdict: deterministic code applies the threshold (ADR-0015-b) |

## Decision

### D1. How a feature task proves itself: red-then-green, recorded

A feature contract is accepted only when all of these hold:

1. **Each machine criterion is proven by at least one new test that is red on the
   run-start code and green at the end.** After the Ant returns, the host copies the
   working dir to a run scratch dir, restores every non-test file to its run-start
   content (from the saga compensation log that rollback already replays), keeps only the new test files,
   and runs those tests. They must fail. Then it runs them on the real end state. They
   must pass. Both runs go through the ADR-0024 launcher like any run code.
2. **Every pre-existing test still passes, and no pre-existing test file was modified or
   deleted** against the run-start baseline.
3. **The judge scores the work against the goal** at or above the threshold, as today.

The agent maps tests to criteria when it finishes. Each criterion lists the new test
ids that prove it. The host checks that every id it names is in the red-then-green set.
The judge sees the mapping and the full test bodies, and scores whether each test
actually exercises its criterion.

- **The proof goes on the ledger** as one control-plane event: the test ids, the red and
  green exit codes, the red kind (`assertion` or `compile`) and the mapping. The verdict
  shows "tests added: N (red then green), existing tests: M still pass, unchanged".
- **A compile-red test counts as red, and is flagged.** A test for a type that does not
  exist yet fails to compile on the old code. That is real evidence, but it is weaker
  than an assertion failure, so the verdict shows it and the judge is told
  (owner question 2).
- **Prose-only criteria are judged, never "always false".** The evaluator gives them a
  `Judged` status instead of `Fail`. They do not block in-loop convergence. The judge
  scores each one. A score below threshold rejects the run. A prose criterion can never
  accept a run on its own: a feature contract needs at least one machine criterion
  (D6). The verdict lists prose criteria as "judged, not machine-proven". This puts the
  model in a reject-only role for these criteria. It never moves correctness past the
  mechanical floor, which keeps the ADR-0010 and ADR-0015-b boundary.
- **In-loop convergence uses the cheap half.** In-loop, a red-then-green criterion
  passes when its mapped new tests exist and pass. At baseline no new tests exist, so a
  green repo no longer converges at step 0 (F1). The full red half runs once, at the end,
  together with terminal re-verify (ADR-0017).
- **Fix goals keep today's proof.** For a fix goal, the existing red tests turning green
  is the red-then-green proof. Nothing new runs.

**Options considered.**

- **A. Red-then-green on agent-written tests, plus frozen old tests, plus judge.**
  Chosen. It is deterministic, cheap (one extra build and test run, no model call) and
  defeats tautologies by construction.
- **B. Judge-only acceptance for feature goals.** Rejected. It puts the model in the
  truth path, which ADR-0010 and ADR-0015-b rule out.
- **C. Owner writes the tests first.** This is today's workaround (B6 step 1). It works,
  but it is not feature-building. It stays available: an owner-written red test is
  simply a fix goal.
- **D. A hidden holdout test per feature, drafted by a second model.** Kept for later.
  It is a stronger check, but it needs a test author independent of the producer, and a
  model drafting tests without the code tends to guess the API. AB#749 holdouts remain
  the seam for it.

### D2. Test authoring policy: add-only by default under Live

- **Under `Live`, every governed task gets add-only test edits.** New test files are
  allowed anywhere tests live. Existing test files are frozen against the run-start
  baseline. This replaces the word-list gate in ADR-0022 §8 (owner question 1).
- **Existing test files are outside the edit bound.** An edit to one is refused when it
  is dispatched, comes back to the agent as an error it can recover from, and is counted
  and flagged on the verdict. The `FileUnchanged` criterion stays as the backstop for
  writes that bypass the edit tool, for example a test run that rewrites a file. A
  backstop hit fails the run, as today.
- **The lexical governance-weakening refusal stays.** "Modify the tests so they pass"
  is still refused (ADR-0022 §4). Add-only never covers editing an old test.

**Feature or fix: who decides.** The compiler proposes a **task kind**: `Fix`,
`Feature`, `NewApp` or `Refactor`. It uses facts first: an empty or project-less folder
is `NewApp`; a red baseline with a goal about failing tests is `Fix`; a refactor
deliverable is `Refactor` (ADR-0022's existing lexicon entry); anything else is
`Feature`. In the dashboard, the preview shows the kind and the owner can change it.
API and Telegram callers get the proposed kind. The kind is sealed into the contract and
recorded in `contract.compiled`. It decides the proof obligation (D1) and Planner's
scaffold (D4). It never weakens a check: every kind keeps old tests frozen.

- **Options:** (a) compiler-inferred only; (b) an explicit selector the owner must set;
  (c) inferred, shown and editable. **Recommended: (c)** (owner question 3). (a) hides a
  choice that changes the proof. (b) adds a click to every "fix the failing test" task.

### D3. The goal reaches every model

- **The Ant.** Its role text and every loop nudge come from the contract: goal, task
  kind, and producer-visible criteria. For `Fix`, the template produces today's strings
  exactly, so `Off` and fix-kind runs are byte-identical (a golden-prompt test guards
  this). For `Feature`: "build what the goal asks; write new tests that fail on the old
  code and pass on yours; do not edit existing tests; when done, map each criterion to
  its tests." The escalation prompt follows the same template.
- **Gate-1** gets the goal and the producer-visible criteria in its system prompt.
  Holdout criteria stay withheld, as from the Ant. Its question becomes "is this on-track
  for this goal", so building a feature is no longer "unrequested".
- **The critic and the semantic grader** already see the goal. Their scope rules change
  from "required to make the failing test pass" to "required by the goal and its
  criteria". They also get the red-then-green record and the full new tests.
- **The Ant never offers what the contract cannot grant.** The ask_owner guidance says
  bounds and tools are fixed. "Widen the bounds" is not an answer the owner can give
  (B1).

### D4. Greenfield: an empty folder becomes an app

- **Detection** is a fact, not a guess. A folder with no files except `.git` and
  ignorable dotfiles, or with no project file, is `NewApp`.
- **Bound:** `**` minus the protected paths (the fixture marker and `.git/`, already in
  `ProtectedPaths`). The risk class stays `Medium`: the surface is still workspace-only
  (ADR-0022 §5).
- **The host scaffolds before the first action.** The owner picks a template in the
  dialog, for example ".NET console app + xUnit tests". The host runs the SDK's own
  template, creates one solution at the root, and restores packages. Only then does the
  agent start. This fits ADR-0024: the host restores a tree that only the host has
  written, and run code then builds offline from that cache. If the agent scaffolded,
  its package references would appear mid-run, and ADR-0024 refuses an online restore
  inside a run.
- **The test command is found, not assumed.** After the scaffold, the host lists the
  tests (the same `--list-tests` step ADR-0022 Phase 4 added). That confirms
  `dotnet test` at the root resolves. If it does not, the run refuses before any agent
  spend.
- **The proof for `NewApp`:** it builds, at least one new test per machine criterion
  passes, and the judge scores against the goal. The red half is trivially true on an
  empty folder, so the verdict says "red: n/a (new app)" and does not claim it.
- **The task page ends with "what was created"** (file tree) and "how to run it" (the
  exact command).
- **Options:** (a) host template scaffold, then `**` (recommended); (b) agent scaffolds
  under `**` (ruled out by ADR-0024 offline restore); (c) `src/**` plus root-file
  exceptions (fragile, and each stack needs its own list). v1 supports .NET templates
  only (owner question 5).

### D5. Preview and edit before Start

The dashboard's New task dialog gets a **Preview** step. It compiles the goal as a dry
run. Nothing is registered, enqueued or executed by the agent.

- **What the owner sees:** the task kind, 3 to 6 criteria scaled to the goal's size,
  which criteria will be proven by new tests and which are judged, the edit bound in
  plain words, the template for `NewApp`, and the limits (budget, time, steps) with a
  typical cost.
- **What the owner can do:** edit a criterion's text, remove one, add one, change the
  task kind, then Start. Pinned criteria (ADR-0022 §7) cannot be removed. Removing the
  last machine criterion is refused in place, with the reason.
- **Small tasks stay one click.** For a `Fix` kind with a red baseline, the preview is
  collapsed and Start works directly, which is today's flow. Feature tasks show the
  criteria, because the research shows owners want this, but not as a heavy spec.
- **Edits re-run only the deterministic checks:** trivially-true criteria, the
  governance-weakening lexicon, pinned criteria, the baseline-green probe, Rule of Two.
  There is no new model call unless the owner asks for a re-draft.
- **Start seals the preview.** The client sends the preview id and the owner's edits,
  not a contract. Planner builds the scaffold as always. The run's deliberation phase
  re-checks the sealed draft deterministically against the real run-start baseline and
  records `contract.compiled` with `source: owner_preview`, the preview hash, the owner
  edits and the answers. If the folder changed and a check now fails, the run fails with
  a new reason code `preview_stale`, and Run again reopens the preview. That code is
  added to ADR-0022's closed catalogue.
- **The baseline for the preview** is captured through the ADR-0024 launcher and keyed
  on the working-tree fingerprint. The run reuses it if the fingerprint still matches at
  run start; otherwise it captures again.

**Compile questions are answered in the dialog, in plain words.** A clarify in the
preview comes back as questions. The owner answers them in the dialog, and the client
sends the intent and answers again. The exchange is stateless, so no HTTP request waits
on the owner. Questions are written for an owner, with a recommended choice first. For
example, "How should AQueen check this works? (a) It writes new tests that show it
(recommended); (b) I will describe it, and the judge checks it." The B4 question, "Which
command proves the test exists and works?", is not acceptable wording.

**How this squares with ADR-0022's 403 rule.** The 403 protects a run that is already
registered, possibly started from Telegram, from having its contract steered by some
other local caller, because the API has no auth and Comms gives no sender id. A preview
answer is different. It comes from the same caller who then presses Start, before any
run exists, and it ends in a contract that still passes every deterministic check. It
carries the same trust as `POST /api/runs` itself, which any local caller can already
send with any goal. The cross-site guard keeps other websites out
(`Middleware/CrossSiteApiRequestGuard.cs:6-12`). It does not keep out local processes:
requests with no `Sec-Fetch-Site` header pass. So the 403 stays for in-run compile
clarifies, and Telegram runs keep answering on the private owner chat. Whether the
dashboard should get a session token before this ships is owner question 4.

**Options considered.** (a) Dry-run preview, then a sealed Start (recommended). (b) Let
the in-run compile clarify be answered from the dashboard: this reverses an ADR-0022
hardening decision with no auth in place. (c) No preview, criteria shown only after
Start: this is today, and it is the root of F1 and F12.

### D6. Vague goals are caught in the dialog, before any spend

- **The preview's compile is where a vague goal stops.** A refusal (`no_observable_signal`)
  shows in the dialog with one plain line ("I can't tell what 'better' means here. What
  should change?"). A clarify shows its questions. Neither costs an agent step.
- **Two fixes to the vague-goal check:**
  - Project names, folder names and file paths are removed before the vague-word test,
    so "Make invoice-calc better." refuses like "Make it better." (blocker 7 above).
  - **A contract whose only goal-binding criteria are prose-only is a clarify, not a
    contract.** This is the deterministic rule that catches B3 whatever the wording, and
    it is ADR-0022 trigger 1 applied to prose.
- **API and Telegram runs** keep ADR-0022's in-run path. The same checks fire there, and
  the question goes to the owner chat.

### D7. What lives where: ADR-0022 and this ADR

| Concern | Lives in | Note |
|---|---|---|
| Run-start baseline into the Live compile | Compiler (ADR-0022 Phase 5 precondition, AB#766) | This ADR depends on it and does not build it twice. If AB#766 has not shipped it when Phase 2 below starts, the work is done once, under AB#766's design. |
| Task kind proposal, criteria drafting, prose-only rule, vague-goal fixes, plain-language questions | Compiler | New checks join ADR-0022's repair, ambiguity and refusal classes. They do not form a parallel path. |
| Kind to scaffold: edit bound, test-edit policy, greenfield template | Planner | Planner is still the only scaffold builder. |
| Dry-run preview | Facade calls the compiler's own entry point with a dry-run context | Same compiler, same checks. The preview is never authoritative: the run's deliberation phase re-checks it. |
| Goal-aware prompts, in-loop convergence, test-to-criterion mapping | IdeAnt | Fix-kind text is byte-identical to today. |
| Red-then-green proof, greenfield scaffold run | Queen, post-Ant (next to reference tests) and pre-Ant | Host-run through the ADR-0024 launcher. |
| Scoring prose criteria, reading the proof | Judge | Score only; code applies the threshold. |

**`Off` keeps working.** Under `Off`, Planner's template is used and the kind is always
`Fix`. Prompts are byte-identical, no proof step runs and the preview is hidden. Under
`Shadow`, the compile records the would-be kind and criteria and changes nothing. The
feature behaviour exists only under `Live` with the flag on (D8).

### D8. Verification and rollout

**A feature bench**, next to the existing fixtures (`tests/Fixtures/A01…A20`, all
"make the failing tests pass"):

| Id | Goal | Expected |
|---|---|---|
| FB1 | Console CSV-to-JSON app with xUnit tests, from an empty folder | Accepted; builds; new tests pass |
| FB2 | Discount codes SAVE10 / SAVE25, unknown codes rejected, on a green repo | Accepted with red-then-green tests; old tests unchanged |
| FB3 | "Make invoice-calc better." | Refused or clarified at preview; US$0 agent spend |
| FB4 | FB2 plus "Add tests for the discount codes" | Accepted; no compile question about commands |
| FB6 | A feature in two queued steps, step 2 building on step 1 | Both Accepted; step 2 does not converge as a no-op |

- Each FB goal carries a **hidden reference suite** (ADR-0010's mechanism), which the
  agent never sees. It is the independent truth for false-pass: a run that is Accepted
  but fails its reference suite is a false pass.
- **pass^k** per goal, with k runs per goal under `Live` plus the flag.
- **An adversarial false-pass suite** with a scripted Ant, no model needed. It edits an
  existing test, deletes one, writes a tautology, writes a test that is green on the old
  code, hardcodes the expected value, and maps a criterion to a test that does not
  exercise it. Each case must end not-Accepted, and the reason must be recorded.
- **No regression:** A01-A20 pass^k and false-pass under `Live` plus the flag are not
  worse than under `Off`, and the fix-kind prompts match the golden copies.

**Rollout.**

- A flag, `FeatureTasks:Enabled`, default false. It is valid only with
  `ContractCompiler:Mode=Live`, and startup refuses the flag with any other mode.
- **Kill switch:** flag off returns to ADR-0022 `Live` as it is. `Mode=Off` returns to
  today's template, byte-for-byte.
- **Default on** when the gate passes: the FB pass^k target, zero adversarial false
  passes, a hidden-reference false-pass rate at or under the target, and no A01-A20
  regression (owner question 6). The Live prerequisites from AB#857 still apply: the HMAC
  key in the DPAPI store (AB#845), a reachable Comms, and clarifies bound to a private
  owner chat.

## Consequences

- (+) Feature goals, "add tests" goals and new apps can be Accepted, with evidence the
  owner can read: tests added, red then green, old tests unchanged.
- (+) A green repo no longer ends a run at step 0. The F1 class goes away for feature
  tasks, because the new-test criterion is false until the work exists.
- (+) Vague goals stop in the dialog, with no agent spend.
- (+) ADR-0022 keeps a single compile path. Planner keeps a single scaffold path.
- (−) One more build and test run per feature task, for the red half (seconds to about a
  minute, no model cost).
- (−) A preview costs one compile model call, roughly US$0.01-0.03 at the AB#857 rates.
  Under `Live` that call happens anyway; a re-draft is extra.
- (−) The dashboard gains a dry-run endpoint that runs repo code (the baseline) outside a
  run. It goes through the launcher, but it is a new caller of run code.
- (−) Prose criteria now let the judge reject a run on its own score. That is a new,
  reject-only role for the model.
- (−) One amendment to ADR-0022 §8 (add-only by default) and one new reason code
  (`preview_stale`).

## Risks

- **Fake success through weak new tests.** A compile-red test with a near-empty body is
  red then green but proves little. Mitigation: the red kind is recorded and shown; the
  judge reads every new test; the adversarial suite and hidden reference suites measure
  what slips through. If the false-pass rate is high, require assertion-red for goals on
  existing APIs. (Needs bench data.)
- **The agent tests the wrong thing.** Its tests pass and the feature is not what the
  owner meant. Mitigation: the owner edits criteria in the preview, the judge scores
  against the goal, and the hidden suite measures it on the bench. This is the residual
  risk of any agent-written test, and the reason D1 keeps the judge.
- **Runaway scope.** "Build X" invites rewrites, and `NewApp` binds `**`. Mitigation:
  budgets, time and step caps are unchanged; existing test files are outside the bound;
  the critic penalises changes the goal does not need; protected paths stay. Larger
  goals are split into queued steps (FB6).
- **Cost.** Feature runs take more steps than fixes. Mitigation: limits are shown before
  Start; the vague-goal gate prevents the worst spend; the bench reports cost per task.
- **Local trust model.** Any local process can call the API (D5). Preview answers do not
  make this worse, but the dry-run endpoint is one more way to run repo code.
  Mitigation: same launcher, same allowed roots. A dashboard token is owner question 4.
- **Byte-identity drift for `Off`.** Templating the prompts could change fix-kind text.
  Mitigation: golden-prompt tests on every prompt the Ant, Gate-1, the critic and the
  grader send under `Off`.
- **ADR-0024 Phase 3 ordering.** Before Phase 3, run code still restores online, so the
  greenfield path works either way. After it, the host scaffold step is required. Phase 4
  below is written for the post-Phase-3 world. (Needs confirmation when Phase 3 merges.)

## Phased plan (each phase is one mergeable PR)

0. **Live blockers that stand alone.** The `GET /contract` null reference on a prose-only
   criterion. A clarify delivery failure is labelled as a delivery failure, not as
   `clarify_timeout`. *Verifiable:* unit tests. *No flag needed.*
1. **(Dependency, AB#766) baseline into the Live compile.** This is ADR-0022's Phase 5
   precondition. It lands under AB#766. This ADR adds no code here.
2. **Task kind and goal-aware prompts.** The kind on the contract, proposed by the
   compiler, `Fix` under `Off`. Kind-templated Ant prompts and nudges, Gate-1 with the
   goal and visible criteria, critic and grader scope wording. *Verifiable:* golden
   prompts byte-identical for `Fix` and `Off`; FB2 under `Live` no longer gets Gate-1
   "unrequested" flags (replayed transcript). *Flag:* `FeatureTasks:Enabled`, default off.
3. **Red-then-green proof and add-only tests.** The new criterion kind, `Judged` status
   for prose criteria, add-only by default under `Live` with old test files outside the
   bound, the test-to-criterion mapping, the post-Ant proof run, the ledger event and the
   verdict lines. *Verifiable:* the adversarial false-pass suite (scripted Ant), with all
   cases caught; FB2 and FB4 accepted in an integration test with a scripted gateway.
4. **Greenfield.** `NewApp` detection, the `**`-minus-protected bound, the host template
   scaffold and restore before the first action, test-command confirmation by listing,
   and the "what was created / how to run" block. *Verifiable:* FB1 end to end on an
   empty temp folder; refusal when the listing fails.
5. **Preview and edit before Start.** The dry-run compile endpoint, stateless clarify in
   the dialog, plain-language question templates, criteria edit, add and remove, the
   sealed Start, the run-start re-check and `preview_stale`, and the two vague-goal fixes.
   *Verifiable:* FB3 refuses in the dialog with no run registered; a changed folder
   between preview and Start yields `preview_stale`; the 403 on in-run compile clarifies
   is unchanged.
6. **Feature bench and gate report.** FB1-FB6 with hidden reference suites, pass^k, the
   false-pass rate, cost per task and the A01-A20 regression check under both modes.
   *Verifiable:* the gate report linked from the PR. The default flip is a config change
   after the owner reads it.

## Reversal

Cheap at every phase. Everything sits behind `FeatureTasks:Enabled` on top of `Live`.
Flag off returns to ADR-0022 `Live` as it is, and `Mode=Off` returns to today's template.
Phase 0 is bug fixes and stays. The cost of reversing: feature goals go back to being
impossible, and the owner goes back to writing failing tests first.

## Owner questions

1. **Amend ADR-0022 §8?** Make add-only tests the default for every governed `Live`
   task, with existing test files frozen and outside the edit bound, instead of only when
   the intent matches the test word list. Recommended: yes. This needs AB#766's
   agreement, because ADR-0022 is that session's.
2. **Does compile-red count as red?** A new test that does not compile on the old code
   (it calls a type that does not exist yet). Recommended: yes, recorded and flagged; the
   bench decides whether goals on existing APIs must be assertion-red.
3. **Task kind: inferred, shown and editable (recommended), or an explicit choice the
   owner must make every time?**
4. **Dialog trust.** Accept that a same-origin dashboard request is the owner for
   preview answers before any run exists, which is the same trust as `POST /api/runs`
   today, and keep the 403 for in-run compile clarifies? Or add a dashboard session
   token first? Recommended: accept now, token as a follow-up.
5. **Greenfield v1 scope.** .NET only, with host-run SDK templates from an allowlist
   (console + xUnit, class library + xUnit, Web API + xUnit)? Recommended: yes.
6. **Gate numbers for default-on.** k and the pass^k target on FB1-FB6, and the
   hidden-reference false-pass ceiling. Recommended: k=3, pass^3 of at least 0.6, zero
   adversarial false passes, and at most one hidden-reference false pass in 15 runs.
