# Runbook: AB#845 Phase 3 spike (ADR-0024 run-code isolation)

This runbook takes the owner through the one-day spike that ADR-0024 Phase 3 requires before
the Phase 3 PR. The spike creates the hidden run account, applies the `D:\Git` filesystem
boundary, and then builds and tests a sample fixture **as the run user**. It answers the
ADR's open spike items:

- whether a `CreateProcessWithLogonW` child accepts the host's kill-on-close job;
- the desktop/window-station ACL;
- the 1024-char command-line cap;
- per-command latency;
- that the boundary holds when seen from the run user's side.

Every step changes the machine (an account, local policy, ACLs, a firewall rule). **The
owner runs them, by hand, in the order below** (owner decision 1: confirm at execution time).
Each setup script prints its full plan first and then asks before each change
(`ConfirmImpact = High`). Answer `Y` per change, or `A` for all. You can always run it
with `-WhatIf` first.

Scripts: `scripts/isolation/`.

| Script | What it changes | Shell |
|---|---|---|
| `new-run-user.ps1` | local account `aqueen-run`, Users group, UserList (hidden), deny RDP/batch/network/service logon; password into the host-only store | elevated, **your own account** |
| `set-fs-boundary.ps1` | deny-write ACE for the run user on the volume root `D:\` and on `D:\Git`; host-only `runs/` + `memory/` under `%LOCALAPPDATA%\AQueen`; interim deny on the repo `runs/`+`memory/`; files-only deny on the Comms dev config folder; run package cache `C:\ProgramData\AQueen` (run user read-only); scratch root `D:\Git\_aqueen-run-scratch` | elevated, your own account |
| `block-imds.ps1` | outbound firewall block to 169.254.169.254 for the run user's SID | elevated |
| `spike-check.ps1` | per-run scratch dir + grant (deleted afterwards); first logon of `aqueen-run` creates its profile | **normal (non-elevated)** |

Tests for the planning/parsing logic: `pwsh -NoProfile -File scripts/isolation/isolation.Tests.ps1`.

## 0. Prerequisite: Phase 2 migration

On 2026-10-27, `%LOCALAPPDATA%\AQueen\secrets` did **not exist** on MYSERVER. Every
`-WhatIf` run reports this. `new-run-user.ps1` stores the run-user password in that store
and refuses to run without it (Phase 3 depends on Phase 2). From a normal shell:

```powershell
cd D:\Git\AQueenApp
./scripts/migrate-ledger-key.ps1
```

Expected: `Migrated: ...` (or `AlreadyMigrated`), after which the directory exists.

## 1. Run account (elevated)

Open **PowerShell 7 → Run as administrator** while signed in as yourself. Don't use
another admin account: the password store is your DPAPI CurrentUser scope.

```powershell
cd D:\Git\AQueenApp
./scripts/isolation/new-run-user.ps1 -WhatIf     # review
./scripts/isolation/new-run-user.ps1             # Y per change
```

Expected: 7 `[CHANGE ]` items (create, Users, hidden, four deny rights), then
`Converged: re-reading the state finds nothing left to change.` A second run shows
everything `[PRESENT]`. That is the idempotency check, and it also test-logs-on with the
stored password.

## 2. Filesystem boundary (elevated, same shell)

```powershell
./scripts/isolation/set-fs-boundary.ps1 -WhatIf
./scripts/isolation/set-fs-boundary.ps1
```

Expected:

- The audit block prints `icacls D:\Git` with `Authenticated Users:(I)(M)` and
  `(I)(OI)(CI)(IO)(M)`, then `Finding: CONFIRMED`, and a second finding: the grant is
  **explicit on `D:\`**, so the whole volume (`D:\tools`, `D:\Ollama`, ...) is writable
  by the run user.
- The volume-root item runs `icacls "D:\" /deny "*<sid>:(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)" /C`
  for the run user only. The Authenticated Users ACE is never modified. It propagates
  across the **whole D: volume**, which can take a long time on a large volume. Access
  errors under `System Volume Information` and `$RECYCLE.BIN` are expected and
  tolerated; any other icacls error stops the script. This extends owner decision 1
  (which named `D:\Git`), so answer the prompt for this item deliberately.
