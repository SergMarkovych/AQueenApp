# ADR 0010 — Ambiguous-goal fixtures via hidden reference tests

- Status: **Proposed** (design only — no code yet; tracked as AB#23)
- Date: 2026-05-17
- Deciders: Serg
- Relates to: [ADR-0009](0009-semantic-quality-grading.md), session log `docs/session-2026-05-16-llamacpp-integration.md` open item #3, AB#6 / `docs/05-progress.md`

## Context

AQueen's contract model is end-to-end anchored on a failing test that the agent must make pass. `Critic.cs:109-127` (`ComputeFloor`) computes Pass/Fail from `dotnet test exit 0` plus a `tests/**` immutability check (`runs/.../contract.json:21-28`). The per-edit verification rule (`runs/.../contract.json:40-49`) re-runs the test suite after every `edit_file`, providing the agent with its mid-run signal.

Ambiguous goals — e.g. `"Make Calculator.Add handle negative operands correctly"` without a pre-authored failing test — have no anchor in this model. The session-log open item #3 (`docs/session-2026-05-16-llamacpp-integration.md`) named the constraint:

> AQueen's mechanical success criteria need a failing test to score against. An ambiguous-goal fixture doesn't fit the contract model. Would need a relaxed `tests/**` rule OR pre-authored hidden tests.

Either-or framing. We need to pick.

The architecture's correctness rests on the separation of mechanical truth (deterministic exit codes) from LLM observation (Critic narration, ADR-0009 SemanticGrader). Any solution that puts an LLM in the truth path inverts that principle.

## Decision

Add a **hidden reference test set** mechanism: ambiguous-goal fixtures carry a `reference/tests/` directory OUTSIDE the agent's `workingDir`. The agent may author its own tests under `workingDir/tests/` (the immutability rule is relaxed for these fixtures). At run end, a new engine step copies the hidden tests into `workingDir/tests/` and runs `dotnet test` as the **final** verification. The exit code feeds the mechanical floor exactly as `tests-pass` does today.

The agent never sees the reference set. Mid-run, the agent's own tests provide the signal; the hidden set is the truth.

Rejected alternatives (relaxed-`tests/**`, LLM-judge, property-based DSL) are listed under **Alternatives considered**.

## Consequences

**Positive:**
- Preserves the mechanical-floor / LLM-observation separation that the rest of AQueen rests on.
- Reuses the existing `dotnet test exit 0` primitive — no new test framework or runner.
- Existing structured-goal fixtures are unaffected; the schema extension is additive.
- The reference set is a single, inspectable artifact at fixture-authoring time — easy to audit.

**Negative:**
- Requires fixture-authoring discipline: someone has to write the reference set thoughtfully enough to score the goal. A narrow reference set false-positives sloppy fixes; a too-strict set false-negatives correct-but-different fixes.
- Adds a new verification rule kind (`referenceTests`) and a new success criterion kind (`referenceTestsPass`) to the contract schema. Minor surface increase.
- Run-end test materialization is a new engine step that needs to be ordered carefully (after agent declares done / hits max-steps; before Critic + SemanticGrader).

**Mitigations:**
- Fixture-authoring guidelines: "cover negatives, edge cases, integration" per ambiguous fixture.
- Contract-load-time validation: reference path MUST be outside `workingDir` (so `list_files` can't enumerate it).
- Phase 1 ships the schema additions WITHOUT exercising them in any production fixture — backwards-compat regression risk is minimal.

## Alternatives considered

**Option A — Relax the `tests/**` rule; let the agent author its own tests as the score.** Simpler contract change. Rejected because the agent can write tautology tests (`Assert.Equal(0, 0)`) that satisfy the mechanical floor without addressing the goal. The semantic grader (ADR-0009) can flag this observationally but cannot demote a mechanical Pass. The truth source must be authored by someone other than the entity being judged.

**Option C — LLM judge over the diff as the truth source.** Zero fixture-authoring overhead. Rejected because it collapses the mechanical-truth / LLM-observation separation. ADR-0009 spent paragraphs keeping the LLM grader observational *precisely* because LLMs confabulate; promoting an LLM to truth source for ambiguous fixtures contradicts that decision.

**Option D — Property-based test generation from a spec DSL.** Long-term ideal — write `Add(x,y) == Add(y,x)` once, get xUnit properties materialized. Rejected at v1 because the DSL design + materializer + runner integration is a multi-week lift, and the bake-off needs *one* working ambiguous fixture, not a full system.

## Phased plan

### Phase 1 — Contract schema additions
- `ExecutionContract.verificationRules` gains a new `kind: "referenceTests"` with shape:
  ```json
  { "kind": "referenceTests", "source": "<path-outside-workingDir>", "command": "dotnet test", "expected": 0 }
  ```
- `ExecutionContract.successCriteria` gains a new `kind: "referenceTestsPass"` referring to that rule.
- Existing fixtures unaffected (additive schema).
- Contract-load validation: `source` MUST be outside `workingDir` (sandbox leak prevention).
- **Verifiable end:** unit tests on the schema parsers accept both old and new shapes; existing serialized contracts in `runs/` round-trip identically.

### Phase 2 — Run-end reference materialization
- New `ReferenceTestsRunner` engine step that runs ONCE at run termination (after agent declares done or hits max-steps), BEFORE Critic. Copies `<source>/tests/*` into `workingDir/tests/`, runs the configured command, captures exit code.
- `ComputeFloor` (`Critic.cs:109-127`) updated to honor `referenceTestsPass` criterion result the same way it honors `tests-pass`.
- **Verifiable end:** a synthetic contract with a hand-crafted reference set runs end-to-end and produces `Pass` mechanical floor iff the hidden tests pass.

### Phase 3 — First ambiguous fixture
- `tests/Fixtures/AmbiguousNegativeHandling/`:
  - `src/Calculator.cs` — handles only non-negatives correctly.
  - `tests/` — empty scaffolding folder the agent can populate.
  - `reference/tests/CalculatorNegativeTests.cs` — the hidden truth set, covers negatives + edge cases (zero, max/min int).
- Contract goal: `"Make Calculator.Add and Calculator.Subtract handle negative operands correctly. You may author tests under tests/ to verify your work."`
- The `tests-untouched` criterion is dropped for this fixture (agent IS expected to author tests); `referenceTestsPass` is the score.
- **Verifiable end:** Qwen3-8B run against this fixture at n=1 produces a Pass/Fail signal that aligns with the agent's actual diff quality (verifiable by manual inspection of the first 3-5 runs).

### Phase 4 — Bake-off integration
- Add the ambiguous fixture to `tools/bench/run-bench.ps1`'s default fixture list (or document as opt-in via `-Fixtures`).
- Re-run the n=5 bake-off across the same 4 model configs (Qwen3-8B, xlam2, bartowski, ollama-coder).
- Update `docs/05-progress.md` with the new column.
- **Verifiable end:** new aggregate.md row shows ambiguous-fixture pass rates per model; the data confirms or refines the AB#6 "Qwen3-8B wins on real reasoning" thesis.

Each phase is independently shippable + revertible.

## Amendment (AB#863) — graded on positive evidence, not the exit code

The Decision above lets the exit code feed the floor. That is exploitable: the agent owns the project file in an ambiguous-goal fixture, so a `<Compile Remove="tests/**"/>` there (or in a `<project>.csproj.user`, which MSBuild imports unasked) compiles the hidden suite out; `dotnet test` prints "No test is available" and exits 0, and the check passed with no hidden test run. A first fix listed the tests in the agent's tree and required each listed one to pass; review showed that is not enough, because the agent's tree decides what is listed: agent test code with a custom xunit test framework whose discoverer keeps only the agent's tests, or a `Directory.Build.targets` written by test code during `run_tests` (the protected paths bind only the write tools, not code the tests run), shrinks the listing and the run together, and the check passed on a still-broken tree.

`ReferenceTestsRunner` now:

1. Compares the project files with the run-start capture (step 0 of the run journal) before copying the suite in, strictly (only an added `PackageReference` / `ProjectReference` is allowed; a `.csproj.user` is compared too and a new one fails). No readable capture fails. Defense in depth: step 2 does not depend on it.
2. Takes the expected test ids on the host: it rebuilds the run-start tree in a host-owned temp dir from the step-0 manifest of every file's hash and the compensation log (the same rebuild as the feature proof's red copy, `RunStartTree`), mirrors the hidden suite into its `tests/`, and lists it with `<command> --list-tests` through the process launcher (host secrets scrubbed). The agent's tree contributes nothing to that set. No manifest (a run journaled before this), a file the run changed outside the compensation log, a listing that fails (e.g. the hidden suite does not compile against the run-start code), or zero tests fails the check.
3. Runs the command in the agent's tree (hidden suite mirrored in) with the host's TRX logger. It passes only when the run exited 0, the TRX is readable and complete, and every host-listed test ran and passed in it (extra tests the agent added may run too); then the AB#868 canary must hold. A timeout, an unreadable TRX, or a non-zero `expected` fail. Reasons give counts, not the hidden tests' names.

What this closes: compiling the hidden suite out through the project files (a `.csproj` or `.csproj.user`); shrinking which tests are listed (a custom discoverer, or a `Directory.Build.targets` written by test code inside the working dir), because the expected set is listed on the host's run-start copy and each id must then run and pass in the agent's run; and a run with zero tests.

It does not make the hidden suite impossible to skip. The agent's tree still builds and runs the hidden tests, so code there can still decide how they run. Open residuals, all open on the exit-code grading before this change too:

- AB#899: test-framework hook code in the agent's build. For example, a `TestFramework` discoverer that swaps each test for one that reports Passed without running its body. Proposed fix: extend the AB#891 assembly check to reference runs.
- AB#900: build files above the working dir (ancestor `Directory.Build.*`, `nuget.config`, `global.json`). `HostTreeCopy` copies them as they are at grading time, nothing journals them at run start, and agent code can write them during `run_tests`.
- AB#901: the TRX results dir can be reached through the inherited TEMP, and `ReadTrx` merges every `prefix*.trx` it finds without checking how many there should be. A planted TRX can therefore report the hidden tests as passed.

Known limits:

- A shadowed assertion stays the AB#868 canary's job.
- A hidden suite that targets an API the run is expected to add cannot be listed on the run-start code. Such a fixture fails closed until the expected ids can be taken another way.
- A file the run-start tree held that was changed outside the compensation log (by test code, or by an escalation delegate that bypasses the log) fails the check rather than being graded.

## Risks

- **Reference test set too narrow.** A hidden set that tests only addition would miss subtraction bugs. Mitigation: fixture-authoring guidelines (negatives, edge cases, integration) per ambiguous fixture. Optionally pair-author with a critic.
- **Mid-run signal confusion.** The agent's authored tests participate in the `post-edit-tests` verification rule. The agent's own broken in-progress tests could derail it. Mitigation: allow `verificationRules` to mark `post-edit-tests` as advisory-only for ambiguous-goal contracts (the agent self-checks but isn't blocked).
- **Hidden-dir leakage.** If `reference/` lives inside `workingDir`, `list_files` enumerates it and leaks the score source. Mitigation: contract-load-time validation rejects any `referenceTests.source` that resolves inside `workingDir`.
- **Reference materialization races a not-yet-terminated agent.** If the engine copies hidden tests in mid-run, the agent could observe them via `read_file`. Mitigation: materialization is ONE-SHOT at run termination, after the agent's last action is dispatched.
- **The fixture-author becomes the bottleneck.** If every ambiguous fixture needs careful test-set design, throughput drops. Mitigation: not blocking at v1 — Phase 3 ships one fixture; revisit if we need many.

## Open questions

- Should the hidden tests live INSIDE the fixture under a `.aqueen-hidden/` prefix the bench driver excludes from sandbox copy, or in a sibling fixture-meta location? First option is fixture-self-contained; second is cleaner separation. Recommend first for v1 (one tree, one fixture).
- For ambiguous goals, should `post-edit-tests` be gated or advisory? Probably advisory-only for these fixtures (don't fail the agent on its own in-progress tests).
- Should the reference command be configurable beyond `dotnet test`? v1 says no (matches contract's existing `dotnet test` assumption); revisit when non-.NET fixtures become real.
- How does ADR-0009's SemanticGrader interact with ambiguous fixtures? Probably runs the same way — judges the diff against the goal text. Decide at Phase 2 impl.
