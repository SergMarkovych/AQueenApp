# Execution Truth — Contract and Ledger Schemas

> What an ExecutionContract is, what an ExecutionLedgerEntry contains, where they live, what is allowed to change after a contract is sealed.

Sources:
- [docs/03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) §10 (Execution Contract), §12 (Execution Ledger), §16 (Failure Handling)
- [docs/04-v0-plan.md](04-v0-plan.md) §8 (defaults)
- [docs/adr/0001..0004](adr/)

Status: **draft**, Phase 1 — with post-v1 addenda. The §3 contract and §4 ledger
schemas below are the v1 canon; fields added since (spine + memory arc) are recorded
in the **§3.10** and **§4.3** addenda rather than rewritten inline. Verify against the
`AQueen.Types.*` records, which are the source of truth.

---

## 1. Purpose

The Runtime Adaptive Execution Layer spec defines an Execution Contract and Execution Ledger as concepts. This document defines them as **concrete typed schemas** that Phase 2 code translates directly into `AQueen.Core` records. The spec is canon; this document is the binding layer between canon and code.

## 2. Identifiers

Every persistent record in AQueen carries:

| Field      | Type   | Lifecycle |
|------------|--------|---|
| `runId`    | ULID   | One per top-level invocation. Becomes the `runs/<runId>/` folder name. |
| `taskId`   | ULID   | A Planner output. v1 has exactly one task per run; still gets a distinct ID for future multi-task TaskGraphs. |
| `contractId` | ULID | One per ExecutionContract. New on every replan; never reused. |
| `entryId`  | ULID   | One per ExecutionLedgerEntry. |
| `actorId`  | string | Stable component name: `queen`, `planner`, `ide-ant`, `critic`, `healer`, `model-gateway`. |

ULIDs are chosen over UUIDv4 because they sort lexicographically by creation time — diff-friendly in JSONL ledgers and log output.

## 3. ExecutionContract — schema

Pseudocode is language-neutral; Phase 2 maps it 1:1 to C# records.

```
ExecutionContract {
  // Identity
  contractId        : Ulid
  runId             : Ulid
  taskId            : Ulid
  parentContractId? : Ulid     // set when this contract supersedes another after replan

  // Goal
  goal              : string
  environment       : EnvironmentSpec

  // Success and failure
  successCriteria   : SuccessCriterion[]
  failureConditions : FailureCondition[]
  verificationRules : VerificationRule[]

  // Action surface
  allowedActions    : ActionDescriptor[]
  forbiddenActions  : ForbiddenAction[]    // explicit deny patterns
  observationSchema : object               // JSON schema for what observe() returns

  // Bounds
  maxSteps          : int
  timeout           : Duration             // ISO-8601, e.g. "PT5M"
  tokenBudget       : int                  // total input+output tokens across the run
  costBudget        : Money                // USD decimal, cents precision

  // Policy refs
  autonomyLevel     : AutonomyLevel
  runtimePolicyRef  : string               // resolves to a policy doc id
  tracePolicyRef    : string
  modelProfileRef   : string               // e.g., "claude-sonnet-4-6"

  // Lifecycle
  createdAt         : Instant
  sealedAt          : Instant              // when contract becomes immutable
  expiresAt         : Instant              // createdAt + timeout
}
```

### 3.1 EnvironmentSpec (v1)

```
EnvironmentSpec {
  kind         : "ide"           // only "ide" at v1; "browser" added when Browser Ant ships
  workingDir   : string          // path relative to repo root
  testCommand  : string          // e.g., "dotnet test"
}
```

### 3.2 SuccessCriterion and CheckSpec

```
SuccessCriterion {
  id          : string           // stable identifier, surfaces in ledger.verificationResult
  description : string
  check       : CheckSpec?       // null only when proseOnly
  holdout     : bool             // default false; withheld from the producer (AB#749)
  proseOnly   : bool             // default false, omitted when false; no machine check (ADR-0022)
}

CheckSpec (discriminated union, v1 cases only):
  | { kind: "exitCode",      command: string, expected: int, requireBaselineTests?: bool }
  | { kind: "fileUnchanged", glob:    string }
```

