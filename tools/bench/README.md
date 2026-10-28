# tools/bench

Multi-trial bake-off harness for the AQueen run pipeline. Built for AB#6.

The driver script POSTs runs against a live AQueen Web API, copies fixtures
into per-trial sandbox directories, polls for terminal state, and writes one
JSON Lines row per run. The aggregator then collapses several batches into a
single comparison table.

## Usage

### 1. Start a bench host with the model config you want to measure

Bench hosts MUST be started through `start-bench-host.ps1`, never with
`dotnet run` or the launch profile. Those use the shipped appsettings,
which point CommsClient at the owner's live Comms (`localhost:5113`), so
every `ask_owner` pages the owner and parks the run queue. The launcher:

- runs the built `AQueenApp.dll` on its own port;
- gives the host its own `-HostDir` (runs\, memory\, aqueen.db);
- sets Comms to a dead endpoint, turns the inbox consumer off and clears
  inherited Comms/inbox env vars;
- never touches the live host on :5000.

Build first (`dotnet build -c Debug -p:NuGetAudit=false`).

```powershell
# llama.cpp
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Port 5101 -HostDir D:\bench\qwen3\host `
    -Provider llamacpp -Model qwen3-8b-spec -ExtraEnv 'LlamaCppSettings__BaseUrl=http://localhost:8080'
# Ollama
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Port 5101 -HostDir D:\bench\q14\host -Model qwen2.5-coder:14b
# Light lane before AB#845 (Development bench only; stamps every run non-isolated)
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Port 5103 -HostDir D:\bench\lane\host -BenchNonIsolated
# Stop (only the process the launcher recorded)
& D:\git\AQueenApp\tools\bench\start-bench-host.ps1 -Stop -HostDir D:\bench\q14\host
```

Run it in a terminal, or redirect its output to a file. Do not pipe it
(`| tail`): the host inherits the pipe, so the pipe stays open until the
host exits.

### 2. Run the bench against that host

```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 `
    -Config qwen3-8b-spec `
    -Trials 5 `
    -ApiBase http://localhost:5101 `
    -RunsRoot D:\bench\qwen3\host\runs `
    -MemoryStorePath D:\bench\qwen3\host\memory\store.jsonl
```

Output lands in `tools\bench\results\<Config>-<timestamp>\`:

- `batch.json` — what was configured
- `results.jsonl` — one row per run (appended live, so progress survives Ctrl-C)
- `summary.md` — per-fixture pass / median wall time for this batch

Sandbox dirs under `tests\Fixtures\.aqueen-runs\bench\<batchId>\` accumulate
across runs (they're gitignored but eat disk). Add `-PruneOldBatches` to
delete all sibling batch sandboxes at the start of a new run:

```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\run-bench.ps1 `
    -Config qwen3-8b-spec -Trials 5 -PruneOldBatches -ApiBase http://localhost:5101
```

`-ApiBase` is required and has no default. Pass the `ApiBase:` line
`start-bench-host.ps1` prints; it also prints the matching `-RunsRoot`,
`-MemoryStorePath` and `-HostCommsUrl` arguments. The owner's live host
(`localhost:5000`, or `-LiveHostUrl`) is refused before any call. Only
`-AllowLiveHost` drives it, with a loud warning.

If `/health` probe fails the driver now classifies the common errors
(DNS, connection refused, TLS, timeout, 404) and surfaces a one-line hint
alongside the raw exception message.

### 3. Swap the model and run again

Stop AQueen. Stop llama-server. Relaunch llama-server with the next config's
flags (see `docs/session-2026-05-16-llamacpp-integration.md` for the canonical
launch commands). Re-export env vars. Restart AQueen. Re-run step 2 with the
new `-Config` label.

### 4. Aggregate across batches

Once all configs have run:

```powershell
pwsh -NoProfile -File D:\git\AQueenApp\tools\bench\aggregate.ps1
```

Writes `tools\bench\results\aggregate.md` with:
- Pass-rate matrix (fixtures × configs)
- Per-config totals
- Median wall time + stddev per cell

### Selecting / ordering batches

```powershell
# Only use specific batches (no-space comma form when invoked via `pwsh -File`):
.\aggregate.ps1 -Batches qwen3-8b-spec-20260517-053500,xlam2-spec-20260517-061200

# Force column order in the markdown:
.\aggregate.ps1 -ConfigOrder xlam2-spec,qwen25coder-bart-spec,qwen25coder-ollama,qwen3-8b-spec
```

Both `-Batches` and `-ConfigOrder` accept comma-separated values; the
script splits internally. Use `a,b,c` not `a, b, c` when launching via
`pwsh -NoProfile -File ...` — `-File` mode doesn't parse array args
across spaces and tokens leak into other positional parameters.

