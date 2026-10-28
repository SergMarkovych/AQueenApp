# ADR 0024 — Run-code isolation: agent-executed code runs as a separate identity, in a kill-on-close job, with the secret and the run tree out of its reach

- Status: **Accepted** (2026-10-23). Option A was approved, with the owner decisions
  listed in "Owner decisions" below.
- Date: 2026-10-23
- Deciders: Serg
- Tracking: AB#845
- Unblocks: AB#847 (Light-lane re-derived audits), AB#849 (unsigned run journal), the
  ADR-0023 "Enablement prerequisite" (`GovernanceLanes:RunCodeIsolationAttested`)
- Relates: AB#809 (working-dir policy), AB#818 (child-env scrub, reference-tests policy),
  AB#843 (criterion commands, host-owned TRX), AB#754 (HMAC ledger chain), ADR-0023

## Summary

**Recommendation: Option A, a dedicated low-privilege local Windows user for run code,
behind one launcher that puts every agent-executed command in a kill-on-close job
object.** The ledger HMAC key moves out of the environment into a store that only the
host identity can read. The run tree moves to a host-only directory. The work ships in
four PRs. The first two are cheap and independent: job-object tree kill, then the
secret move.

**Runner-up: Option C, a container per run.** It gives the strongest boundary, but on
the owner's box (Windows 11 Home) it can only be a Linux container under WSL2, with
slow bind mounts and Windows-targeted repos out of reach. It becomes the answer, as an
offload to a per-run cloud job, if App Service becomes a live target. App Service can
host neither Option A nor Option B.

**One framing correction up front.** The secret move and tree kill can ship
independently, but **the secret move alone does not close threat (a)**. Same-user code
can decrypt any user-scoped secret store (DPAPI, Credential Manager) and can read the
host process's memory, which holds the key after first use. Phase 2 removes the
*persisted, every-process* copy in HKCU and prepares Phase 3. Only a different
identity, in Phase 3, makes the key unreachable. The same applies to (b): no ACL can
separate two processes that run as the same SID.

## Owner decisions (2026-10-23)

1. **Run account: approved.** Create a hidden local run account on MYSERVER and add a
   deny-write ACE for it on `D:\Git`. Phase 3 changes system accounts and ACLs, so
   the owner confirms again at execution time, before the setup script runs.
2. **No feed PAT goes to run code.** The host restores packages before the run. The
   run builds **offline** from the package cache the host populated, which the run
   user can only read. Private-feed restore inside a run is refused. Consequences:
   - The run user gets no feed credential and no network package source.
   - A package reference the agent adds mid-run fails the build. The run reports
     that; it never falls back to an online restore.
   - Because the cache is read-only to the run user, cross-run cache poisoning is
     closed, not just accepted.
   - **Condition:** restore evaluates the repo's MSBuild files, so the host runs it
     only on a tree that run code and the agent have not yet written. That means at
     run start, before the first action. A resume does not restore again. The
     host's restore of the owner's pre-run tree carries the same trust as the
     owner's own build today, and nothing more.
3. **Data move: approved.** `runs/` and `memory/` move once, offline, into a host-only
   folder under the host's local app-data.
4. **App Service is not a target this quarter.** `RunCodeIsolationAttested` stays
   false there. Option C as a cloud job offload, and the Key Vault runtime fetch,
   get their own ADR later.
5. **Claude CLI delegate.** It keeps the owner's identity, so it gets no identity
   isolation. It runs job-contained through the launcher. `EscalationSettings:Enabled`
   is forced off whenever `GovernanceLanes:LightLaneEnabled` is true: startup
   validation fails on the combination.