- The `D:\Git` deny item runs `icacls "D:\Git" /deny "*<sid>:(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)"`.
  It propagates to every file under `D:\Git` and **can take several minutes**. The deny
  leaves out `SYNCHRONIZE` on purpose, because icacls' `W` shorthand would break reads.
- `Propagation sampling: N sample(s) ...`, then `Converged`, followed by `icacls D:\Git`
  with the new `(OI)(CI)(DENY)(...)` line for `aqueen-run` at the top. The convergence
  check samples a few branches 4 levels deep. A child without the inherited deny (for
  example after Ctrl+C mid-propagation) shows up as a `RepairPropagation` change and
  `NOT converged`. Re-run the script and it re-issues the deny.
- The Comms dev config deny now sits on `D:\Git\Comms\CommsApp` as `(OI)(IO)(NP)(F)`
  (files directly in that folder, not the folder itself, not subfolders). An editor that
  replaces `appsettings.Development.json` on save still produces a denied file.
- **Identity guard:** every setup script shows `[BLOCKED] identity guard: ...` and
  applies nothing if the target is not a user SID (S-1-5-21-...), is you, is in
  Administrators, or is an existing account without the AQueen Description marker.

What it does **not** do:

- **The one-time move of `runs/` and `memory/`.** That is owner decision 3, a separate
  offline step that follows the confirmation of what the run index stores. Until the move,
  the repo-relative `AQueenApp\AQueenApp\runs` and `memory` get a full deny for the run
  user.