## Conventions

- `-Config` is a *label*, not a switch. The driver does not change AQueen's
  model — that's controlled by env vars / appsettings on the AQueen process.
  The label just tags rows and names the output directory.
- Sandbox dirs live under `tests\Fixtures\.aqueen-runs\bench\<batchId>\` and
  are deleted + re-copied each trial, so trials don't see each other's edits.
- `dotnet test exit 0` defines pass. The Critic verdict is captured too but
  has no veto in the mechanical pass/fail count.
- The driver fails loudly if AQueen is not reachable on `/health`. Start the
  app before invoking the script.
- Default fixtures (in `-Fixtures` order): `SampleProject`, `MultiFileBug`,
  `MisleadingSymptom`, `RefactorRename`, `AmbiguousNegativeHandling`. The
  last is an ambiguous-goal fixture per ADR-0010 — no failing test ships,
  the hidden truth suite at `reference/tests/` scores at run end.
- For ambiguous-goal fixtures, `Copy-FixtureTree` excludes the `reference/`
  directory from the sandbox copy (so the agent can't read the hidden
  tests via `list_files`) and template-substitutes `{FIXTURE_ROOT}` in
  `aqueen-fixture.json` with the absolute source-fixture path so the
  Planner resolves a path that sits outside the sandbox.
- **The host must admit that path (AB#818).** The reference source must be
  inside `ReferenceTests:HoldoutRoots` and the command must be `dotnet test`
  (`ReferenceTests:AllowedCommands`). `appsettings.Development.json` sets the
  root to `D:\git\AQueenApp\tests\Fixtures` (this script's `-FixturesRoot`
  default). With a different `-FixturesRoot`, start the host with
  `ReferenceTests__HoldoutRoots__0=<that path>`, or the fixture is refused and
  the run fails before it starts (`reference-tests-refused`).
- **Per-fixture goal override (AB#44).** `aqueen-fixture.json` may
  carry an optional `goal` field. When present, the bench POSTs that
  goal instead of the `-Goal` parameter default. Required for
  ambiguous-goal fixtures where the default "Make the failing tests
  pass" is misleading (no failing test ships visibly — the agent
  needs a goal that describes the bug shape without revealing the
  hidden reference-test inputs). Each row in `results.jsonl` carries
  `goalSource: 'fixture' | 'default'` to make the dispatch auditable.
- **Risk tiers (AB#715, ADR-0023 Phase 0).** Every fixture manifest carries
  `riskTier: low | medium | high` (A/B low, C/D high, M01 and the misc
  fixtures medium; the ambiguous-goal fixture carries it in
  `aqueen-fixture.json`). `Validate-Fixtures.ps1` rejects a missing or
  invalid tier. Each row records `riskTier`, `lane` (the lane the run
  executed: `Full` for every Governed run in Phase 1; null for APrime),
  `resolvedLane` and `effectiveRiskClass` (the lane and class the risk
  policy resolved, recorded in shadow from Phase 1; null for APrime and for
  older runtimes) and `costUsd`
  (run-wide total from `GET /api/runs/{id}/agents`, less any `compiler-shadow`
  spend (AB#766); null when unavailable).
  `metrics.ps1` adds a per-tier table (pass@1, pass^k, false-completion with
  the 3/n bound when zero, median cost and latency) and the paired capability
  tax against the A-prime config (`-TaxBaselineConfig`, defaulting to the
  single all-APrime config): pass@1 tax with a fixture-bootstrap 95% CI,
  McNemar over per-run pairs, non-inferiority at `-NonInferiorityMarginPp`
  (5; issued only with >= 10 paired fixtures, else `INCONCLUSIVE (n<10)`),
  and the cost ratio. Tests: `tier-metrics.Tests.ps1`.
- **Bench hosts never reach live Comms (AB#715).**
  - Every bench host starts through `start-bench-host.ps1`, which applies
    `Get-BenchHostLaunchSpec` / `Get-BenchHostEnvironment` from `bench-host.ps1`.
  - Its `CommsClient__BaseAddress` is the dead endpoint `http://127.0.0.1:9`.
    An `ask_owner` question is undelivered, so the run safe-pauses at once. It
    no longer pages the owner or parks the queue for the 1 h answer timeout.
  - The inbox consumer is off, and every inherited `Comms__*` /
    `CommsClient__*` / `InboxConsumer__*` variable is cleared. Comms and inbox
    keys are refused in `-ExtraEnv`.
  - A host started with `--bench-non-isolated` also checks itself: it fails
    startup when its effective CommsClient base address is the live Comms
    (loopback:5113, or `BenchHost:LiveCommsUrl`) or is not an absolute URL,
    or when the inbox consumer is on. This holds however the host was started.
  - `run-bench.ps1 -HostCommsUrl` is the URL the host was started with
    (default: the dead endpoint). It is checked before any API call and
    refused when it is the live Comms. Only `-AllowLiveComms` overrides that
    check, with a warning, and only for a host without the switch.
  - Tests: `bench-host.Tests.ps1`.