6. **FS boundary is `D:\Git` only (owner decision 2026-10-28).** No ACE goes on the
   volume root `D:\`. Accepted risk: Authenticated Users:Modify is explicit on `D:\`, so
   the rest of the volume (`D:\tools`, `D:\Ollama`, ...) stays writable by the run user.

## Context

### What runs as the host today

Every command that executes repo-controlled code (MSBuild targets, test code, loggers)
is a child of the host process, started with the host's token:

- `run_tests` and the loop's verify runs: `RunTestsHandler.cs:27-29`,
  `IdeAnt.cs:386-388`, `IdeAnt.cs:470`, `IdeAnt.cs:563`, `IdeAnt.cs:983`. All of them
  use the **unbounded** `ProcessRunner.RunAsync`.
- Criterion commands (`CriterionCommands.cs:139`), the known-tests lister
  (`DotnetKnownTestsLister.cs:34`), reference tests (`ReferenceTestsRunner.cs:161-162`),
  and the Claude CLI delegate, which runs with `--dangerously-skip-permissions`
  (`ClaudeCliProcess.cs:33-37`).
- Host-side `git status` in a working dir that run code can write
  (`WorkingTreeFingerprint.cs:82`). Git honours repo config such as `core.fsmonitor`
  and filter drivers, so a planted `.git/config` runs a program **as the host**.

The current defences are environment scrubs (`ChildEnvironment.cs:44-54`,
`ProcessRunner.cs:123`, `ReferenceTestsRunner.cs:207`) and path checks
(`WorkingDirPolicy.cs:13`, AB#809). Both act only inside the host process. Neither one
is an OS boundary.

### The four threats, with evidence

- **(a) Key read.** `scripts/run-local.ps1:167` reads `AQUEEN_LEDGER_HMAC_KEY` from the
  User environment (HKCU), and `:172` tells the operator to persist it there.
  `:188` places it in the host's process environment. `EnvVarSecretProvider.cs:13`
  reads it from there. Same-user code can read HKCU directly, or read the host's
  environment block and memory. The same key signs the ledger chain
  (`HmacLedgerChainSigner.cs:18`, `:53`) and keys the Light-lane audit sample
  (`LightLaneAudit.cs:135`). One read therefore forges chains and predicts samples.
- **(b) Run-tree writes.** The run root is the relative path `"runs"`
  (`EngineExtensions.cs:36-38`), resolved against the host's working directory,
  which is the AQueenApp project dir (`run-local.ps1:249-251`). `journal.jsonl` is
  plain JSONL (`RunStore.cs:223-231`), and the last entry for a key wins on load
  (`IdeAnt.cs:1882-1891`). Planted `acceptance-audit.json` is detected but only
  forces an audit (`Queen.cs:391-397`). The criterion TRX goes to `%TEMP%`
  (`CriterionCommands.cs:124`), which is writable by the same user. On MYSERVER,
  `D:\Git` grants **Authenticated Users: Modify**, inherited to every repo (observed
  with `icacls`). That fact matters for Option A.
- **(c) Detached processes.** The unbounded path never kills anything
  (`ProcessRunner.cs:63-66`). The bounded path kills the tree only on timeout or
  cancel (`ProcessRunner.cs:75-79`). Reference tests kill only on cancel
  (`ReferenceTestsRunner.cs:178-181`). `Kill(entireProcessTree)` walks parent links,
  so it never finds an orphaned grandchild whose parent has already exited. MSBuild
  node reuse and the compiler server outlive a build by design.
- **(d) Repo-controlled MSBuild and loggers.** `CriterionCommands` refuses a
  *command* that sets its own logger, results dir or settings
  (`CriterionCommands.cs:115-118`). A repo's `Directory.Build.props` or `.csproj` can
  still set the equivalent properties. This is code execution by design. Isolation
  bounds what that code can reach. It cannot stop the code from running.

### Secrets beyond the HMAC key that run code reaches today

- The private-feed PAT. `nuget.config:9` names the feed, and the credential sits in
  the owner's `%APPDATA%\NuGet\NuGet.Config` (`packageSourceCredentials`).
- The Comms admin key in `D:\Git\Comms\CommsApp\appsettings.Development.json`, which
  `run-local.ps1:131-142` reads.
- The owner's NuGet global packages folder. Run code can poison it, and the owner's
  own builds of AQueen then consume the poisoned packages.

### Deployment targets

- **Local Windows dev (primary).** MYSERVER runs Windows 11 Home. The owner is a
  split-token local admin running at Medium IL. Docker Desktop is installed.
  **Windows Sandbox is not supported on Home**
  ([Microsoft Learn](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/)),
  and Windows containers need Hyper-V (Pro or higher; needs confirmation for 2026
  builds).
- **Azure App Service.** The App Service is **Linux** (`main.bicep:2-3`, `:47-51`),
  with a system-assigned managed identity (`main.bicep:104-106`). Job objects,
  `CreateProcessWithLogonW` and AppContainer do not exist there. The template
  injects Key Vault secrets as **app-setting references** (`main.bicep:133-136`),
  which reach the process as environment variables. It does not provision
  `AQUEEN_LEDGER_HMAC_KEY` at all, so governed runs there fail closed at the first
  ledger write (`HmacLedgerChainSigner.cs:54-58`). App Service also gives the process
  `IDENTITY_ENDPOINT` / `IDENTITY_HEADER`. The scrub does not remove either name
  (`ChildEnvironment.cs:37`, `:41`), so a child process on App Service could mint a
  managed-identity token and read the vault.

## Forces

- **The owner's box is the target that matters.** It is Home edition and runs
  non-elevated, and real repos live under `D:\Git`. Anything that needs admin rights
  must need them once, at setup, not per run.
- **`dotnet build`/`test` must keep working at near-current speed**, including
  restore from the private feed (`nuget.config:9`, `:15-17`), which only the `Comms`
  package uses.
- **The Light lane's safety rests on the key being unreachable** (ADR-0023 D5;
  `GovernanceLaneOptions.cs:13-17`, `:22`; `ConfigurationExtensions.cs:49-51`). Today
  the gate is an operator assertion. It should become a host check.
- **Existing ledgers must keep verifying.** The key bytes cannot change.
- **Proportionality.** This is a single-owner research runtime. The boundary has to
  defeat a prompt-injected agent writing repo code. It does not have to defeat a
  kernel exploit.

## Non-goals

- **Making test results truthful against adversarial code under test.** Test code
  and the test runner share a process tree. A repo logger, runsettings, or an
  `AfterTargets="VSTest"` step can forge the TRX before the process exits, under any
  option. Only a runner outside the run identity could attest results. Hidden
  reference tests and L2 cover truthfulness. See the residual risks.
- **A network boundary.** Run code can still reach `localhost` (AQueen on 5000, Comms
  on 5113) and the internet in Options A and B.
- **Isolating the in-process action handlers** (`read_file`, `edit_file`). They run as
  the host and already resolve links on the real path (`FileEditing.cs:91`).
- **Rotating the HMAC key or re-signing old ledgers.**

## Options considered

### Option A — dedicated low-privilege local user (CHOSEN)

**Approach.** A standard local account (working name `aqueen-run`) is created once by
an admin. It is hidden from the sign-in screen, denied RDP and "log on as a batch
job", and keeps "log on locally", which `CreateProcessWithLogonW` requires. The host
holds the account's random password in its host-only store (Phase 2). Every
agent-executed command is launched as that user, suspended. The host assigns it to
the run's job, then resumes it. A scheduled-task runner was considered and rejected:
it cannot pass a per-run working dir or capture stdout without a broker process, and
it needs batch logon, which is exactly the escape route this option denies.

- **Dev box.** Feasible on Home. `CreateProcessWithLogonW` works from a non-elevated
  caller. It cannot run from LocalSystem, which does not matter while the host runs
  as the owner. Spike items: the window-station and desktop ACL that the API
  requires, and the 1024-char command-line cap.
- **App Service.** Not available (Linux). The nearest equivalent is a second uid via
  `setpriv`, and only if the container runs as root, which needs confirmation.
- **Build/test cost.** The toolchain runs unmodified under a normal profile. The run
  user gets its own NuGet cache: cold on the first run, warm afterwards, and kept
  apart from the owner's cache, so the owner's builds can no longer be poisoned.
  **Feed auth.** The owner's `NuGet.Config` password is DPAPI-user-encrypted and will
  not decrypt for another user. Resolved by owner decision 2: the host restores, the
  run builds offline, and the run user holds no credential.
- **Startup latency.** Expect tens to hundreds of ms per command for logon and job
  assignment, and seconds for the first profile load. Measure this in the Phase 3
  spike. Build servers are disabled per command, which costs some warm-build time.
- **What run code can still reach.** Anything Authenticated Users, Users or Everyone
  can reach: Program Files, public folders, the network and localhost ports. The FS
  boundary is an inherited deny-write ACE for this user only on `D:\Git`. The
  Authenticated Users ACE itself is not modified. Each allowed working root gets an
  explicit allow. That allow is nearer than the inherited deny, so it wins. The
  owner's own access is unchanged. **Accepted risk (owner decision 6):**
  Authenticated-Users:Modify is *explicit* on `D:\` and inherited by everything on the
  volume, so outside `D:\Git` a run user can still replace binaries the owner launches
  (`D:\tools\llama.cpp`, `D:\Ollama`). The setup script's read-only audit reports it.
- **Trade-off:** one admin-time machine change (an account plus ACLs) and a host-side
  pre-run restore buy a real SID boundary with the toolchain unmodified.

### Option B — same user, restricted token + Low IL, or AppContainer (RULED OUT)

**B1, restricted token at Low integrity.** No admin, no password, near-zero latency.
Mandatory integrity blocks **write-up** (run tree, HKCU, host files) and blocks
reading the host process's memory. It does **not** block read-up. Run code still
reads the whole owner profile (feed PAT, `~/.claude` credentials, Comms config) unless
every secret file carries a NO_READ_UP label, which is a leaky allowlist. The
toolchain's writes to `%LOCALAPPDATA%`, `%APPDATA%`, the NuGet cache and `%TEMP%` would
have to be redirected to Low-labelled dirs.

**B2, AppContainer.** Deny-by-default on reads too, so it is the strongest boundary
without a new account. But `dotnet test` under AppContainer is unproven. vstest talks
to testhost over loopback sockets, MSBuild uses named pipes, and NuGet needs a network
capability. App Service: not available.

- **Trade-off:** B1 gives up the read boundary to avoid a new account. B2 swaps the
  account for a high-risk toolchain spike.
- **Verdict:** ruled out as the primary. B1 does not close (a) for secrets beyond the
  HMAC key. B2's compatibility risk is the project's biggest unknown, with no fallback
  inside the option. Reconsider B2 only if Option A's account turns out to be
  unacceptable on the owner's box.

### Option C — container per run (RUNNER-UP)

**Approach.** Each run gets a container. Only the working dir and a scratch dir are
mounted. The network is open for restore and can be closed for tests. Stopping the
container kills the whole tree.

- **Dev box.** No Windows Sandbox on Home. It is also single-instance and has no host
  software, so the SDK would be reinstalled every launch. Windows containers need
  Pro. That leaves **Linux containers via Docker Desktop on WSL2**. Repos that target
  `net*-windows` fail, and bind-mounted `D:\` through WSL2 makes `dotnet build`
  markedly slower (needs measurement). Docker Desktop becomes a hard dependency of
  every run.
- **App Service.** Containers cannot run inside App Service. The only cloud form is
  offloading run code to a per-run Azure Container Apps job or ACI. That is new
  infrastructure and spend (a stop rule, so it needs its own ADR).
- **Build/test cost.** Restore needs the PAT inside the container, the same exposure
  as A. The NuGet cache lives in a named volume. Container start is about 1–3 s warm
  (estimate).
- **What run code can still reach.** Only its mounts and whatever network the policy
  allows. This is the strongest option.
- **Trade-off:** the strongest boundary, paid for with Linux-only builds, slow mounts
  and a heavy runtime dependency on the primary box.
- **Verdict:** runner-up. It is the path if App Service becomes live. It is not
  worth its cost on the dev box.

### Feasibility at a glance

| | A: local user | B1: Low IL | B2: AppContainer | C: container |
|---|---|---|---|---|
| Owner's box (Win 11 Home) | yes, one-time admin | yes | spike | Linux/WSL2 only |
| App Service (Linux) | no (uid analog, unconfirmed) | no | no | only as cloud job offload |
| `dotnet` toolchain | unmodified | redirect writable dirs | unproven | Linux SDK image |
| Feed auth | none: host pre-run restore, offline build | owner's (exposed) | must be granted | injected |
| Per-command latency | ~10²ms (measure) | ~0 | ~0 | ~1–3 s |
| Reads owner profile / HKCU | no | **yes** | no | no |
| Writes run tree | no (host-only dir) | no | no | no |
| Reads host memory | no | no | no | no |

## Decision

### D1. One launcher for every agent-executed command

Every spawn that executes repo-controlled code goes through a single launcher seam:
run_tests, verify and baseline runs, criterion commands, the known-tests lister,
reference tests and the Claude CLI delegate. The host's own `git` goes through it
too, minus the identity switch. No call site creates a process directly. The launcher
owns identity (D3), environment (scrub plus the scratch redirects), job (D2), bounds
and output capture. The point is to enforce isolation in one place, and to let a
regression test assert that no other spawn site exists.

### D2. Process lifetime: a kill-on-close job object per command

- Each command runs in a fresh job with kill-on-job-close and no breakaway allowed.
  The process is created **suspended**, assigned to the job, then resumed, so it
  cannot spawn anything before it is contained. Whether a `CreateProcessWithLogonW`
  child accepts assignment to the host's job (nested jobs, Windows 8 and later) is a
  Phase 3 spike item.
- The job is closed on **every** exit path: normal exit, timeout, cancel, and host
  crash (the handle closes with the process). The tree dies every time, not only on
  timeout as today.
- `run_tests` gets a bound. The unbounded path goes away.
- Build servers are disabled per command (MSBuild node reuse, the MSBuild server, the
  shared compiler), because each command's job kills them anyway.
- On Linux the launcher falls back to a new session plus process-group kill. That is
  weaker, and the ADR records it as such.
- **Limit.** A job contains children the process creates. Same-user code can still
  launch a process *outside* the job through the Task Scheduler, WMI or COM servers.
  Phase 1 closes accidental and cooperative detachment. Deliberate escape closes in
  Phase 3, because the run user has no batch-logon right and the escape test suite
  (D6) must fail.

### D3. The secret move

- **Local store: DPAPI CurrentUser scope, in a file under the host's profile, ACL'd to
  the host SID only.** Chosen over DPAPI LocalMachine scope plus ACL because user
  scope gives two locks. A blob that leaks to `aqueen-run` (an ACL mistake, a backup
  copy) still does not decrypt, while a machine-scope blob decrypts for any local
  account and leaves the ACL as the only barrier. Windows Credential Manager was
  rejected: it is the same user-scoped protection without file-ACL control, and it
  is awkward to read from a future service identity. The same store holds the
  `aqueen-run` password, which is why Phase 2 precedes Phase 3.
- **App Service: Key Vault fetched at runtime with the managed identity,** never as an
  app-setting reference, because those become environment variables. The scrub also
  removes `IDENTITY_ENDPOINT` / `IDENTITY_HEADER` / `MSI_*`. This adds the Azure SDK
  as a runtime dependency, which is a stop rule, so it is **deferred until App
  Service is a real target** (owner decision 4: not this quarter). The scrub additions ship in Phase 2
  regardless.
- **The key never lives in an environment variable in strict mode.** `ISecretProvider`
  resolves the ledger key from the store. The env-var provider stays as an explicit
  fallback for tests and CI, logs a startup warning, and is **refused** whenever
  `RunCodeIsolationAttested` is set.
- **Migration.** An operator command reads the current HKCU value and writes it into
  the store. It then proves the store returns the same bytes by re-verifying the
  newest existing chained ledger with the stored key. Only after that does it delete
  the HKCU variable. `run-local.ps1` stops reading HKCU and stops injecting the key
  into the host's environment. `tools/bench/judge-replay/AB800/run-replay.ps1:3`
  moves to the store too.
- **Backward compatibility.** The key bytes are unchanged, so every existing chain and
  every re-derived sample verifies as before, with no re-signing. A host that finds
  no store entry but does find the HKCU variable fails with the migration
  instruction. It does not silently fall back.

### D4. Filesystem boundary: who owns what

| Asset | Host identity | Run identity (after Phase 3) | Run code today |
|---|---|---|---|
| Ledger HMAC key, `aqueen-run` password (host-only store) | read | **none** | read (HKCU, host env, host memory) |
| Run tree: ledger, `journal.jsonl`, `outcome.json`, `acceptance-audit.json`, `compile-shadow.json`, `progress.json`, blobs, `model-calls.jsonl` | read/write, in a host-only dir in the host profile | **none** | read/write |
| `memory/` store, run index DB | read/write, host-only | **none** | read/write |
| TRX staging (graded copy) | read/write, host-only | **none** | read/write (`%TEMP%`) |
| Per-command results dir | creates it; copies out after the job closes | write, during the command only | read/write |
| Working dir (in an allowed root) | read/write (action handlers) | read/write | read/write |
| `<workingDir>/.git` | read/write | **read only** (no planted hooks, fsmonitor or filters) | read/write |
| Per-run scratch (TEMP, TMP, DOTNET_CLI_HOME) | creates it, deletes it after the run | read/write | n/a (shares owner's) |
| Reference-test holdout roots | read (mirror source) | **none** | read |
| Other repos under `D:\Git`, Comms config | owner's | **none** (deny-write; no read on secrets) | read/write |
| NuGet package cache for runs | populates it (pre-run restore) | **read only**, offline | owner's (poisonable) |
| Feed credential | owner's | **none** (owner decision 2) | owner's |
| .NET SDK, Program Files | read | read | read |

- **The run root becomes an absolute, configured, host-only path,** defaulting under
  the host's local app-data rather than the repo-relative `"runs"`. The owner's
  profile ACL already excludes other users, so the run tree needs no edits to
  `D:\Git` ACLs. Existing `runs/` and `memory/` trees move once, offline. Whether the
  run index stores anything path-dependent needs confirmation before the move.
- **TRX.** The per-command results dir is the only path where run code writes
  something the host grades. The host reads the TRX only **after the job is closed**,
  from a host-only copy. That closes the detached-watcher rewrite. In-tree forgery
  remains, per the non-goals.
- **The host never interprets working-dir content as code.** The host's `git` runs
  with fsmonitor, hooks and external filters neutralised. Because `.git` is read-only
  to the run user, nothing can be planted there mid-run. The agent's own write tools
  are a second way in. `ProtectedPaths` covers only `aqueen-fixture.json`
  (`ProtectedPaths.cs:25`), so an editable glob of `**` lets `edit_file` write
  `.git/config`. Phase 3 adds `.git/` to the protected set.

### D5. What each option closes

Rows are the open items; cells show which phase closes each item under the chosen
plan (A), and whether the alternatives would.

| Open item | A (phased) | B1 | B2 | C |
|---|---|---|---|---|
| (a) key read | P2 + P3 | partial (needs NO_READ_UP labels) | yes | yes |
| (b) run-tree / TRX / audit / shadow writes | P3 | yes | yes | yes |
| (c) detached processes | P1 (accidental), P3 (deliberate) | P1 + partial | yes | yes |
| (d) repo MSBuild/loggers | contained P3, not prevented | contained | contained | contained |
| Keyed-sample prediction | P2 + P3 | partial | yes | yes |
| AB#849 forged journal entries | P3 (no write); signing = defence in depth | yes | yes | yes |
| AB#847 re-derived audit evidence | P3 makes persisted evidence trustworthy; AB#847 still does the persisting | same | same | same |
| TRX detached-watcher rewrite | P1 + D4 copy-after-close; P3 for deliberate escape | partial | yes | yes |
| TRX in-tree forgery (logger, runsettings, AfterTargets) | **open** (residual) | open | open | open |
| `RunCodeIsolationAttested` gate | P4: host-verified, replaces the bare assertion | n/a | n/a | n/a |
| Host re-entry via `.git` config | P3 (`.git` read-only plus hardened host git) | yes | yes | yes |
| App Service | not closed; gate stays false there | no | no | only via cloud offload |

### D6. Attestation becomes verification

`RunCodeIsolationAttested` stays as the operator's consent, but stops being enough on
its own. At startup, the host launches a canary through the same launcher, as the run
user and inside a job. The canary must **fail** each of these:

- read the key store;
- open the host process for memory read;
- write the run root;
- write `.git`;
- read a holdout root;
- create a scheduled task;
- spawn a process that outlives the job.

`LightLaneEnabled=true` then requires both the attestation and a passing self-test.
The self-test result is recorded in the host's startup log, and in the ledger at the
first Light-lane run.

## Phased plan (one PR per phase)

1. **Phase 1: the launcher seam plus job-object tree kill.** All agent-executed spawn
   sites move behind the launcher. Each command gets a suspended, assigned, resumed,
   kill-on-close job. The unbounded `run_tests` path goes away, and build servers are
   off. Verifiable: a test command that detaches a grandchild leaves nothing alive
   after it returns, a grandchild holding the output pipes no longer hangs the host,
   and a guard test finds no spawn outside the launcher. No machine change. Closes
   (c) for accidental and cooperative detachment, plus the post-exit TRX rewrite by
   same-user code that does not deliberately escape. Still pending: (a), (b),
   deliberate escape.
2. **Phase 2: the secret move.** The host-only DPAPI store, strict mode, the migration
   command with ledger re-verification, the `run-local.ps1` and bench-script changes,
   and the App Service scrub additions. Verifiable: after migration the HKCU variable
   is gone and existing ledgers verify. With `RunCodeIsolationAttested=true`, an
   env-sourced key fails startup. The key is no longer persisted for every process the
   owner runs, including other tools and sessions. Pending: same-user code can still
   reach it (see the framing correction).
3. **Phase 3: run identity plus filesystem boundary (Option A).** A setup script, run
   once as admin, creates `aqueen-run` with its logon rights and sets the `D:\Git`
   deny ACE and the allowed-root allows. The run tree and memory move to a host-only
   dir. The launcher starts commands as the run user, with per-run scratch, the
   results-dir copy-after-close, read-only `.git` (and `.git/` in the agent's
   protected paths), and hardened host git. The host restores the pre-run tree into
   the runs' package cache, and run commands build offline from it, read-only, with
   no feed credential (owner decision 2). Escalation is refused with the Light lane
   (owner decision 5). The setup script runs only after the owner confirms at
   execution time (owner decision 1). Verifiable: the D6 canary, run by
   hand, fails on every probe, and a real governed run on a private-feed repo passes
   end to end. Latency is measured against today. Before the PR, a one-day spike
   confirms job assignment for logon-launched children and the desktop-ACL
   requirement. If either fails, fall back to a small broker process that runs as
   the run user and launches the run code inside its own job.
4. **Phase 4: verified attestation and the Light-lane flip.** The D6 self-test is
   wired into startup validation next to the existing `GovernanceLanes` check. Once
   it lands, AB#849 (journal signing, reject duplicate keys) and AB#847 (persisted,
   chain-linked audit evidence) are fully effective. Either can land before this; it
   only makes them effective. Verifiable: `LightLaneEnabled=true` boots only when the
   canary fails all probes. App Service keeps the gate false until its own ADR.

Phases 1 and 2 are independent of each other and of the machine change. Phase 3
depends on Phase 2, because the run user's password lives in the store. Phase 4
depends on Phase 3.

### Phase 1 limitations (AB#845, as implemented)

**Phase 1 is tree-kill hygiene, not containment.** It makes sure that whatever a command
starts *the ordinary way* (as a descendant through `CreateProcess`, which is how build
servers, test hosts and stray helpers start) dies with the command. Code that runs as the
same user and *wants* to outlive the command has the following open escapes. Phase 3's
separate run user closes every one of them. Nothing before Phase 3 does.

- **A stolen job handle.** Same-user code can `OpenProcess` the host, then
  `DuplicateHandle` the job handle into itself. That lets it terminate the job early, or
  keep the job open past the host. Kill-on-close fires only when the last handle closes,
  so a duplicated handle held by a process outside the job keeps the tree alive. Assigning
  processes to the job, or reading its limits, needs only that handle.
- **Starting a process that is not a descendant.** None of these routes creates the
  process as a child of the command, so the job never sees it:
  - WMI `Win32_Process.Create` (the process is created by the WMI provider host);
  - `schtasks` / the Task Scheduler (created by the Task Scheduler service);
  - Shell COM `ShellExecute`, for example through `Shell.Application` (created by
    `explorer.exe`);
  - the HKCU `Run` key (the program starts at the next logon).
- **Linux: `setsid`.** The fallback kills the command's process group. A descendant that
  calls `setsid()` (or `setpgid`) leaves the group and is never signalled. A host crash
  does not reach the group either.

The guard test (`NoProcessIsStarted_OutsideTheLauncher`) keeps the *host's own* code from
using these routes: `Process`, `ProcessStartInfo`, `CreateProcess*`, `ShellExecute*`,
`System.Management` / `Win32_Process`, `Process` reached through reflection, and
`Microsoft.VisualBasic`'s `Interaction.Shell`, across every shipped project. It cannot
constrain repo code that the commands run.

### Phase 2 (AB#845, as implemented)

- **Store.** `DpapiHostSecretStore`: one DPAPI CurrentUser blob per secret under
  `%LOCALAPPDATA%\AQueen\secrets`. The directory and each file carry a protected ACL that
  grants only the host user, so the inherited Authenticated Users ACE does not apply. The
  secret name is the DPAPI entropy, so a blob renamed to another secret does not decrypt.
  DPAPI is called through P/Invoke, so no package was added. The store is Windows-only;
  elsewhere it is empty, and the environment fallback applies (App Service stays
  unattested, owner decision 4).
- **Resolution.** `HostSecretProvider` is the registered `ISecretProvider`. The ledger key
  comes from the store first. The environment variable is the fallback, refused under
  `RunCodeIsolationAttested`. The model API key is unchanged.
- **Startup.** With `RunCodeIsolationAttested=true`, `LedgerKeySourceStartupGuard` fails
  startup when the key is in the host's environment, persisted in the User or Machine
  environment scope, or missing from the store. Without it,
  an environment-sourced key still works, with a warning to migrate. **This deviates from
  D3's "fails with the migration instruction":** an unattested host warns and does not
  fail, so the owner's box keeps running until the owner runs the migration. Strict mode
  fails.
- **Migration.** `scripts/migrate-ledger-key.ps1` runs `AQueenApp ledger-key migrate`. It
  stores the key, re-verifies every chained ledger, not one picked by write time, with the key read back from the
  store, and only then deletes the HKCU variable. A failure deletes nothing and rolls back a
  store entry it created. It is idempotent. `-Init` generates a key straight into the store
  on a new host, and is refused when any key or chained ledger exists.
- **Scripts.** Once the store holds the key, `run-local.ps1` neither reads HKCU nor injects
  the key, and removes the variable from the host's environment. Before migration it
  still injects the key, with a warning. The bench replay script no longer reads HKCU.
- **Not in this phase.** The scrub additions (`IDENTITY_*`, `MSI_*`) shipped earlier with
  AB#850. The `aqueen-run` password goes into the same store in Phase 3. **Same-user code
  can still decrypt the store** and read the key from host memory (framing correction);
  Phase 3 closes that.

## Consequences

- **Positive.** The Light-lane prerequisite becomes checkable, not asserted. One spawn
  seam replaces the five separate copies of the process machinery. The owner's NuGet cache and
  other repos stop being writable by agent code. The key stops sitting in HKCU for
  every process on the box.
- **Negative.** A one-time admin setup on each dev box, a host-side pre-run restore, a
  data move of `runs/` and `memory/`, measurable per-command latency, and colder
  builds without build servers. App Service gets no isolation from this ADR.
- **Residual risks (accepted).**
  - TRX in-tree forgery by repo loggers, runsettings or build targets: mitigated
    by hidden reference tests and L2, not by isolation.
  - Run code can reach localhost services: the AQueen API and Comms. Mitigated by
    their own auth; a network boundary is a non-goal.
  - The host's pre-run restore evaluates the repo's MSBuild as the host. It is
    limited to the unwritten pre-run tree (owner decision 2).
  - The Claude CLI delegate runs as the owner, job-contained only. It is never
    enabled together with the Light lane (owner decision 5).

## Risks

- **`CreateProcessWithLogonW` children resist job assignment, or need a desktop ACL
  the host cannot grant non-elevated.** Mitigation: the Phase 3 spike runs before any
  production change, with the broker fallback.
- **The `D:\Git` deny ACE breaks an allowed-root case**, for example a working dir
  reached through a junction. Mitigation: the setup script verifies with the same
  real-path rules as `WorkingDirPolicy`, and the canary probes a sibling repo.
- **Moving the run tree orphans index rows.** Mitigation: confirm what the index
  stores first, and keep the move a separate, reversible script step.
- **Build latency regresses past tolerance.** Mitigation: Phase 3 measures it. Build
  servers could come back inside the run user's job if the cold cost dominates.

## Open questions (resolved 2026-10-23)

All five were answered by the owner. See "Owner decisions" at the top.

1. Run account and `D:\Git` deny ACE: approved, with confirmation again at Phase 3
   execution time.
2. Feed auth: no PAT for run code. Host pre-run restore, offline build, in-run
   private-feed restore refused.
3. `runs/` and `memory/` move once, offline, to a host-only folder under local
   app-data: approved.
4. App Service: not a target this quarter. The attestation flag stays false there,
   and it gets its own ADR later.
5. Claude CLI delegate: owner identity, job-contained, and escalation forced off
   with the Light lane.