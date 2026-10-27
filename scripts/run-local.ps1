#Requires -Version 7.0
<#
.SYNOPSIS
    One-command local bring-up of the Telegram loop: Comms (5113) + AQueen (5000).

.DESCRIPTION
    1. Starts Comms through its own run-local.ps1 (or reuses one already healthy on
       -CommsPort) and waits for /health.
    2. Builds AQueenApp and starts it on -AQueenUrl with the inbox consumer enabled,
       wired to that Comms, and waits for /health.
    3. Waits; Ctrl+C stops AQueen and the Comms instance this script started.

    Secrets are never printed: the Comms admin key is read at runtime from
    <CommsRepo>/CommsApp/appsettings.Development.json (Comms:ApiKey) and placed in the
    environment only for the AQueen child process start, then restored, so it does
    not linger in the calling shell.

    Ledger HMAC key (ADR-0024 D3): once the host-only store holds it
    (%LOCALAPPDATA%\AQueen\secrets, written by scripts/migrate-ledger-key.ps1), this
    script never reads the AQUEEN_LEDGER_HMAC_KEY User env var and removes the variable
    from the AQueen child's environment; the host reads the store itself. Before the
    migration it still injects the User env var, with a warning to migrate.

    Telegram usage and what comes back: .claude/runbooks/local-hitl-loop.md section 6.

.PARAMETER DefaultWorkingDir
    Repo the runs work in (InboxConsumer:DefaultWorkingDir). Required unless the
    InboxConsumer__DefaultWorkingDir env var is already set.

.PARAMETER AllowedWorkingRoots
    Directories runs may work in (RunWorkspace:AllowedWorkingRoots, AB#809): a run's
    working dir must be one of them or inside one, from the web UI, the API and
    Telegram alike. Each must be an existing directory. Default: the DefaultWorkingDir
    alone. Always set, so the guard is on for every run started through this script.

.PARAMETER ChannelId
    Comms channel AQueen replies on (InboxConsumer:ChannelId). Default 'approvals'.

.PARAMETER Provider
    claude-cli (default; model sonnet, 240s call timeout, $5 / 15 min run budget) or
    ollama (qwen2.5-coder:14b).

.EXAMPLE
    ./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo

.EXAMPLE
    ./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo -Provider ollama

.EXAMPLE
    ./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo -AllowedWorkingRoots D:/Git/SomeRepo, D:/Git/OtherRepo
#>
[CmdletBinding()]
param(
    [string]$DefaultWorkingDir = $env:InboxConsumer__DefaultWorkingDir,

    [string[]]$AllowedWorkingRoots,

    [string]$ChannelId = 'approvals',

    [ValidateSet('claude-cli', 'ollama')]
    [string]$Provider = 'claude-cli',

    [string]$CommsRepo = 'D:/Git/Comms',

    [int]$CommsPort = 5113,

    [string]$AQueenUrl = 'http://localhost:5000',

    [int]$HealthTimeoutSeconds = 180
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$aqueenProjectDir = Join-Path $repoRoot 'AQueenApp'
$aqueenProject = Join-Path $aqueenProjectDir 'AQueenApp.csproj'
$commsScript = Join-Path $CommsRepo 'run-local.ps1'
$commsSettings = Join-Path $CommsRepo 'CommsApp/appsettings.Development.json'
$commsBase = "http://localhost:$CommsPort"
$logDir = Join-Path ([System.IO.Path]::GetTempPath()) 'aqueen-run-local'

function Test-Healthy {
    param([string]$BaseUrl)
    try {
        $response = Invoke-WebRequest -Uri "$BaseUrl/health" -TimeoutSec 3 -SkipHttpErrorCheck
        return $response.StatusCode -eq 200
    }
    catch {
        return $false
    }
}

function Wait-Healthy {
    param([string]$BaseUrl, [string]$Name, [System.Diagnostics.Process]$Process)
    $deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($null -ne $Process -and $Process.HasExited) {
            throw "$Name exited before becoming healthy (exit code $($Process.ExitCode))."
        }
        if (Test-Healthy -BaseUrl $BaseUrl) {
            Write-Host "$Name healthy at $BaseUrl" -ForegroundColor Green
            return
        }
        Start-Sleep -Seconds 1
    }
    throw "$Name did not become healthy at $BaseUrl/health within $HealthTimeoutSeconds s."
}

function Stop-Tree {
    param([System.Diagnostics.Process]$Process, [string]$Name)
    if ($null -eq $Process -or $Process.HasExited) {
        return
    }
    # Ctrl+C reaches console-attached children too; give them a moment to exit cleanly.
    if (-not $Process.WaitForExit(5000)) {
        Write-Host "Stopping $Name (pid $($Process.Id))..." -ForegroundColor Yellow
        $Process.Kill($true)
    }
}

# PowerShell turns $null into '' for a .NET string argument, and
# SetEnvironmentVariable(name, '') leaves an EMPTY variable behind; a $null value must
# really remove it (an empty RunWorkspace root would fail startup validation).
function Set-ProcessEnv {
    param([string]$Name, [AllowNull()][string]$Value)
    if ([string]::IsNullOrEmpty($Value)) {
        Remove-Item -LiteralPath "env:$Name" -ErrorAction SilentlyContinue
    }
    else {
        [Environment]::SetEnvironmentVariable($Name, $Value, 'Process')
    }
}

# Reads Comms:ApiKey without ever writing it out. StrictMode-safe property walk.
function Get-CommsApiKey {
    if (-not (Test-Path -LiteralPath $commsSettings -PathType Leaf)) {
        throw "Comms settings not found: $commsSettings. Create it from appsettings.Development.example.json (runbook section 2)."
    }
    $settings = Get-Content -LiteralPath $commsSettings -Raw | ConvertFrom-Json
    $comms = $settings.PSObject.Properties['Comms']
    $apiKey = if ($null -ne $comms) { $comms.Value.PSObject.Properties['ApiKey'] } else { $null }
    if ($null -eq $apiKey -or [string]::IsNullOrWhiteSpace([string]$apiKey.Value)) {
        throw "Comms:ApiKey is missing or empty in $commsSettings."
    }
    return [string]$apiKey.Value
}

# --- Preflight (fail before starting anything) -------------------------------------
if ([string]::IsNullOrWhiteSpace($DefaultWorkingDir)) {
    throw 'DefaultWorkingDir is required: pass -DefaultWorkingDir <repo> or set InboxConsumer__DefaultWorkingDir.'
}
if (-not (Test-Path -LiteralPath $DefaultWorkingDir -PathType Container)) {
    throw "DefaultWorkingDir does not exist: $DefaultWorkingDir"
}
if ($null -eq $AllowedWorkingRoots -or $AllowedWorkingRoots.Count -eq 0) {
    $AllowedWorkingRoots = @($DefaultWorkingDir)
}
foreach ($root in $AllowedWorkingRoots) {
    if ([string]::IsNullOrWhiteSpace($root) -or -not [System.IO.Path]::IsPathFullyQualified($root)) {
        throw "AllowedWorkingRoots entry is not an absolute path: '$root'"
    }
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw "AllowedWorkingRoots entry does not exist: $root"
    }
}
if (-not (Test-Path -LiteralPath $commsScript -PathType Leaf)) {
    throw "Comms launcher not found: $commsScript"
}