- **Lane arms (AB#715, ADR-0023 Phase 3).** `-ProjectRiskHint low|medium|high`
  declares the owner hint the only way the runtime accepts it, as a project
  default: each cell creates a project over its fresh sandbox with that
  `defaultRiskHint` and starts the run for the project (rows record
  `projectRiskHint`). Until run code is isolated (AB#845) the Light lane can
  only be benched on a Development host started with
  `GovernanceLanes__LightLaneEnabled=true` and the `--bench-non-isolated`
  command-line switch (never configuration: a `GovernanceLanes:BenchNonIsolatedOverride`
  key or env var fails startup); the switch on any other environment fails
  startup. Every governed outcome carries a positive stamp, `isolation:
  isolated-attested` or `isolation: non-isolated`, copied to the row. A
  Light-lane row stamped non-isolated puts the "measured without run-code
  isolation (AB#845): non-adversarial fixtures only" banner on the
  `metrics.ps1` report; a Light-lane row with no valid stamp was stripped and
  is reported as TAMPERED and excluded from every metric.
- **Compiler shadow (AB#766, ADR-0022 Phase 3).** With the host started on
  `ContractCompiler__Mode=Shadow`, every Governed run also compiles its goal and
  writes `runs/<runId>/compile-shadow.json`; Plan still decides. The driver reads
  that file from `-RunsRoot` (default `D:\git\AQueenApp\AQueenApp\runs`, the host's
  cwd-relative run tree) and adds, never renames: `compileShadowStatus`
  (`compiled | clarify | refused | failed | timed_out | budget_exhausted`),
  `compileShadowParity`, `compileShadowDifferences`, `compileShadowRefusalCode`,
  `compileShadowTriggers`, `compileShadowModelCalls` and `shadowCostUsd`. All are
  null for Off and APrime runs. The shadow's model calls carry the
  `compiler-shadow` actor in `model-calls.jsonl` and are taken out of `costUsd`, so
  `costUsd` stays what the run itself spent (unchanged under Off). Pass
  `-CompilerMode Shadow` (and `-ShadowTimeoutSec` if the host's
  `ContractCompiler:ShadowTimeoutSeconds` is not 120) so the driver's per-run
  deadline covers the shadow compile; Governed runs then wait
  `-PerRunTimeoutSec + -ShadowTimeoutSec`. Records that name another run or an
  unknown `schemaVersion` are dropped (null columns); until AB#845 seals them,
  same-user code can still forge one. `metrics.ps1`
  adds a "Compiler shadow" table (parity, clarify and refuse rates, refusal codes,
  no-outcome count, median shadow cost) only when some row recorded a shadow
  compile. Tests: `compile-shadow.Tests.ps1`.

## Unattended real-chore run (ADR-0012 gate)

`run-unattended-chore.ps1` is the sibling harness for the ADR-0012 promotion
gate (AB#509). Unlike the bake-off above (multi-trial *fixtures*), it runs
AQueen against **one real chore, unattended**, and measures whether it *nets
time saved* vs a human baseline — the actual gate criterion.

```powershell
pwsh -NoProfile -File tools\bench\run-unattended-chore.ps1 `
    -Goal 'Fix the failing CbpHttpSource ingest test.' `
    -WorkingDir 'D:\git\_scratch\cross-rulings-bench-copy' `
    -HumanBaselineMinutes 25 -Label cbp-ingest -AllowInPlaceEdits
```

- **The agent edits `-WorkingDir` IN PLACE** (`EditFileHandler` temp+renames
  under WorkingDir — there is no internal sandbox). Point it at a throwaway
  COPY or `git worktree`, NEVER the live checkout. The guard refuses any
  git-repo WorkingDir (clean or dirty, including subdirs) unless
  `-AllowInPlaceEdits`, and fails closed if `git` is unavailable.
- **Verdict** is `ACCELERATION` only if the run succeeded AND net time saved
  > 0 AND post-run review time was accounted. Omitting `-ReviewMinutes` yields
  `ACCELERATION-PROVISIONAL` (never a final gate pass) — re-run the accounting
  with the real review/fix time before recording the AB#510 decision. An
  unattended *success* that needed heavy human review afterwards is not yet a
  force-multiplier.
- Output: `tools\bench\results\unattended\unattended-<stamp>.{jsonl,md}`
  (under the gitignored `results/` tree).
