# Machine setup from scratch

Use this when you set up a new or wiped Windows PC to build AQueenApp, run its tests and manage Azure DevOps work items. Do the steps in order. Each step ends with a check.

**Rule: nothing runs in the background.** No Windows services, no CI agent, no scheduled jobs on this PC for these apps. Nothing here installs or starts one.

## 1. Tools

| Tool | Install | Check (in a **new** shell) |
|---|---|---|
| Git for Windows | `winget install Git.Git` | `git --version` |
| PowerShell 7 | `winget install Microsoft.PowerShell` | `pwsh -v` |
| .NET 10 SDK | `winget install Microsoft.DotNet.SDK.10` | `dotnet --list-sdks` shows `10.x` |
| Azure CLI | `winget install Microsoft.AzureCLI` | `az version` |
| GitHub CLI (optional) | `winget install GitHub.cli` | `gh --version` |

Installers update PATH only for shells opened **after** the install. If a tool reports "not recognized", open a new window. If that doesn't help, check these locations: the SDK is at `C:\Program Files\dotnet` and `az` is at `C:\Program Files\Microsoft SDKs\Azure\CLI2\wbin`.

## 2. Norton: make `az` trust it (skip if Norton is not installed)

Norton Web/Mail Shield inspects HTTPS by re-signing it with its own root certificate. Windows trusts that root, but `az` (Python) uses its own certificate list. Without this step `az` fails with `SSL: CERTIFICATE_VERIFY_FAILED`. The fix is a copy of az's list with Norton's root added:

```powershell
$certifi = 'C:\Program Files\Microsoft SDKs\Azure\CLI2\Lib\site-packages\certifi\cacert.pem'
$norton  = Get-ChildItem Cert:\LocalMachine\Root | Where-Object Subject -like '*Norton Web/Mail Shield Root*' | Select-Object -First 1
$pem     = "# Norton Web/Mail Shield Root`n-----BEGIN CERTIFICATE-----`n" + [Convert]::ToBase64String($norton.RawData, 'InsertLineBreaks') + "`n-----END CERTIFICATE-----`n"
$bundle  = "$env:USERPROFILE\.azure\ca-bundle-with-norton.pem"
New-Item -ItemType Directory -Force (Split-Path $bundle) | Out-Null
(Get-Content $certifi -Raw) + "`n" + $pem | Set-Content $bundle -Encoding ascii
[Environment]::SetEnvironmentVariable('REQUESTS_CA_BUNDLE', $bundle, 'User')
```

Open a new shell. **Check:** `az devops project show --project Apps --org https://dev.azure.com/sandbox-mydev --query name -o tsv` prints `Apps` (after step 3).

Rebuild the bundle after an `az` upgrade (the bundle is a copy of az's list) and whenever Norton is reinstalled or replaces its root certificate.

## 3. Sign in to Azure / Azure DevOps

Sign in as **myaitesting2026**, the account that owns the `sandbox-mydev` organization. Use device code. The default browser sign-in skips the MFA step this tenant requires (`AADSTS50076`).

```powershell
az login --use-device-code --tenant f2a64342-af16-4720-9b22-08e5829d8981 --allow-no-subscriptions
az devops configure --defaults organization=https://dev.azure.com/sandbox-mydev project=Apps
```

The first command prints a code and a URL. Open the URL, enter the code, and sign in as myaitesting2026.

**Check:** `az boards work-item show --id 914 --query id -o tsv` prints `914`.

## 4. Build and test

```powershell
git clone https://github.com/SergMarkovych/AQueenApp.git D:\Git\AQueenApp
cd D:\Git\AQueenApp
dotnet build AQueenApp.slnx -p:NuGetAudit=false
dotnet test AQueenApp.slnx -p:NuGetAudit=false
```

The `Comms` package comes from the private `myaitesting2026` Azure Artifacts feed. `-p:NuGetAudit=false` lets the build use a cached copy when the feed is unreachable. On a brand-new PC, nothing is cached yet, so the first restore must reach the feed. That needs a PAT with **Packaging (Read)**, set up through the Azure Artifacts credential provider.

**Check:** the test run ends with `Failed: 0`.

## 5. Secrets this machine needs

Never put secret values in git, in this file or in a chat.

- **Ledger HMAC key** (governed runs fail without it): see `local-hitl-loop.md` section 6. On a brand-new PC, run `./scripts/migrate-ledger-key.ps1 -Init`.
- **`COMMS_API_KEY`** (User env var, for the Claude Code approval gate): see `D:\Git\.claude\CLAUDE.md`, under comms-approval-gate.

**Check:** `pwsh -NoProfile -File D:\Git\.claude\hooks\setup-ledger-check.ps1` lists every manual step still missing on this machine.

## 6. CI: no build agent on this PC

By choice, this PC runs no Azure Pipelines agent, not even a foreground `run.cmd`. `azure-pipelines.yml` still targets the self-hosted pool (`Default`, agent `AQUEEN-LOCAL`), so its runs wait in the queue and never start. That's expected, not a failure.

**How a PR gets merged instead:** run the full suite on the PR's head commit (step 4), and merge only when it ends with `Failed: 0`. Record the result in the PR description.

**If you want CI back later, without anything on this PC:** use Microsoft-hosted agents. Set each job's `pool` in `azure-pipelines.yml` back to `vmImage: 'windows-latest'`. A private project gets no free hosted minutes until Microsoft grants them (request form, takes days), otherwise it needs a paid parallel job.

**Clean-up of an old agent** (only if `C:\agents\aqueen` exists from before): delete that folder. You can also remove `AQUEEN-LOCAL` from Project settings > Agent pools > Default > Agents.