A `proseOnly` criterion has no machine check. `GET /api/runs/{id}/contract` reports its `checkKind` as `judged` (AB#859 / AB#866).

`requireBaselineTests` (AB#861, set on the Planner's default `tests-pass`): the command's run must write a TRX in which at least one test ran and every test `<command> --list-tests` named at run start ran and passed. A listed test that a TRX run of the command at run start skipped (`NotExecuted`) may stay skipped, and one that run did not execute at all is not required; a test that ran at start and is skipped now fails. No `.csproj` / `.fsproj` / `.vbproj` may gain a `Compile Remove` / `Update` / `Exclude`, an `Import`, a change to `IsTestProject` / `EnableDefaultCompileItems` / `EnableDefaultItems` / `DefaultItemExcludes` / `DefaultExcludesInProjectFolder` / `DefaultLanguageSourceExtension` / `RunSettingsFilePath` / any `VSTest*` property, a different `Sdk`, or lose a test framework `PackageReference`; nor (AB#869) may any project change a `Restore*` property (`RestoreAdditionalProjectSources`, `RestorePackagesPath`, ...), or a test project (by its project file, the canary's definition below: `IsTestProject`, the MSTest SDK or a test host package) gain or change a `Reference` item, with or without `HintPath`. A shape journaled before AB#869 has no record of either, so every `Reference` a test project then has, and every `Restore*` property, counts as added: it fails closed. The listing, the run-start TRX run and the project shapes are journaled at step 0, so a resume grades against the pre-edit suite. If the listing fails, the check falls back to "at least one test ran and passed" (the journal keeps the reason), and a project file may then only gain a `PackageReference` / `ProjectReference`. The build and test configuration files (`*.props`, `*.targets`, `*.sln`, `*.slnx`, `*.slnf`, `*.runsettings`, `*.user`, `global.json`, `nuget.config`, `Directory.Build.rsp`) are protected paths at any depth; after an escalation delegate's run, every file it added or changed under `bin/` or `obj/` is deleted, because MSBuild imports `obj/<project>.*.targets` and a no-op restore keeps a planted one.

Assertion canary (AB#868): once a `requireBaselineTests` check has otherwise passed, and once a `ReferenceTestsCheck` command exits as expected, the host copies the working tree (without `bin/` / `obj/`, with the ancestor `Directory.*.props` / `.targets`, `Directory.Packages.props`, `nuget.config` and `global.json` at the matching depth, and empty `Directory.Build.*` / `Directory.Packages.props` / `Directory.Solution.*` and a neutral `global.json` at the copy's root so the upward search never reaches the host's temp dir) to a host-owned temp dir. NuGet merges every `nuget.config` up to the drive root, which no file at the copy's root can stop, so (AB#869) every restore of a host copy, explicit or inside a build or test (the canary's run, and the AB#891 builds of the canary, old-suite and run-start copies and the old-suite run), is given `-p:RestoreConfigFile=` with a config the host writes into the copy's own temp dir: the user-level configs (`%APPDATA%\NuGet\NuGet.Config` and the `config\*.config` beside it) and the copied chain's `nuget.config` files from the copy's root down to its working dir, merged as NuGet merges them (a `<clear />` drops what farther files set, a closer item replaces one with the same key, a relative path is read against its own file). Named a config file, NuGet reads no other, so a `nuget.config` above the copy, the machine-wide configs and any below the working dir are not read; a config that cannot be read fails the criterion closed. The feature proof's copies (AB#875) build through their own listing command and do not get it yet. A test project is one with `IsTestProject`, the MSTest SDK or a test host package (`Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio`, `xunit.v3`, `MSTest`, `MSTest.TestAdapter`, `NUnit3TestAdapter`); its packages are read from the project file and, when they may come from an import, from `dotnet msbuild -getItem` on the copy, run through the launcher; a C# project whose evaluation fails fails the criterion. A test project with no xunit / MSTest / NUnit package, or not in C#, fails the criterion (`test assertions cannot be verified`); a tree with no test project skips the canary with the reason kept. The host adds its own tests to each test project of the copy and runs the command filtered to them by exact name. It holds only if: (a) in each namespace and using context a test file declares, a test written as the tests are (unqualified test attribute, unqualified `Assert`) fails, and a binding probe there reports that the framework's floor names (`Assert`, its other assertion types and test attributes) and every assertion type the tests call (e.g. NUnit `ClassicAssert` / `Has` / `Does` / `Throws`) resolve to the framework's assembly (name and public key token), and that every other attribute the tests apply (e.g. `[DataTestMethod]`), unless a frozen file declares it, resolves to an assembly not built from the tree. AB#869: .NET does not verify strong-name signatures, so an assembly delay-signed with the framework's public key (referenced by `Reference` / `HintPath`, the package's own assets excluded) carries its name and key token; the probe therefore also reports the file each type's assembly was loaded from, and a framework assembly must be byte for byte a runtime file of a package the test project restored, read from the copy's `project.assets.json` (its evaluated `ProjectAssetsFile`, else `obj/` beside the project): a runtime asset of a package library in any target, under the first `packageFolders` entry at `<id lowercased>/<version lowercased>/`. Otherwise (a) fails with `... resolves to Xunit.Assert in xunit.assert, but the file it was loaded from (bin/.../xunit.assert.dll) is not the file of a package the test project restored`; a packages folder inside the copy or the working dir (files the run could have written), or an assets file that cannot be read, fails it closed too; (b) the framework's `Assert` fully qualified fails; (c) a test that only throws fails. AB#885: an add-only contract freezes its existing tests by the run-start snapshot, not a glob, so in (a) a test attribute built from the tree may instead resolve, under its own name, to a top-level, non-generic, non-partial type that only snapshot files still byte-identical in the copy declare (each in that one namespace, compiled into the assembly the name resolved to); a file the run created or changed is never trusted, and without the snapshot nothing is (the reason then names the changed file, or the missing snapshot). The suite's own `Assert` (or other framework floor name) is never trusted there, even unchanged, since the names it calls can bind to a type a new file declares; the criterion fails with `this project defines its own Assert, which feature tasks can't verify yet` when the run has no assembly check. AB#891: with it (every add-only run the host wires), a type built from the tree that only unchanged run-start files declare, the suite's own `Assert` included, is trusted only when the canary copy's build binds it exactly as the run-start build did: every type and member its base types, interfaces, attributes, fields and method bodies resolve to (assembly, full type name, signature), followed into the code of the tree it calls with the hash of each document that code is in. A difference fails (a) naming the binding that changed (`what it calls is bound differently from the start of the task: now ..., at the start ...`). The same build must also hold no test setup code outside the test roots that the run-start build lacked (next paragraph); otherwise that reason leads the verdict. Otherwise the criterion fails with `test assertions are neutralized: ...` naming which, the type and the file that declares it, and the reason is kept on the criterion result (`reason`, shown under the failed check). The verdict, with notes for the reviewer (a non-test file that declares a type named `Assert` / `Fact` / `Theory` / `TestMethod` / `TestClass` / `Test` / `TestCase` / `Collection`, a global using alias of one, or a type in a test namespace), is journaled per step as `assertion-canary <command>`. Cost: an MSBuild evaluation per project whose packages may be imported, then one more restore, build and filtered run of the copy per graded command; the real tree is only read.

Test setup code on the built assembly (AB#891): an add-only run builds a host copy of its run-start tree once at step 0 (`dotnet build` with the test command's project or solution, given positionally or with `--project` / `--solution`, and its `-c` / `-f` / `-r` / `--arch` / `--os` / `-p:` options, followed by `-p:ContinuousIntegrationBuild=false -p:DeterministicSourcePaths=false -p:PathMap=` so a CI build's or the repo's own path mapping cannot move the PDB's documents out of the tree (AB#895); any other option fails the check closed) and journals what that build holds as `assembly-hooks-start <command>`; a resume replays it, and a run that started without it fails closed. At grading the canary's copy (the end state; the canary's own test folder left out) and the AB#874 old-suite copy (without the run's new test files) are each built the same way and read before any of their code runs; only then is the command run on them with `--no-build`, and every test assembly it names must be one that was read: `Test run for <path>.dll (` in the default mode, and, when the repo's global.json sets `test.runner` to the testing platform (AB#895), `Running tests from <path>.dll (` and the result line that starts with the assembly's full path (an app that exits early writes only that one). They are read with System.Reflection.Metadata and their portable PDBs (beside the assembly or embedded): no assembly is loaded and nothing from the tree runs. The assemblies read are the `project` libraries of each `.deps.json` the build wrote; a type they reference is resolved among the assemblies beside it, so a hook through a package type counts. A type defined in a document outside the test roots, or in none, and each assembly- or module-level attribute, fails the check when its base types, interfaces, the attributes on it or its members, or a member it explicitly overrides resolve to a test-framework assembly (`xunit*`, `nunit.framework*`, `Microsoft.VisualStudio.TestPlatform.TestFramework*`, `MSTest.*`, `Microsoft.Testing.*`) and the run-start build had no definition with the same full name and document hashes (no attribute with the same constructor and value). The criterion then fails with `'<file>' defines <type>, which hooks into the test framework (<what it reaches>) outside the test folders; ...`. No build output, no readable portable PDB, an unreadable assembly or a run-start build that failed fail it with `test setup code outside the test folders cannot be ruled out: ...`. A `[ModuleInitializer]` that names no test framework type is not a hook. A build output listing no assembly built from the tree fails closed. Since the PDB's documents and hashes are the evidence, a `#line` (other than `default` / `hidden`), `#line (...) - (...)` or `#pragma checksum` directive a run adds to any C# file or (AB#895) `.razor` / `.cshtml` source (test roots included) is refused at dispatch (`source-map`, handed back to the agent like the other feature-test refusals) and fails the existing-tests check against the step-0 snapshot, which records each such file's directives; one a file had at run start stays allowed. The C# of a Razor source's code blocks reaches the generated sources, where a directive may also follow a markup-to-code transition in the middle of a line, so in a Razor source one counts wherever it stands. The syntax-tree count (AB#889) still guards every write at dispatch, and a src file with hooks at run start stays frozen. Flag-off and fix-bug runs never build or journal it.

Tree generation (AB#881): an `exitCode` command's run, its project-file check and its assertion canary are reused only within one tree generation. The generation advances on every action except `read_file` and `list_files`: `run_tests` runs the repo's test code, which can write the tree. A run graded at a later generation than the one its journal step was keyed at (after `run_tests`) is journaled as `criterion-run <command> @tree<generation>` (and `assertion-canary <command> @tree<generation>`), so it runs again live and a resume replays it. A criterion graded from the loop's last test exit code (a plain `dotnet test` check) uses it only at the generation it was recorded at; after `run_tests`, or an action no verify followed, it is unknown and the check fails until the next verify (the terminal re-verify still runs the real test command once the loop stops). Known residual: the verify and the criterion runs execute the repo's test code too but do not advance the generation (advancing on them would never let grading settle), so a test that rewrites the tree while it runs can pass a plain `exitCode` check on a tree it then changed. Contracts with `requireBaselineTests` (the Planner's default) grade their own post-verify run; the real fix is running test code where it cannot write the tree (ADR-0024 Phase 3).

Other `CheckSpec` kinds (`fileExists`, `regexMatch`, `httpStatus`, ...) are deliberately **not defined at v1**. They're added when a real demo needs them. The schema's discriminator-on-`kind` keeps the union safely extensible.

### 3.3 FailureCondition

```
FailureCondition {
  id          : string
  description : string
  trigger     : CheckSpec        // same union; failure triggers when check matches
}
```

### 3.4 VerificationRule

```
VerificationRule {
  id          : string
  appliesTo   : ActionKind       // which action(s) this rule verifies post-act
  check       : CheckSpec
}
```

### 3.5 ActionDescriptor (v1)

`ActionKind` at v1: `read_file`, `edit_file`, `run_tests`. Post-v1 kinds: `list_files`, `replace_in_file`, `ask_owner`, and `create_file` (AB#867: `{ path, content }`, new files only; the diff reports it as `Added`).

```
ActionDescriptor {
  kind        : ActionKind
  schema      : object           // JSON Schema for action input
  bounded     : BoundSpec[]      // path globs, command allowlists
}

BoundSpec (v1 cases only):
  | { kind: "pathGlob", pattern: string }
  | { kind: "command",  command: string }
```

### 3.6 ForbiddenAction

```
ForbiddenAction {
  rule    : string               // human-readable, e.g. "edit_file under tests/**"
  pattern : object               // structured matcher, enforced by the Ant before act()
}
```

### 3.7 AutonomyLevel

```
enum AutonomyLevel { Bounded }
```

v1 supports **only `Bounded`**. `Supervised` and `Free` are reserved for later phases (they require a checkpoint UI and a non-trivial policy doc respectively).

### 3.8 Money

Decimal-as-string to avoid floating-point drift across language boundaries:

```
Money { currency: "USD", amount: "0.0042" }
```

### 3.9 Invariants

Once `sealedAt` is set:

1. **No field may be modified by an Execution Ant.** Mutating a sealed contract is a spec violation (see [03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) §15) and a Critic-blocking offense.
2. A replan produces a **new** ExecutionContract with `parentContractId` set. Never a mutation.
3. `tokenBudget` and `costBudget` reduce monotonically over the run; the run MUST stop and escalate before exceeding either.
4. `expiresAt = createdAt + timeout` is checked by the Ant's loop; a tick past `expiresAt` is a `timeoutExceeded` stop condition.

### 3.10 Post-v1 addendum — spec-declarative contract fields (AB#559)

Shipped fields on `ExecutionContract` not in the v1 pseudocode above (see
`AQueenTypes/Types/Contracts/ExecutionContract.cs`). Added to align the contract
with the AQueen Architecture Spec v1.0 Task Contract:

```
RiskClass              : RiskClass          // default Low; drives gating/checkpoint policy
EvidenceRequired       : bool               // default false; run must produce checkable evidence
SchemaVersion          : string             // default "1.0"; pinned per run for replay
RepetitionsK           : int                // default 4; k for pass^k reliability
CheckpointPolicy?      : CheckpointPolicy    // consequence-of-loss checkpoint scoping
HumanGatePolicy?       : HumanGatePolicy     // when a human approval gate applies
IdempotencyRequiredFor : ActionKind[]?       // action kinds requiring an idempotency key
Domain?                : object              // domain-pack routing (ADR-0011)
```

## 4. ExecutionLedgerEntry — schema

```
ExecutionLedgerEntry {
  // Identity + linkage
  entryId            : Ulid
  runId              : Ulid
  taskId             : Ulid
  contractId         : Ulid
  stepNumber         : int        // 1-indexed; bounded by contract.maxSteps
  actorId            : string

  // Loop state
  observedState      : Observation
  interpretation     : Interpretation
  chosenAction       : Action
  rejectedActions    : RejectedAction[]
  expectedResult     : Expectation
  actualResult       : ActionResult
  verificationResult : Verification
  confidence         : decimal    // [0, 1], LLM-reported

  // Cost
  usage              : ModelUsage

  // Timing
  startedAt          : Instant
  finishedAt         : Instant
}
```

### 4.1 Inner records

```
Observation     { schemaRef: string, payload: object }
Interpretation  { summary: string, hypotheses: string[] }
Action          { kind: ActionKind, input: object }     // input must validate against ActionDescriptor.schema
RejectedAction  { kind: ActionKind, input: object, reason: string }
Expectation     { description: string, predicted: object }
ActionResult    { status: "ok" | "error", output: object, error?: string, durationMs: int }
Verification    { status: "pass" | "fail" | "partial", details: string, criteriaResults: CriterionResult[] }
CriterionResult { criterionId: string, status: "pass" | "fail", reason?: string }   // reason (AB#868): why a failed criterion failed, when the grader says; omitted otherwise; at most 2,000 characters, a longer one ends with "…(truncated)"
ModelUsage      { inputTokens: int, outputTokens: int, cacheReadTokens: int, cacheCreationTokens: int, cost: Money }
```

### 4.2 Ledger invariants

- An entry is **append-only**. Once written, never edited.
- `stepNumber` is strictly increasing within a run.
- `chosenAction.kind` MUST appear in the contract's `allowedActions` and MUST NOT match any `forbiddenActions`.
- `actualResult.durationMs == finishedAt - startedAt` for action execution.
- An entry whose `verificationResult.status == "fail"` does not end the run by itself — the loop may continue if `maxSteps` and budgets allow. A FailureHandling record (see §6) is what ends a run unsuccessfully.

### 4.3 Post-v1 addendum — inline gate verdict + tamper-evidence (AB#560)

Shipped on `ExecutionLedgerEntry` (see `AQueenTypes/Types/Ledger/ExecutionLedgerEntry.cs`):

- `Gate1Verdict?` : a per-step inline gate verdict (`GateVerdict` = verdict + reason),
  written when the in-loop Gate-1 critic runs. Optional; absent on ungated steps.
- **Content-hash tamper-evidence.** Ledger entries are content-hashed so the
  append-only stream is tamper-evident (the analysis's "flight recorder" property).
  This is the ledger-side complement to the memory layer's `MemoryEvent` provenance.

## 5. Storage layout

A run produces a folder:

```
runs/<runId>/
  contract.json        ExecutionContract sealed at run start (immutable)
  ledger.jsonl         one entry per loop iteration, append-only
  outcome.json         machine-readable summary, written at run end
  outcome.json.sig     HMAC-SHA256 of outcome.json under the ledger key (AB#832)
  outcome.md           human-readable summary, generated from outcome.json
  ship.jsonl           owner Keep / Discard events (ship.keep_started, ship.kept, ship.discard_started, ship.discarded, ...), written after the run by the Ship facade (ADR-0025)
  artifacts/           captured files (test logs, snapshots of edited files)
```

### 5.1 JSONL discipline

- One writer (the Execution Ant) opens `ledger.jsonl` for the run.
- `ship.jsonl` is written only by the Ship facade, after the run ended, under the folder's gate. Its HMAC chain starts at the ledger's last entry and uses the ledger key, and it is verified on every read. Ship events never go into `ledger.jsonl`, because the sealed acceptance is checked against the ledger's current head.
- Each entry is fully serialized to a buffer first, then a single `WriteLine` + `Flush`.
- A crash mid-write leaves a partial last line. Readers MUST tolerate this and skip the last line if it does not parse.
- Encoding: UTF-8, no BOM, LF line endings.

### 5.2 Why JSONL and not SQLite

v1 produces few ledgers and reads them sequentially. JSONL is trivially diffable, version-controllable for fixture runs, and append-only without a library. SQLite or DuckDB are upgrade options when multi-run analytics start to matter (Phase 5+).

## 6. FailureHandling

Direct translation of [03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) §16:

```
FailureHandling {
  stopCondition          : StopCondition
  capturedObservedState  : Observation
  lastActions            : Action[]              // last 5 actions, most-recent last
  verificationFailure?   : Verification          // present iff stopCondition == "verificationFailed"
  environmentSnapshotRef : string                // path under runs/<runId>/artifacts/
  ledgerRefs             : Ulid[]                // entryIds of relevant entries
  escalationTarget       : "queen" | "human"
  healerCandidate        : bool                  // true iff Healer should review
}

enum StopCondition {
  verificationFailed,
  contractViolated,
  maxStepsExceeded,
  timeoutExceeded,
  tokenBudgetExceeded,
  costBudgetExceeded,
  modelError
}
```

A FailureHandling record is appended as the **final ledger entry** for an unsuccessful run. It is wrapped in a regular `ExecutionLedgerEntry` shape with `actorId="ide-ant"`, `actualResult.status="error"`, and the FailureHandling payload inside `actualResult.output` under key `"failureHandling"`. This keeps the ledger a homogeneous stream of `ExecutionLedgerEntry` objects.

## 7. Outcome — schema

```
Outcome {
  runId           : Ulid
  contractId      : Ulid
  taskId          : Ulid
  result          : "success" | "failure" | "stopped"
  totalSteps      : int
  totalDurationMs : int
  totalUsage      : ModelUsage
  successCriteria : CriterionResult[]
  criticVerdict   : "pass" | "concerns" | "fail"
  criticNotes     : string
  failureHandling?: FailureHandling
}
```

`outcome.json` is the canonical form. `outcome.md` is a deterministic rendering of `outcome.json` for human reading; it MUST be regeneratable from the JSON alone (no hand-editing).

`outcome.json.sig` (AB#832) is the lowercase-hex HMAC-SHA256, under the ledger key `AQUEEN_LEDGER_HMAC_KEY`, of `aqueen-outcome-v1\n<runId>\n` followed by the exact bytes of `outcome.json`. It is written after `outcome.json`, so a kill between the two leaves an outcome that does not verify. Startup reconciliation completes a crashed run from `outcome.json` only when the signature verifies, and a recalled memory claim resolves only against a verifying outcome. `GET /api/runs/{id}` still serves an outcome that does not verify (for example one written before AB#832) and reports `outcomeVerified: false`. Without the key, outcomes are not written, the same fail-closed rule as the ledger.

`lane?`, `resolvedLane?`, `effectiveRiskClass?` and `riskFloorRules?` (ADR-0023 Phase 1) record the risk-tiered lane on every governed outcome. `resolvedLane` (`Full` | `Light`) is the lane the policy selects from `max(declared, compiler raise, deterministic floor, scorecard demotion)`; `riskFloorRules` lists the floor rules that fired. `lane` is the lane the run executed. It is `Light` only when the `GovernanceLanes:LightLaneEnabled` switch is on (default off) and the resolved lane is `Light` at effective risk `low`; otherwise it is `Full`, exactly as in Phase 1. All four are omitted on A-prime outcomes.

A `Light` run (ADR-0023 Phase 2) skips only the LLM judgment layers: the L2 judge and ensemble, the SemanticGrader, and Gate-1. Every deterministic gate runs as on `Full`. The judge is skipped only on a clean floor: a floor raised by an evidence gap, a memory lift or a stopped run, or an escalated run, is reviewed on `Full` inline and `decidedBy.policyVersion` records it (`+lane.light>full:floor-lift`, `>full:floor-concerns`, `>full:escalated`). A skipped judge is recorded as `gateL2.status: skipped` with `skippedBy: lane`, no score, and `+lane.light`; it is never recorded as a pass. An accepted `Light` run whose judge was skipped is sampled for a post-hoc L2 audit at `AcceptancePolicy:SampleRate` (default 0.2). The sample is an HMAC under the ledger key. Nothing in the run tree marks a run as sampled; on start the host re-derives every due audit from the run trees (an accepted lane-skipped `Light` run whose sealed decision verifies and that has no verified audit record). Enabling the lane requires `GovernanceLanes:RunCodeIsolationAttested=true` (ADR-0023, Enablement prerequisite). The audit runs off the run's critical path, writes `acceptance-audit.json` chained to the sealed decision, and never rewrites `acceptance.json`. A finding (L2 fail on an L1 pass) carries a superseding `review_queue` decision. An unverifiable `acceptance-audit.json` already present when the run ends was planted by run code; it forces the audit, which records `tampered: true` and supersedes into `review_queue`. `GET /api/runs/{id}/acceptance` returns the superseding decision only for a `Light` run whose audit record verifies against the sealed decision; otherwise the file is ignored.

`memoryUnavailableReason?` (AB#774) and `memoryWriteFailure?` (AB#775) are exception type names, omitted unless the governed memory layer degraded. `memoryWriteFailure` is a post-verdict fact: when the post-run memory write fails, the dispatcher rewrites `outcome.json` and `outcome.md` atomically with that field set and every other field, `criticVerdict` included, unchanged.

## 8. v1 concrete example — fixture run

ExecutionContract for the fixture demo (abbreviated; bound details and observationSchema elided):

```json
{
  "contractId": "01HV0M5W2K7Z3PXY7ZB9C0NTR1",
  "runId":      "01HV0M5W2K7Z3PXY7ZB9R0N001",
  "taskId":     "01HV0M5W2K7Z3PXY7ZB9TASK01",
  "goal":       "Make all tests in tests/Fixtures/SampleProject pass without modifying test files.",
  "environment": {
    "kind": "ide",
    "workingDir": "tests/Fixtures/SampleProject",
    "testCommand": "dotnet test"
  },
  "successCriteria": [
    { "id": "tests-pass",      "description": "dotnet test exits 0",                 "check": { "kind": "exitCode",      "command": "dotnet test", "expected": 0 } },
    { "id": "tests-untouched", "description": "no file under tests/ is modified",    "check": { "kind": "fileUnchanged", "glob": "tests/**" } }
  ],
  "failureConditions": [
    { "id": "edit-test", "description": "tests/** modified", "trigger": { "kind": "fileUnchanged", "glob": "tests/**" } }
  ],
  "verificationRules": [
    { "id": "post-edit-tests", "appliesTo": "edit_file", "check": { "kind": "exitCode", "command": "dotnet test", "expected": 0 } }
  ],
  "allowedActions": [
    { "kind": "read_file", "schema": { "type": "object", "required": ["path"],                            "properties": { "path": { "type": "string" } } },                                              "bounded": [ { "kind": "pathGlob", "pattern": "**" } ] },
    { "kind": "edit_file", "schema": { "type": "object", "required": ["path","oldContent","newContent"], "properties": { "path": {"type":"string"}, "oldContent": {"type":"string"}, "newContent": {"type":"string"} } }, "bounded": [ { "kind": "pathGlob", "pattern": "src/**" } ] },
    { "kind": "run_tests", "schema": { "type": "object", "properties": {} },                                                                                                                              "bounded": [ { "kind": "command",  "command": "dotnet test" } ] }
  ],
  "forbiddenActions": [
    { "rule": "edit_file forbidden under tests/**", "pattern": { "kind": "edit_file", "pathGlob": "tests/**" } }
  ],
  "observationSchema": { "type": "object" },
  "maxSteps":         12,
  "timeout":          "PT5M",
  "tokenBudget":      200000,
  "costBudget":       { "currency": "USD", "amount": "1.00" },
  "autonomyLevel":    "Bounded",
  "runtimePolicyRef": "v1-default",
  "tracePolicyRef":   "v1-default",
  "modelProfileRef":  "claude-sonnet-4-6",
  "createdAt": "2026-05-13T12:00:00Z",
  "sealedAt":  "2026-05-13T12:00:00Z",
  "expiresAt": "2026-05-13T12:05:00Z"
}
```

Representative ledger entry — step 2, where the Ant edits the buggy file:

```json
{
  "entryId":    "01HV0M5W2K7Z3PXY7ZB9ENT002",
  "runId":      "01HV0M5W2K7Z3PXY7ZB9R0N001",
  "taskId":     "01HV0M5W2K7Z3PXY7ZB9TASK01",
  "contractId": "01HV0M5W2K7Z3PXY7ZB9C0NTR1",
  "stepNumber": 2,
  "actorId":    "ide-ant",
  "observedState": {
    "schemaRef": "v1-ide-observation",
    "payload": {
      "lastTestExitCode": 1,
      "lastTestOutput":   "Assert.Equal() failure: expected 5, got -1",
      "modifiedFiles":    [],
      "currentStep":      1
    }
  },
  "interpretation": {
    "summary":    "Calculator.Add returns x - y instead of x + y",
    "hypotheses": ["operator typo at src/Calculator.cs line 7"]
  },
  "chosenAction": {
    "kind": "edit_file",
    "input": { "path": "src/Calculator.cs", "oldContent": "return x - y;", "newContent": "return x + y;" }
  },
  "rejectedActions": [
    { "kind": "read_file", "input": { "path": "src/Calculator.cs" }, "reason": "already read in step 1" }
  ],
  "expectedResult": { "description": "file edited, tests rerun pass", "predicted": { "testExitCode": 0 } },
  "actualResult": {
    "status":     "ok",
    "output":     { "bytesWritten": 412, "patchApplied": true },
    "durationMs": 38
  },
  "verificationResult": {
    "status":  "pass",
    "details": "post-edit tests passed",
    "criteriaResults": [
      { "criterionId": "tests-pass",      "status": "pass" },
      { "criterionId": "tests-untouched", "status": "pass" }
    ]
  },
  "confidence": 0.92,
  "usage": {
    "inputTokens":          2310,
    "outputTokens":         84,
    "cacheReadTokens":      1500,
    "cacheCreationTokens":  0,
    "cost":                 { "currency": "USD", "amount": "0.0042" }
  },
  "startedAt":  "2026-05-13T12:00:18Z",
  "finishedAt": "2026-05-13T12:00:21Z"
}
```

## 9. Mapping to C# (Phase 2 preview)

All records above translate 1:1 to `record` types under:

- `AQueen.Core.Contracts` — `ExecutionContract`, `EnvironmentSpec`, `SuccessCriterion`, `CheckSpec`, `FailureCondition`, `VerificationRule`, `ActionDescriptor`, `ForbiddenAction`, `AutonomyLevel`, `Money`.
- `AQueen.Core.Ledger` — `ExecutionLedgerEntry`, `Observation`, `Interpretation`, `Action`, `RejectedAction`, `Expectation`, `ActionResult`, `Verification`, `CriterionResult`, `ModelUsage`, `FailureHandling`, `StopCondition`.
- `AQueen.Core.Outcome` — `Outcome`.
- `AQueen.Core.Ids` — `Ulid` (a `readonly record struct` wrapping the 26-char canonical form).

Discriminated unions (`CheckSpec`, action input shapes) use `System.Text.Json` polymorphism via `[JsonDerivedType]` on a base abstract record with a string discriminator (`"kind"`).

## 10. What this document does NOT cover

- Multi-task `TaskGraph` schemas — Phase 4+.
- Identity layer (what an Ant *is*, persistence, capability registry) — Phase 4.
- Knowledge layer (memory store schemas) — write-side **shipped** (AB#562/720:
  `MemoryEvent`, single-writer `IMemoryWriter`, conflict-surfacing); recall +
  attribution + Verifier provenance re-check open (AB#745–747). A dedicated
  `01-knowledge-layer.md` spec is not yet written.
- Critic heuristics — [docs/02-critic.md](02-critic.md), Phase 4.
- Anthropic SDK request/response mapping, secret broker, Model Gateway envelope — [docs/03-runtime-security.md](03-runtime-security.md).

## 11. Change discipline

- **Backward-incompatible** schema changes require a new ADR and a migration of any sample ledger fixtures.
- **Field additions** are non-breaking and allowed in patch revisions of this document.
- The JSON examples in §8 are checked into `tests/AQueen.Core.Tests/Fixtures/` (Phase 2) and validated by serializer round-trip tests. Examples and types MUST stay in sync; a diverging example is a Phase-2 test failure, not a doc-only issue.