$commsApiKey = Get-CommsApiKey

# ADR-0024 D3. With the key in the host-only store, nothing here reads it: the child gets
# the variable REMOVED ($null), so the host sources the key from the store only. Checking
# whether the HKCU value still exists reads its name, never its value.
$hmacKeyName = 'AQUEEN_LEDGER_HMAC_KEY'
$hmacKeyStore = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "AQueen/secrets/$hmacKeyName.dpapi"
$hmacKeyInUserEnv = (Get-Item -LiteralPath 'HKCU:\Environment').GetValueNames() -contains $hmacKeyName
$hmacKey = $null
if (Test-Path -LiteralPath $hmacKeyStore -PathType Leaf) {
    if ($hmacKeyInUserEnv) {
        Write-Warning "The ledger key is in the host-only store, but the $hmacKeyName User env var still exists. Run ./scripts/migrate-ledger-key.ps1 to delete it."
    }
}
else {
    $hmacKey = [Environment]::GetEnvironmentVariable($hmacKeyName, 'User')
    if ([string]::IsNullOrWhiteSpace($hmacKey)) {
        $hmacKey = [Environment]::GetEnvironmentVariable($hmacKeyName, 'Process')
    }
    if ([string]::IsNullOrWhiteSpace($hmacKey)) {
        throw "No ledger HMAC key: the host-only store ($hmacKeyStore) is empty and $hmacKeyName is not set. Runs fail closed without it. On a new host run ./scripts/migrate-ledger-key.ps1 -Init."
    }
    Write-Warning "The ledger key comes from the $hmacKeyName env var, which every process you run can read. Run ./scripts/migrate-ledger-key.ps1 to move it into the host-only store (ADR-0024)."
}

if (Test-Healthy -BaseUrl $AQueenUrl) {
    throw "Something is already answering at $AQueenUrl; stop it first."
}

