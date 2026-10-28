#requires -Version 7.0
<#
.SYNOPSIS
    Starts (or stops) one AQueen bench host. Bench hosts MUST be started through this launcher.

.DESCRIPTION
    The host runs the built AQueenApp.dll with its own port and its own working directory
    (-HostDir holds runs\, memory\ and aqueen.db), so arms never share state and the live host on
    :5000 is never touched. It gets the bench environment from bench-host.ps1: CommsClient on a
    dead endpoint (ask_owner safe-pauses at once, nothing reaches the owner), the inbox consumer
    off, inherited Comms__/CommsClient__/InboxConsumer__ variables cleared. -BenchNonIsolated
    turns the Light lane on with the --bench-non-isolated host switch (Development only; the host
    itself then refuses live Comms). The ledger HMAC key is read from the User env var and placed
    in the child's environment only for the start; it is never printed.

    Start:  ./start-bench-host.ps1 -Port 5101 -HostDir D:\bench\aprime\host
    Light:  ./start-bench-host.ps1 -Port 5103 -HostDir D:\bench\lane\host -BenchNonIsolated
    Stop:   ./start-bench-host.ps1 -Stop -HostDir D:\bench\aprime\host
    Then:   ./run-bench.ps1 -ApiBase http://localhost:5101 -RunsRoot D:\bench\aprime\host\runs `
                -MemoryStorePath D:\bench\aprime\host\memory\store.jsonl ...
#>
[CmdletBinding(DefaultParameterSetName = 'Start')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Start')][int] $Port,
    [Parameter(Mandatory)][string] $HostDir,
    [Parameter(ParameterSetName = 'Start')][ValidateSet('ollama', 'llamacpp')][string] $Provider = 'ollama',
    [Parameter(ParameterSetName = 'Start')][string] $Model = 'qwen2.5-coder:14b',
    [Parameter(ParameterSetName = 'Start')][string] $Configuration = 'Debug',
    # Extra KEY=VALUE host settings (e.g. LlamaCppSettings__BaseUrl=http://localhost:8080). Comms
    # and inbox keys are refused.
    [Parameter(ParameterSetName = 'Start')][string[]] $ExtraEnv,
    [Parameter(ParameterSetName = 'Start')][switch] $BenchNonIsolated,
    [Parameter(ParameterSetName = 'Start')][string] $HostCommsUrl = 'http://127.0.0.1:9',
    [Parameter(ParameterSetName = 'Start')][string] $LiveCommsUrl = 'http://localhost:5113',
    [Parameter(ParameterSetName = 'Start')][switch] $AllowLiveComms,
    [Parameter(ParameterSetName = 'Start')][int] $HealthTimeoutSec = 180,
    [Parameter(Mandatory, ParameterSetName = 'Stop')][switch] $Stop
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'bench-host.ps1')
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$pidFile = Join-Path $HostDir 'host.pid'

if ($Stop) {
    # Stops only the process this launcher recorded, and only if it is still an AQueenApp host.
    if (-not (Test-Path -LiteralPath $pidFile)) { throw "No host.pid under $HostDir; nothing this launcher started." }
    $hostPid = [int](Get-Content -LiteralPath $pidFile -Raw)
    $p = Get-CimInstance Win32_Process -Filter "ProcessId=$hostPid" -ErrorAction SilentlyContinue
    if ($p -and [string]$p.CommandLine -like '*AQueenApp.dll*') {
        Stop-Process -Id $hostPid -Force
        Write-Host "Stopped bench host pid $hostPid."
    } else {
        Write-Host "Bench host pid $hostPid is no longer running (or is not an AQueenApp host); nothing stopped."
    }
    Remove-Item -LiteralPath $pidFile -Force
    return
}

$spec = Get-BenchHostLaunchSpec -Port $Port -HostDir $HostDir -RepoRoot $repoRoot -Provider $Provider -Model $Model `
    -Configuration $Configuration -ExtraEnv $ExtraEnv -BenchNonIsolated:$BenchNonIsolated `
    -CommsUrl $HostCommsUrl -LiveCommsUrl $LiveCommsUrl -AllowLiveComms:$AllowLiveComms
$dll = $spec.Arguments[0]
if (-not (Test-Path -LiteralPath $dll)) { throw "Build output missing: $dll (dotnet build -c $Configuration first)." }
$answers = $false; try { $null = Invoke-WebRequest -Uri "$($spec.ApiBase)/health" -TimeoutSec 3 -SkipHttpErrorCheck; $answers = $true } catch { }
if ($answers) { throw "Something already answers on $($spec.ApiBase); refusing to start." }
New-Item -ItemType Directory -Force -Path $HostDir | Out-Null

$names = @($spec.Environment.Keys) + 'AQUEEN_LEDGER_HMAC_KEY'
$previous = @{}; foreach ($n in $names) { $previous[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
$proc = $null
try {
    foreach ($n in $spec.Environment.Keys) { [Environment]::SetEnvironmentVariable($n, $spec.Environment[$n], 'Process') }
    $key = [Environment]::GetEnvironmentVariable('AQUEEN_LEDGER_HMAC_KEY', 'User')
    if (-not [string]::IsNullOrWhiteSpace($key)) { [Environment]::SetEnvironmentVariable('AQUEEN_LEDGER_HMAC_KEY', $key, 'Process') }
    $key = $null
    $quoted = @($spec.Arguments | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } })
    $proc = Start-Process -FilePath 'dotnet' -ArgumentList $quoted -WorkingDirectory $HostDir -NoNewWindow -PassThru `
        -RedirectStandardOutput (Join-Path $HostDir 'host.out.log') -RedirectStandardError (Join-Path $HostDir 'host.err.log')
    $null = $proc.Handle
}
finally {
    foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $previous[$n], 'Process') }
}
Set-Content -LiteralPath $pidFile -Value $proc.Id

$deadline = (Get-Date).AddSeconds($HealthTimeoutSec)
while ($true) {
    try { if ((Invoke-RestMethod -Uri "$($spec.ApiBase)/health" -TimeoutSec 3) -eq 'Healthy') { break } } catch { }
    if ($proc.HasExited) { Remove-Item -LiteralPath $pidFile -Force; throw "Bench host exited during startup (code $($proc.ExitCode)); see $HostDir\host.*.log" }
    if ((Get-Date) -gt $deadline) { throw "Bench host pid $($proc.Id) not healthy within $HealthTimeoutSec s; stop it with -Stop -HostDir $HostDir." }
    Start-Sleep -Seconds 2
}
Write-Host ("Bench host pid {0} on {1} (Light lane: {2}; Comms: {3})" -f $proc.Id, $spec.ApiBase, [bool]$BenchNonIsolated, $HostCommsUrl) -ForegroundColor Cyan
Write-Host ("ApiBase: {0}" -f $spec.ApiBase) -ForegroundColor Green
Write-Host ("run-bench.ps1 args: -ApiBase {0} -RunsRoot {1} -MemoryStorePath {2} -HostCommsUrl {3}" -f `
    $spec.ApiBase, (Join-Path $HostDir 'runs'), (Join-Path $HostDir 'memory\store.jsonl'), $HostCommsUrl) -ForegroundColor Green
[pscustomobject]@{ Pid = $proc.Id; ApiBase = $spec.ApiBase; HostDir = $HostDir; RunsRoot = Join-Path $HostDir 'runs'; MemoryStorePath = Join-Path $HostDir 'memory\store.jsonl'; HostCommsUrl = $HostCommsUrl }
