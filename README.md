# AQueen

An autonomous agent runtime — an implementation of the **Ant Queen** architecture,
exposed as an ASP.NET Core (net10.0) web service.

AQueen runs a bounded **observe → decide → act → verify** loop: given a goal and
a working directory, an Execution Ant inspects the environment, decides the next
action under an explicit **ExecutionContract**, acts through a sandboxed tool
surface, verifies the result, and records every step in an append-only
**ExecutionLedger**. The v1 demo: point it at a project with a failing test, and
it fixes the test.

> The thesis being validated: *autonomy is bounded local decisions during
> execution under a contract — not retry-on-failure orchestration.* See
> [docs/00-MASTER.md](docs/00-MASTER.md).

## The run API

The run API is asynchronous — agent runs take minutes (LLM calls + `dotnet test`
subprocesses), so `POST` returns immediately and you poll for the outcome.

| Endpoint | Purpose |
|---|---|
| `POST /api/runs` | Submit `{ goal, workingDir }` (or `{ goal, projectId }` — the project supplies `workingDir` and defaults `channelId` / `runMode`) → `202 Accepted` + `{ runId, status }`. Optional `followsRunId` records the finished run this one follows up on (`400 ERRRUN011` when it names no run). An `Idempotency-Key` header (8-64 letters, digits, `-`, `_`) makes the start repeatable: the same request with the same key within 24 h returns the run the first one started (`202`, `replayed: true`, nothing new registered), even when the two arrive at once; the key reused for a different request, or after 24 h, is `409 ERRRUN009`; a key that is not 8-64 letters, digits, `-` or `_` is `400 ERRRUN010`. While a Keep or Discard holds the same folder, a start is `409 ERRRUN024`. A start for a project whose folder changed while the start waited on it is `400 ERRPRJ409` (archived in that window, `400 ERRPRJ404`); start the task again. Optional `kind` is `fix-bug` (the default), `add-feature` or `clean-up-code` (AB#913); a follow-up without one continues its parent's `add-feature` or `clean-up-code` while feature tasks are on. Any other kind is `400 ERRRUN026`; `add-feature` or `clean-up-code` while `FeatureTasks:Enabled` is off is `400 ERRRUN027`; `add-feature` or `clean-up-code` in a folder with no test project (or whose projects cannot be read) is `400 ERRRUN028`, since the change could not be proven, and nothing is registered; so is `clean-up-code` where the only test project sits at the root with no `tests/` folder. A `workingDir` that holds AQueen's own run records (the runs root, inside it, or a folder containing it) is `400 ERRRUN030`; one whose path cannot be resolved is `400 ERRRUN032`. Any kind in a folder with no `.sln`, `.slnx` or `.csproj` of its own (build output and tool folders such as `bin`, `obj`, `.git`, `node_modules` do not count) is `400 ERRRUN031`: only .NET projects are supported, and the message names what the folder looks like instead (e.g. `pyproject.toml`, `package.json`) or says it is empty (with feature tasks on, a folder holding nothing but `.git` is empty, and the message says a new app there is not available yet). `fix-bug` in a .NET folder with no test project is `400 ERRRUN028` too, since `dotnet test` would run no test there; nothing is registered either way. Neither applies to a Baseline run (`runMode` `a_prime`, given or the project's default), which has no success criteria. A run with a Telegram `channelId` is bound before the answer; its topic and start message are sent in the background. |
| `GET /api/runs/by-key/{idempotencyKey}` | The run a `POST /api/runs` with that `Idempotency-Key` started → `200`; `404` when none did. |
| `GET /api/runs` | Runs, most-recent-first, each with `projectId` / `projectName` (the run's project, or the project whose directory it ran in) and `currentPhase` while Pending/Running. `?projectId=` and `?status=active` filter (active includes `paused`). |
| `GET /api/runs/{runId}` | Run status; the full `Outcome` once terminal. A `paused` run (ADR-0021: its question timed out, it has not ended) carries `pendingQuestion` and `pauseExpiresAt`. A run started as a follow-up carries `followsRunId` (omitted otherwise). Once the owner keeps or discards it: `shipState`, `shipBranch`, `shipBaseBranch`, `shippedAt`. |
| `GET /api/runs/{runId}/ledger` | The run's ExecutionLedger entries. |
| `GET /api/runs/{runId}/contract` | Criteria (`id`, `description`, `holdout`, `checkKind`; `judged` for a prose-only criterion the reviewer judges) and budgets (`maxSteps`, ISO 8601 `timeout`, `tokenBudget`, `costBudget`) → `200`; `204` not sealed yet, `404` unknown. |
| `GET /api/runs/{runId}/acceptance` | Verdict, next action, L1/L2 gate scores → `200`; `204` no decision (not judged yet, or an APrime run), `404` unknown. |
| `GET /api/runs/{runId}/agents` | Per-actor model-call activity (calls, tokens, USD cost, duration, first/last call, `models[modelId, provider, host, calls, cost]`, `lastModelId`/`lastProvider`/`lastHost`) + totals (incl. `models`), live during a run → `200` (empty before the first call); `404` unknown. |
| `GET /api/runs/{runId}/proof` | An "Add a feature" run's per-test proof (ADR-0025 D1, AB#875), read from the verified ledger: `tests[testId, criterionId, red, redDetail, method, green, greenDetail]`, `criteria[criterionId, proven, reason]`, `oldSuite`, `frozenFiles`, `baselineRed[testId, end]` (AB#914: tests red at run start, kept out of the must-pass set; absent when none) → `200`; `204` no proof (every other run, or not graded yet), `404` unknown, `409 ERRRUN029` the run's ledger does not verify. |
| `GET /api/runs/{runId}/diff` | The run's file changes (`truncated`, `entries[path, status, beforeContent, afterContent]`) → `200`; `204` not captured yet, `404` unknown. |
| `GET /api/runs/{runId}/progress` | The pipeline stage the run is in: `phase`, `phaseStartedAt`, `history[phase, startedAt]`; `ownerWaitMs` (owner waits that have ended this drive — not counted against the time limit, which measures agent time only) and, while the run waits for an answer, `awaitingAnswerSince` and `answerDeadline` (when the wait times out and the run safe-pauses). Absent fields are omitted → `200`; `204` no stage yet, `404` unknown. |
| `POST /api/runs/{runId}/cancel` | Request cancellation of a Pending/Running/Paused run (or one interrupted by a restart and waiting to resume) → `202` with `status` `stopped` when nothing was executing it (stopped at once), or `running` when its executor was signalled (poll for `stopped`); `404` unknown, `409` already terminal. |
| `POST /api/runs/{runId}/answer` | `{ answer }` for a run awaiting input (`pendingQuestion` set): a run waiting on the question now, else a `paused` one, which the answer resumes → `200`; `400` blank, `404` unknown, `409` no pending question, or a paused run that cannot resume (pause expired, working tree changed since the pause, ledger failed verification; the message says which). |
| `GET /api/runs/{runId}/ship` | What the owner did with a finished task's changes: `state` (`kept` / `discarded`; omitted while neither), `branch`, `baseBranch`, `commit`, `shippedAt`, `files[path, kind]` (`changed` / `created`, from the run's own records, never `git status`), and while kept the `pushCommand` / `pullRequestCommand` for the owner to run → `200`; `404` unknown. |
| `POST /api/runs/{runId}/keep` | Optional `{ confirm }`. Creates `aqueen/<goal slug>` from the folder's `HEAD` (the short run id is added when the name is taken), commits only the task's own files and leaves the folder on that branch; the owner's other uncommitted changes stay uncommitted → `200` (a second Keep returns the same branch); `404` unknown; `409` with a plain reason when the folder or run is not in a state to keep (`ERRRUN012`-`ERRRUN025`; `ERRRUN018` means repeat with `confirm: true`, e.g. a task file also holds the owner's edits); `400 ERRRUN002` when the task's folder no longer exists. AQueen never pushes or opens a PR. |
| `POST /api/runs/{runId}/discard` | Optional `{ confirm }`. Not kept: restores the task's changed files from the compensation log and deletes the files it created, only when every task file still matches the task's end state. Kept: switches back to the base branch and deletes the local task branch (asks first, `409 ERRRUN018`, when the branch was pushed, the folder has other uncommitted changes, or Keep also committed the owner's own edits). Never forces a checkout, never touches a remote branch or PR → `200`; `404`, `409` and `400` as for keep. |
| `GET /api/projects` | Projects ordered by name, with `activeTaskCount` / `lastTaskAt`; `?includeArchived=true` adds archived ones. At most `Projects:MaxListed` (default 500): non-archived first, then the most recently created. |
| `GET /api/projects/{projectId}` | One project → `200`; `404` unknown. |
| `POST /api/projects` | `{ name, workingDir, channelId?, defaultRunMode?, defaultRiskHint?, pauseTtlDays? }` (`defaultRiskHint`: `low` / `medium` / `high`, ADR-0023 project-level risk hint; `pauseTtlDays`: 1-365, how long a paused run started for the project stays resumable, default 7) → `201` + `Location`; `400` invalid name / dir / hint (`ERRPRJ001`, `ERRRUN002`, `ERRRUN004`, `ERRRUN030`, `ERRRUN032`), `409` name or dir used by a non-archived project. |
| `PUT /api/projects/{projectId}` | Replace the project (an omitted `channelId` / `defaultRiskHint` / `pauseTtlDays` clears it) → `200`; `400`, `404`, `409` as above. |
| `GET /api/projects/{projectId}/working-tree` | `{ hasUncommittedChanges }`: whether the project's folder has changes git has not committed (staged, unstaged or untracked), read with a hardened `git status` that runs no repo hook, fsmonitor or filter; `null` when it cannot tell (not a git work tree, git missing or slow, a folder the run policy refuses) → `200`; `404` unknown. |
| `DELETE /api/projects/{projectId}` | Archive (never deletes; run history keeps its project) → `204`; `404` unknown, `409` while it has pending/running/paused runs. |
| `GET /api/system/model` | The configured model: `provider`, default `modelId`, `host`, `location` (`local` / `cloud` / `remote`), the `fallback` provider (when a fallback chain is set) and the claude-cli `escalation` delegate → `200`. No secrets. |
| `GET /api/system/limits` | The limits a run started now gets: `costBudget`, ISO 8601 `timeout` (agent time), and per mode `maxSteps`, `tokenBudget` and `typicalCost` — the median cost of the mode's last 20 finished runs, omitted below 5 of them (`typicalCostSampleSize` says how many) → `200`. |
| `GET /health` | Liveness. No token needed. |
| `GET /` | The web UI (`AQueenApp/wwwroot`, static — no Node build): start runs (the New task dialog shows the limits and warns about uncommitted changes), watch status + steps, answer questions, cancel, keep or discard a finished task's changes, run it again, or follow it up with a new goal in the same folder. No token needed; the page carries it (below). |

Answering a run's question in the web UI requires Comms to be reachable: the question
is delivered to the owner through Comms first, and a run whose question cannot be
delivered safe-pauses instead of waiting for an answer.

A run whose question times out (`InboxConsumer:AnswerTimeoutSeconds`) is `paused`, not
ended (ADR-0021): it writes no outcome, keeps its Telegram topic open, and frees the
executor. The owner's answer, in the run's topic or the web UI, resumes it from the
paused step; a resume is refused when the run's working tree changed since the pause.
An unanswered pause stops (`PauseExpired`) after the project's `pauseTtlDays` (default 7).

> **API token (AB#862).** Every `/api` endpoint needs `Authorization: Bearer <token>`
> (401 otherwise; a token in the query string is ignored). `GET /`, the UI files and
> `/health` need none. The host creates the token on its first start in the host-only
> store (`%LOCALAPPDATA%\AQueen\secrets\AQUEEN_API_TOKEN.dpapi`, DPAPI CurrentUser) and
> keeps it across restarts; delete that file and restart the host to rotate it.
> - **Web UI:** open `http://localhost:5000` as before. The host writes the token into
>   the page it serves, only to a loopback Host/Origin, with `Cache-Control: no-store`.
>   After a rotation, reload the page.
> - **AQueenHelper:** `services.AddHttpClient<IRunHelper, RunHelper>(...).AddAQueenApiToken()`
>   reads the token from the store (same Windows user as the host).
> - **Scripts / curl:** dot-source `scripts/AQueenApiToken.ps1`, then
>   `Invoke-RestMethod ... -Headers (Get-AQueenApiHeaders -ApiBase http://localhost:5000)`
>   (it refuses any non-loopback `-ApiBase`).
>
> Limit: any process running as your Windows user can read the token, either by
> GETting the page from localhost or by decrypting the store. So the token keeps out
> callers that do not have it (stray scripts, a run's leftover code posting blind), not
> same-user code that goes looking for it. A separate run identity (AB#845 Phase 3)
> is what closes that. The host still answers only loopback Host headers.
>
> **Loopback hosts only (AB#866).** `AllowedHosts` is `localhost;127.0.0.1;[::1]`, so a
> request whose `Host` header names anything else, the machine name included, gets `400`.
> This blocks DNS-rebinding pages. To reach the host under another name, add that name to
> `AllowedHosts` (semicolon-separated, no port); the Azure template does this for the App
> Service hostname (`DevOps/DEPLOY.md` §6).

Each run writes a tree to `runs/<runId>/`: `contract.json`, append-only
`ledger.jsonl`, `outcome.json` + `outcome.md`, `model-calls.jsonl`, `artifacts/`.
A Keep or Discard adds `ship.jsonl`.

> **Building outside the owner's machine.** AQueenApp depends on the `Comms` NuGet
> package, which is published only to a private Azure Artifacts feed (`myaitesting2026`
> in `nuget.config`). Without access to that feed, `dotnet restore` fails on `Comms`.
> The source of `Comms` is public at
> [github.com/SergMarkovych/Comms](https://github.com/SergMarkovych/Comms); build and
> pack it locally, then add that folder as a NuGet source to restore AQueenApp.

## Projects

- **AQueenApp** — the Web API. `Controllers/` + `Business/` (the `RunFacade`),
  `Data/` (the EF run index), `BackgroundTasks/` (the run executor), and
  `Engine/` — the agent engine: Model Gateway, Action Sandbox, Execution Ants,
  and the Deliberation / Repair roles.
- **AQueenTypes** (assembly `AQueenMessages`) — the typed records: contracts,
  ledger, gateway DTOs (`AQueen.Types.*`), and the run API messages.
- **AQueenAppTest** — MSTest; real DI, real subprocesses, the LLM faked.
- **AQueenHelper** — a typed `RunHelper` HTTP client for the run API.
- **AQueenNuGet** / **AQueenTester** — packaging and a manual smoke harness.
- **DevOps/** — Bicep, the deployment guide (`DEPLOY.md`) and a release pipeline. The CI
  pipeline that runs is `azure-pipelines.yml` at the repo root;
  `DevOps/BuildPipelines/azure-pipelines.yml` is an unused scaffold template.

## Getting started

New or wiped machine? First do [`.claude/runbooks/machine-setup.md`](.claude/runbooks/machine-setup.md):
tools, `az` sign-in, build and test, and secrets.

1. Set `ANTHROPIC_API_KEY` in the environment — the Model Gateway loads it on
   first use; nothing else can read it.
2. `dotnet run --project AQueenApp` — the startup migration creates the SQLite
   run index (`aqueen.db`) on first boot.
3. `POST /api/runs` with a goal and the absolute path to a target project; poll
   `GET /api/runs/{runId}`. The project must be .NET (a `.sln`, `.slnx` or `.csproj`) with a
   test project: every Governed task is checked with `dotnet test`, so any other folder is
   refused at start (`ERRRUN031` / `ERRRUN028`) instead of failing after its budget is spent.
   A Baseline (`a_prime`) run has no checks and starts in any folder.

Runs edit files in their working dir, so confine them: set
`RunWorkspace:AllowedWorkingRoots` (e.g. env `RunWorkspace__AllowedWorkingRoots__0=D:\Git\SomeRepo`)
and a run whose working dir is not one of those roots or inside one is refused with
`400` / `ERRRUN004`. If the working dir itself is, or sits under, a symlink or junction
that leads outside every root, it counts as outside. Links *inside* the working dir are not
covered yet: the agent's read/list handlers don't resolve them (tracked separately).
The same check runs again before a resumed run is re-driven. Every root must be an
absolute path to an existing directory, and the setting must be a list (`__0`, `__1`, ...;
a single value or a misspelled key is rejected), or the host fails at startup. Unset, the guard is off and a startup warning says runs may target any existing
directory. `scripts/run-local.ps1` always sets it (`-AllowedWorkingRoots`, default the
`-DefaultWorkingDir`).

Run records (ledger, journal, outcome, audit files) live under one runs root: `Runs:Root`
(an absolute path, or the host fails at startup), unset `runs` under the host's current
directory at startup (where they always were). The startup log names it. A run whose working
dir is the runs root, sits inside it, or contains it (by configured path and by real path, so a
junction to the records, and a folder holding a linked runs root, both count) is refused with
`400` / `ERRRUN030`, guard on or off; a working dir whose path cannot be resolved is `400` /
`ERRRUN032`. Both apply to a project's folder too, and a resumed run in such a folder is failed
before it is re-driven. `ledger-key` defaults `--runs-root` to the same root (run it from the
folder the host starts in, as `scripts/migrate-ledger-key.ps1` does) and prints the root first.

An `aqueen-fixture.json` in a working dir can name hidden reference tests that are
copied into `<workingDir>/tests` and run at the end of the run. Only these are honoured:
the `referenceTestsSource` must be an absolute local path (relative, UNC and `\\?\` /
`\\.\` device paths are refused) whose real path, symlinks and junctions resolved, is
inside one of `ReferenceTests:HoldoutRoots` (e.g. env
`ReferenceTests__HoldoutRoots__0=D:\git\AQueenApp\tests\Fixtures\AmbiguousNegativeHandling\reference`) and is neither inside
the working dir nor contains it. The `referenceTestsCommand` must start with an entry of
`ReferenceTests:AllowedCommands` (default `dotnet test`; executable then verb, exact, no
path-qualified executable), and every further argument is refused if it has a shell
character, `..`, `:`, or a rooted / network path. It is run without a shell. Unset
`HoldoutRoots` refuses every fixture's reference tests. A refused `ambiguous-goal`
fixture fails the run before it starts (`reference-tests-refused`, with the reason logged
and recorded as the run's failure): such a fixture ships no failing test, so nothing else
could verify the run. `appsettings.Development.json` sets
`HoldoutRoots` to the shipped fixture's reference-test directory
(`D:\git\AQueenApp\tests\Fixtures\AmbiguousNegativeHandling\reference`, under the
`tools/bench/run-bench.ps1` `-FixturesRoot` default), not the whole fixtures tree: the
bench sandbox (`tests\Fixtures\.aqueen-runs`) is agent-writable and must sit outside every
root (AB#831). Roots must be absolute local paths
and both settings must be lists, or the host fails at startup; a root that does not exist
is only a startup warning (it admits nothing). Agent write tools can never modify the
working dir's `aqueen-fixture.json`, whatever the editable glob. After the reference
tests or the default `tests-pass` command pass, the host also runs an assertion canary on
a copy of the tree (AB#868): a few host-written tests that must fail. If one passes, the
tests' assertions were neutralized (for example by a local type named `Assert`), and the
criterion fails with the reason. See [docs/03-execution-truth.md §3.2](docs/03-execution-truth.md#32-successcriterion-and-checkspec).

The repo ships `tests/Fixtures/SampleProject` — a standalone project with one
deliberately buggy method — as the v1 demo target.

## Persistence

Hybrid, by design (see [ADR-0006](docs/adr/0006-hybrid-persistence.md)): EF Core
over SQLite for the queryable **run index**; JSONL on disk for the **ledgers and
model-call audit**. SQLite rather than the house SQL Server default — AQueen runs
locally and must boot without a database-server install.

## Tests

`dotnet test` — 100 tests. The headline is `RuntimeLoopTests`: it drives a full
run against the real fixture with only the LLM faked (real Action Sandbox, real
file handlers, real `dotnet test` subprocesses) and asserts the failing test
ends green. `AnthropicIsolationTests` enforces that Anthropic SDK types never
leak outside `AQueen.App.Engine.ModelGateway`.

CI (`azure-pipelines.yml`) builds, tests and publishes on every PR to `main` and every
push to `main`. Since AB#864 (2026-10-27) it runs on the self-hosted agent
`AQUEEN-LOCAL` in the `Default` pool, on the owner's PC, because the organization's free
Microsoft-hosted minutes ran out. Since AB#920 (2026-11-17) no agent runs on that PC by
the owner's choice, so pipeline runs queue and never start. PRs are merged on a local
full-suite run instead (see [`.claude/runbooks/machine-setup.md`](.claude/runbooks/machine-setup.md)
section 6, which also says how to move CI to Microsoft-hosted agents). The agent needs network
access to the `myaitesting2026` Azure Artifacts feed; the pipeline installs the .NET 10
SDK itself (`UseDotNet@2`). To go back to hosted agents, set each job's pool back to a
`vmImage`.

## History

AQueen was first built as a local CLI agent runtime, then re-architected into
this web-service shape following the house architecture — see
[ADR-0005](docs/adr/0005-re-architect-as-web-service.md). The pre-re-architecture
history is archived in the original `D:\Git\AQueen` repository and is not carried
here.

## License

MIT — see [LICENSE](LICENSE).