$aqueenEnv = [ordered]@{
    'ASPNETCORE_ENVIRONMENT'           = 'Development'
    # Host-header allowlist (DNS-rebinding guard); mirrors appsettings.Development.json.
    'AllowedHosts'                     = 'localhost;127.0.0.1;[::1]'
    'InboxConsumer__Enabled'           = 'true'
    'InboxConsumer__ChannelId'         = $ChannelId
    'InboxConsumer__DefaultWorkingDir' = $DefaultWorkingDir
    'CommsClient__BaseAddress'         = $commsBase
    'CommsClient__ApiKey'              = $commsApiKey
    $hmacKeyName                       = $hmacKey
    'ModelGateway__Provider'           = $Provider
}
# Indexed array binding. Every inherited env var that could add a root (any index, the
# DOTNET_/ASPNETCORE_ prefixes, the colon form) is unset for the child start, so the
# environment carries exactly these roots. appsettings*.json entries still apply.
foreach ($inherited in @(Get-ChildItem -Path 'env:' | Where-Object { $_.Name -match '^(DOTNET_|ASPNETCORE_)?RunWorkspace(__|:)AllowedWorkingRoots' })) {
    $aqueenEnv[$inherited.Name] = $null
}
for ($i = 0; $i -lt $AllowedWorkingRoots.Count; $i++) {
    $aqueenEnv["RunWorkspace__AllowedWorkingRoots__$i"] = $AllowedWorkingRoots[$i]
}
if ($Provider -eq 'claude-cli') {
    $aqueenEnv['ClaudeCliSettings__Model'] = 'sonnet'
    $aqueenEnv['ClaudeCliSettings__TimeoutSeconds'] = '240'
    $aqueenEnv['ContractBudgets__CostBudgetUsd'] = '5'
    $aqueenEnv['ContractBudgets__TimeoutMinutes'] = '15'
}
else {
    $aqueenEnv['OllamaSettings__Model'] = 'qwen2.5-coder:14b'
}

$commsProcess = $null
$aqueenProcess = $null
$null = New-Item -ItemType Directory -Path $logDir -Force

try {
    # --- Build AQueen first so a compile error never leaves Comms running ----------
    Write-Host "Building $aqueenProject ..." -ForegroundColor Cyan
    # NuGetAudit off: the private feed's vulnerability endpoint fails here (NU1900 as error).
    & dotnet build $aqueenProject -c Debug --nologo -v minimal -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) {
        throw "AQueen build failed (exit $LASTEXITCODE)."
    }

    # --- Comms ---------------------------------------------------------------------
    if (Test-Healthy -BaseUrl $commsBase) {
        Write-Host "Comms already healthy at $commsBase; reusing it (it will NOT be stopped on exit)." -ForegroundColor Yellow
    }
    else {
        $commsOut = Join-Path $logDir 'comms.out.log'
        $commsErr = Join-Path $logDir 'comms.err.log'
        Write-Host "Starting Comms on $commsBase (logs: $commsOut)" -ForegroundColor Cyan
        $commsProcess = Start-Process -FilePath 'pwsh' `
            -ArgumentList @('-NoProfile', '-File', "`"$commsScript`"", '-Port', $CommsPort) `
            -WorkingDirectory $CommsRepo -NoNewWindow -PassThru `
            -RedirectStandardOutput $commsOut -RedirectStandardError $commsErr
        $null = $commsProcess.Handle
        Wait-Healthy -BaseUrl $commsBase -Name 'Comms' -Process $commsProcess
    }

    # --- AQueen: env only for the child start, then restored -----------------------
    $previousEnv = @{}
    foreach ($name in $aqueenEnv.Keys) {
        $previousEnv[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }
    try {
        foreach ($name in $aqueenEnv.Keys) {
            Set-ProcessEnv -Name $name -Value $aqueenEnv[$name]
        }
        Write-Host "Starting AQueen on $AQueenUrl (provider $Provider, channel '$ChannelId', working dir $DefaultWorkingDir, allowed roots $($AllowedWorkingRoots -join '; '))" -ForegroundColor Cyan
        $aqueenProcess = Start-Process -FilePath 'dotnet' `
            -ArgumentList @('run', '--project', "`"$aqueenProject`"", '-c', 'Debug', '--no-build', '--no-launch-profile', '--urls', $AQueenUrl) `
            -WorkingDirectory $aqueenProjectDir -NoNewWindow -PassThru
        $null = $aqueenProcess.Handle
    }
    finally {
        foreach ($name in $aqueenEnv.Keys) {
            Set-ProcessEnv -Name $name -Value $previousEnv[$name]
        }
        $commsApiKey = $null
        $hmacKey = $null
        $aqueenEnv = $null
    }

    Wait-Healthy -BaseUrl $AQueenUrl -Name 'AQueen' -Process $aqueenProcess

    Write-Host ''
    Write-Host 'Ready. In the Telegram chat for this channel send:' -ForegroundColor Green
    Write-Host '  /goal <what to do>          start a run (ack + a per-run topic)'
    Write-Host '  /answer <text>              answer a run question (send it inside the run topic)'
    Write-Host '  /control status | stop      inside a run topic; outside works when one run is active'
    Write-Host 'Ctrl+C here stops AQueen and the Comms instance started by this script.' -ForegroundColor Green

    while (-not $aqueenProcess.HasExited) {
        if ($null -ne $commsProcess -and $commsProcess.HasExited) {
            Write-Warning "Comms exited (code $($commsProcess.ExitCode)); see $logDir. Stopping AQueen."
            break
        }
        Start-Sleep -Milliseconds 500
    }
}
finally {
    Stop-Tree -Process $aqueenProcess -Name 'AQueen'
    Stop-Tree -Process $commsProcess -Name 'Comms'
}