- **Other volumes.** Only the volume of `D:\Git` is covered. Check `icacls C:\` and
  any other data drive the same way if run code could reach them.
- **`runs/` dirs of other worktrees** (`D:\Git\_wt\*\AQueenApp\runs`). They get only the
  `D:\Git` deny-write, so the run user can still read them.

## 3. IMDS block (elevated)

```powershell
./scripts/isolation/block-imds.ps1
```

Expected: one rule `AQueen-RunUser-Block-IMDS`, then `Converged.` It changes nothing
off-Azure. Close the elevated shell afterwards.

## 4. The spike (normal shell)

```powershell
cd D:\Git\AQueenApp
./scripts/isolation/spike-check.ps1
```

It prints the preflight (all `[ OK ]`), the per-run grant plan and every command line it
launches. Then it runs, which takes about 1–3 minutes (the first logon creates the
`aqueen-run` profile). It ends with a table like this:

```
RESULT  GROUP    CHECK                                                     EXPECTED   OBSERVED
PASS    launch   ProfileEnv : CreateProcessWithLogonW as run user          started    started
PASS    spike    ProfileEnv : logon child accepts the host's kill-on-close job  assigned   assigned
PASS    spike    desktop/window-station access for the logon child ...     no 0xC0000142  no 0xC0000142
PASS    spike    longest command line vs the 1024-char cap                 <= 1024    353
INFO    spike    logon+create latency, first launch (profile load)         measure    ... ms
INFO    spike    logon+create latency, later launches (median)             measure    ... ms
PASS    probe    probes ran as the run user                                S-1-5-...  S-1-5-...
PASS    hkcu     owner HKCU hive : HKEY_USERS\S-1-5-21-...-1002            Denied     Denied
PASS    dpapi    read host secret blob : ...\AQUEEN_RUN_USER_PASSWORD.dpapi Denied     Denied
PASS    write    create file outside scratch : D:\                         Denied     Denied
PASS    write    create file outside scratch : D:\tools                    Denied     Denied
PASS    write    create file outside scratch : D:\Git                      Denied     Denied
PASS    write    create file in own run dir (control) : D:\Git\_aqueen-...  Allowed    Allowed
PASS    git      create file in .git (hook plant) : ...\.git               Denied     Denied
PASS    runs     list host-only runs/ : C:\Users\sergm\AppData\Local\...    Denied     Denied
PASS    cache    write run NuGet cache (poisoning) : C:\ProgramData\...    Denied     Denied
INFO    network  TCP connect to IMDS :80 : 169.254.169.254                Denied     Unreachable | Denied
PASS    offline  offline build from the run cache (--source <empty dir>)   exit 0     exit 0
PASS    offline  offline test (--no-build)                                 exit 0     exit 0
PASS    offline  package added mid-run fails offline, no online fallback   exit != 0 + NU1101  exit 1 + NU110x
PASS    offline  host pre-restore finished before the first run-user action true       True
Overall: PASS  (...)
```

Exit code 0 means every required row passed; 1 means at least one FAIL or INCONCLUSIVE.
The script deletes the run dir afterwards (`-KeepScratch` keeps it) and writes a JSON
report to `%TEMP%\aqueen-ab845p3-spike-<ts>.json`.

### Reading a failure

| Row / symptom | Meaning | Next step |
|---|---|---|
| `CreateProcessWithLogonW` Win32 error 1326 | stored password does not match | re-run `new-run-user.ps1` (it resets) |
| Win32 error 1385 | logon type not granted | check that `aqueen-run` is in Users and has no `SeDenyInteractiveLogonRight` |
| Win32 error 1058 | Secondary Logon service disabled | `Get-Service seclogon` must not be Disabled |
| `logon child accepts ... job` FAIL `(terminated before resume)` | **spike item failed**. The child was killed while still suspended, so no run code ran outside a job; the spike stops there. | ADR fallback: a broker process running as the run user that owns the job |
| desktop row FAIL (0xC0000142) | **spike item failed**: no desktop access | same broker fallback, or an explicit desktop ACL |
| any `Denied` probe shows `Allowed` | boundary hole | send the table; nothing is merged before it is closed |
| `INCONCLUSIVE` (NotFound) | target missing (for example the owner hive not loaded) | re-run while signed in |
| offline build FAIL | look at `logs.build.log` in the JSON | usually a package the pre-restore did not fetch |
| IMDS `Unreachable` | the rule did not apply as a WFP block for this SID, or step 3 was skipped | INFO only off-Azure |

## 5. What to send back

1. The full console output of `spike-check.ps1`: the preflight plus the table.
2. The JSON report (`%TEMP%\aqueen-ab845p3-spike-*.json`). It holds no secret: no password
   and no key, only paths, exit codes, timings and logs.
3. `icacls D:\Git` after step 2.
4. Any `NOT converged` line from steps 1–3.

## Revert (reverse order, elevated)

```powershell
./scripts/isolation/block-imds.ps1 -Revert
./scripts/isolation/set-fs-boundary.ps1 -Revert
./scripts/isolation/new-run-user.ps1 -Uninstall
```

- `set-fs-boundary.ps1 -Revert` removes only the explicit ACEs for `aqueen-run`: on
  `D:\Git`, the repo `runs/` and `memory/`, the Comms config, the cache root and any
  leftover scratch run dir. It removes the scratch root if it is empty. It leaves
  `%LOCALAPPDATA%\AQueen\runs`, `memory` and `C:\ProgramData\AQueen` in place; they grant
  the run user nothing afterwards. Delete them by hand if you want them gone.
- `set-fs-boundary.ps1 -Revert` on the volume root removes exactly the run user's deny ACE
  (`icacls "D:\" /remove:d "*<sid>" /C`). The revert is sampled like the apply: a child
  that still carries a stale inherited deny is a `RepairPropagation` change, so an
  interrupted revert never reports `Converged`. If that repair is itself interrupted
  between its temporary `/grant ...(RX)` and `/remove:g`, the next revert sees the
  explicit run-user Allow on `D:\` / `D:\Git` and removes it (`RemoveStrandedGrant`),
  so `-Uninstall` is not held Blocked by it.
- The sampler skips children with inheritance disabled (protected DACL) and junctions.
  Those never receive the deny by design and are listed by the audit instead, so they
  cannot cause an endless `RepairPropagation`.
- `-GitRoot` must be a fully qualified path (`D:\Git`). `\Git`, `D:Git` and `Git` are
  rejected at parameter binding.
- `new-run-user.ps1 -Uninstall` removes the user rights (so local policy keeps no orphaned
  SID), the profile, the account, the UserList value and the stored password. It is
  **BLOCKED** while the IMDS rule exists or while `D:\` / `D:\Git` still carry an explicit
  ACE for the SID, so the order above is enforced. If the account is already gone, pass
  its SID: `set-fs-boundary.ps1 -Revert -RunUserSid S-1-5-21-...`.

## Not in this spike

These belong to the Phase 3 PR:

- launcher identity support;
- hardened host git, and `.git/` in `ProtectedPaths`;
- copy-after-close for the TRX;
- the escalation and Light-lane startup check;
- the `runs/` and `memory/` data move.

The D6 canary itself is Phase 4.
