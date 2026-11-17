# Machine setup from scratch (dev + CI agent)

Use this when you set up a new or wiped Windows PC to build AQueenApp, run its tests, manage Azure DevOps work items, and host its CI. Do the steps in order. Each step ends with a check.

**Rule: no Windows services.** Neither AQueenApp nor the CI agent runs as a Windows service. The agent is a foreground `run.cmd` window that you start when you want CI.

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

## 6. CI agent (`AQUEEN-LOCAL`, no Windows service)

CI (`azure-pipelines.yml`) runs only on the self-hosted agent `AQUEEN-LOCAL` in the `Default` pool. While the agent is off, CI runs wait in the queue. They don't fail.

**6a. A token with the right scope.** Go to https://dev.azure.com/sandbox-mydev/_usersSettings/tokens, signed in as myaitesting2026. Create (or **Regenerate**) a token with:
- **Organization:** `sandbox-mydev`
- **Scopes:** Show all scopes, then **Agent Pools: Read & manage**

The token is used once, during registration. The agent doesn't need it afterwards.

**6b. Get the agent** (only if `C:\agents\aqueen` doesn't exist). In Azure DevOps, open Project settings, then Agent pools, then **Default**, then **New agent**. Pick **Windows**, download the zip, and unzip it into `C:\agents\aqueen`.

**6c. Register.** Run this in PowerShell in `C:\agents\aqueen`, not as admin:

```powershell
$pat = Read-Host 'Paste token'      # right-click to paste, then Enter
$pat.Length                          # must be 84 (older tokens: 52), not 0
.\config.cmd --unattended --url https://dev.azure.com/sandbox-mydev --auth pat --token $pat --pool Default --agent AQUEEN-LOCAL --replace
```

It should end with `Successfully replaced the agent` (or `added`) and `Settings Saved.` Do **not** add `--runAsService`.

If you are re-registering over an old, broken setup, move the old files aside first: `mkdir old-config; move .agent,.credentials,.credentials_rsaparams old-config`.

**6d. Start it whenever you want CI:**

```powershell
C:\agents\aqueen\run.cmd
```

Leave that window open. Closing it, or rebooting, stops CI until you run it again.

**Check:** `az pipelines agent list --pool-id 1 --query "[].{name:name,status:status}" -o table` shows `AQUEEN-LOCAL  online`.

### If registration says `VS30063: You are not authorized`

Test the token in the same window:

```powershell
$h = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes(":$pat")) }
(Invoke-RestMethod "https://dev.azure.com/sandbox-mydev/_apis/connectionData" -Headers $h).authenticatedUser.providerDisplayName
(Invoke-WebRequest "https://dev.azure.com/sandbox-mydev/_apis/distributedtask/pools?api-version=7.1" -UseBasicParsing -Headers $h).StatusCode
```

| What you see | Meaning | Fix |
|---|---|---|
| `$pat.Length` is 0, or the pools call returns **203** | The paste didn't land. Azure DevOps answers 203 with its sign-in page. | Run `Read-Host` again and paste with right-click |
| A name prints, but the pools call returns **401** | The token is valid but lacks **Agent Pools**. The `ReadAndWrite` tokens only cover Packaging and Work Items. | Use or regenerate the token that has Agent Pools: Read & manage |
| The connectionData call itself returns **401** | Wrong account or wrong organization on the token | Check the account (myaitesting2026) and the Organization field (`sandbox-mydev`) |
| Pools returns **200** | The token is good | Run `config.cmd` again |

### If `run.cmd` fails with "Not enough memory resources" or a `CryptographicException`

**Start it from a normal PowerShell or Windows Terminal window.** Don't start it from a terminal built into another app, such as the Terminal panel in the Claude desktop app. That environment blocks what the agent needs:
- `run.cmd` fails with `Not enough memory resources are available to process this command`.
- `Agent.Listener.exe run` fails with `CryptographicException: The specified procedure could not be found` at `CapiHelper.GetDefaultProvider`, while reading `.credentials_rsaparams`.

Both errors appeared on MYSERVER on 2026-11-17, with fresh credentials, when the agent was started from the Claude Terminal panel.

If you get a `CryptographicException` in a normal window too, the saved credentials were written by another Windows account (for example the old NETWORK SERVICE service). Register again (6c), moving the old files aside first.
