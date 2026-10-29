#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for bench-host.ps1 (AB#715): a bench host never reaches the owner's live
    Comms. No Pester dependency; exits non-zero on any mismatch.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'bench-host.ps1')

$failures = 0
function Assert-Equal {
    param($Expected, $Actual, [string] $Name)
    if ($Expected -eq $Actual) { Write-Host ("  PASS  {0}" -f $Name) -ForegroundColor Green }
    else { Write-Host ("  FAIL  {0}: expected '{1}', got '{2}'" -f $Name, $Expected, $Actual) -ForegroundColor Red; $script:failures++ }
}
function Assert-True { param([bool] $Cond, [string] $Name) Assert-Equal $true $Cond $Name }
function Assert-Throws {
    param([scriptblock] $Block, [string] $Like, [string] $Name)
    try { & $Block; Assert-True $false "$Name (did not throw)" }
    catch { Assert-True ($_.Exception.Message -like $Like) "$Name ($($_.Exception.Message.Substring(0, [Math]::Min(80, $_.Exception.Message.Length))))" }
}

Write-Host 'live Comms detection' -ForegroundColor Cyan
foreach ($u in 'http://localhost:5113', 'http://127.0.0.1:5113/', 'https://LOCALHOST:5113/api', 'http://[::1]:5113') {
    Assert-True (Test-LiveCommsUrl -Url $u) "$u is live Comms"
}
Assert-True (Test-LiveCommsUrl -Url 'http://comms.internal:8443' -LiveCommsUrl 'http://comms.internal:8443/') 'a URL matching the configured live Comms URL is live'
Assert-True (-not (Test-LiveCommsUrl -Url 'http://127.0.0.1:9')) 'the dead endpoint is not live'
Assert-True (-not (Test-LiveCommsUrl -Url 'http://localhost:5114')) 'another local port is not live'

Write-Host 'preflight' -ForegroundColor Cyan
Assert-Throws { Assert-BenchCommsSafe -CommsUrl 'http://localhost:5113' } '*live Comms*-AllowLiveComms*' 'preflight with :5113 refuses'
Assert-Throws { Assert-BenchCommsSafe -CommsUrl 'http://comms.internal:8443' -LiveCommsUrl 'http://comms.internal:8443' } '*live Comms*' 'preflight with the configured live URL refuses'
Assert-Throws { Assert-BenchCommsSafe -CommsUrl '' } '*Comms URL*' 'preflight with no Comms URL refuses'
$warned = @()
Assert-BenchCommsSafe -CommsUrl 'http://localhost:5113' -AllowLiveComms -WarningVariable warned -WarningAction SilentlyContinue
Assert-True ([string]($warned -join ' ') -like '*LIVE Comms*page the owner*') '-AllowLiveComms passes with a loud warning'
Assert-BenchCommsSafe -CommsUrl (Get-BenchDeadCommsUrl)
Assert-True $true 'preflight with the dead endpoint passes'

Write-Host 'bench host environment' -ForegroundColor Cyan
$names = 'CommsClient__ApiKey', 'InboxConsumer__ChannelId', 'Comms__ApiKey', 'ASPNETCORE_CommsClient__BaseAddress', 'InboxConsumer__Enabled'
$saved = @{}; foreach ($n in $names) { $saved[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
try {
    [Environment]::SetEnvironmentVariable('CommsClient__ApiKey', 'live-admin-key', 'Process')
    [Environment]::SetEnvironmentVariable('InboxConsumer__ChannelId', 'approvals', 'Process')
    [Environment]::SetEnvironmentVariable('Comms__ApiKey', 'x', 'Process')
    [Environment]::SetEnvironmentVariable('ASPNETCORE_CommsClient__BaseAddress', 'http://localhost:5113', 'Process')
    [Environment]::SetEnvironmentVariable('InboxConsumer__Enabled', 'true', 'Process')
    $envMap = Get-BenchHostEnvironment
    Assert-Equal 'http://127.0.0.1:9' $envMap['CommsClient__BaseAddress'] 'default bench host Comms = the dead endpoint'
    Assert-Equal 'false' $envMap['InboxConsumer__Enabled'] 'inbox consumer disabled'
    Assert-True ($envMap.Contains('CommsClient__ApiKey') -and $envMap['CommsClient__ApiKey'] -ne 'live-admin-key') 'inherited live Comms key replaced'
    Assert-True ($envMap.Contains('InboxConsumer__ChannelId') -and $null -eq $envMap['InboxConsumer__ChannelId']) 'inherited InboxConsumer__* cleared'
    Assert-True ($envMap.Contains('Comms__ApiKey') -and $null -eq $envMap['Comms__ApiKey']) 'inherited Comms__* cleared'
    Assert-True ($envMap.Contains('ASPNETCORE_CommsClient__BaseAddress') -and $null -eq $envMap['ASPNETCORE_CommsClient__BaseAddress']) 'prefixed CommsClient override cleared'
    Assert-Throws { Get-BenchHostEnvironment -CommsUrl 'http://localhost:5113' } '*live Comms*' 'host env with :5113 refuses'
    $live = Get-BenchHostEnvironment -CommsUrl 'http://localhost:5113' -AllowLiveComms -WarningAction SilentlyContinue
    Assert-Equal 'http://localhost:5113' $live['CommsClient__BaseAddress'] '-AllowLiveComms is the only way to point at live Comms'
    Assert-Equal 'false' $live['InboxConsumer__Enabled'] 'inbox consumer stays off even with -AllowLiveComms'
}
finally {
    foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $saved[$n], 'Process') }
}

Write-Host 'launcher spec (start-bench-host.ps1)' -ForegroundColor Cyan
$spec = Get-BenchHostLaunchSpec -Port 5101 -HostDir 'C:\b\aprime\host' -RepoRoot 'C:\repo'
Assert-Equal 'http://127.0.0.1:9' $spec.Environment['CommsClient__BaseAddress'] 'default launch: Comms on the dead endpoint'
Assert-Equal 'false' $spec.Environment['InboxConsumer__Enabled'] 'default launch: inbox consumer off'
Assert-Equal 'Development' $spec.Environment['ASPNETCORE_ENVIRONMENT'] 'bench host runs Development'
Assert-Equal 'Data Source=C:\b\aprime\host\aqueen.db' $spec.Environment['ConnectionStrings__Default'] 'own DB under the host dir'
Assert-Equal 'false' $spec.Environment['GovernanceLanes__LightLaneEnabled'] 'Light lane off by default'
Assert-True (-not ($spec.Arguments -contains '--bench-non-isolated')) 'no bench switch by default'
Assert-Equal 'http://localhost:5101' $spec.Arguments[2] 'own port'
$light = Get-BenchHostLaunchSpec -Port 5103 -HostDir 'C:\b\lane\host' -RepoRoot 'C:\repo' -BenchNonIsolated
Assert-True ($light.Arguments -contains '--bench-non-isolated') '-BenchNonIsolated passes the host switch'
Assert-Equal 'true' $light.Environment['GovernanceLanes__LightLaneEnabled'] '-BenchNonIsolated turns the Light lane on'
Assert-True (-not $light.Environment.Contains('GovernanceLanes__BenchNonIsolatedOverride')) 'the override is never an env var'
Assert-Throws { Get-BenchHostLaunchSpec -Port 5101 -HostDir 'C:\b' -RepoRoot 'C:\repo' -CommsUrl 'http://localhost:5113' } '*live Comms*' 'launcher with :5113 refuses'
Assert-Throws { Get-BenchHostLaunchSpec -Port 5101 -HostDir 'C:\b' -RepoRoot 'C:\repo' -ExtraEnv 'CommsClient__BaseAddress=http://localhost:5113' } '*may not set CommsClient__BaseAddress*' 'Comms URL cannot be smuggled in through -ExtraEnv'
Assert-Throws { Get-BenchHostLaunchSpec -Port 5101 -HostDir 'C:\b' -RepoRoot 'C:\repo' -ExtraEnv 'InboxConsumer__Enabled=true' } '*may not set InboxConsumer__Enabled*' 'inbox cannot be enabled through -ExtraEnv'
Assert-Throws { Get-BenchHostLaunchSpec -Port 5101 -HostDir 'C:\b' -RepoRoot 'C:\repo' -ExtraEnv 'GovernanceLanes__BenchNonIsolatedOverride=true' } '*use -BenchNonIsolated*' 'removed override key refused in -ExtraEnv'
$x = Get-BenchHostLaunchSpec -Port 5101 -HostDir 'C:\b' -RepoRoot 'C:\repo' -Provider llamacpp -Model qwen3-8b-spec -ExtraEnv 'LlamaCppSettings__BaseUrl=http://localhost:8080'
Assert-Equal 'http://localhost:8080' $x.Environment['LlamaCppSettings__BaseUrl'] 'other host settings pass through -ExtraEnv'
Assert-Equal 'qwen3-8b-spec' $x.Environment['LlamaCppSettings__ModelLabel'] 'llamacpp model label'

Write-Host 'live host detection (ApiBase)' -ForegroundColor Cyan
foreach ($u in 'http://localhost:5000', 'http://127.0.0.1:5000/', 'http://[::1]:5000') {
    Assert-True (Test-LiveHostUrl -Url $u) "$u is the live host"
}
Assert-True (Test-LiveHostUrl -Url 'http://myserver:7000' -LiveHostUrl 'http://myserver:7000/') 'a URL matching the configured live host URL is live'
Assert-True (-not (Test-LiveHostUrl -Url 'http://localhost:5101')) 'a bench port is not the live host'
Assert-Throws { Assert-BenchApiBaseSafe -ApiBase 'http://localhost:5000' } '*LIVE host*-AllowLiveHost*' 'ApiBase :5000 refuses'
Assert-Throws { Assert-BenchApiBaseSafe -ApiBase '' } '*ApiBase*' 'empty ApiBase refuses'
$warned = @()
Assert-BenchApiBaseSafe -ApiBase 'http://localhost:5000' -AllowLiveHost -WarningVariable warned -WarningAction SilentlyContinue
Assert-True ([string]($warned -join ' ') -like '*LIVE host*') '-AllowLiveHost passes with a loud warning'
Assert-BenchApiBaseSafe -ApiBase 'http://localhost:5101'
Assert-True $true 'a bench host ApiBase passes'
foreach ($u in 'http://192.168.1.20:5101', 'https://bench.example:5101', 'http://localhost.evil.example:5101', 'http://user@localhost:5101', 'ftp://localhost:5101') {
    Assert-Throws { Assert-BenchApiBaseSafe -ApiBase $u } '*not a loopback URL*' "AB#862: non-loopback ApiBase $u refuses"
}
foreach ($u in 'http://127.0.0.1:5101', 'https://localhost:5101', 'http://[::1]:5101') {
    Assert-BenchApiBaseSafe -ApiBase $u
    Assert-True $true "AB#862: loopback ApiBase $u passes"
}

Write-Host 'run-bench preflight' -ForegroundColor Cyan
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("aqueen-715-comms-" + [guid]::NewGuid())
try {
    $out = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'run-bench.ps1') -Config preflight -Trials 1 -Fixtures SampleProject `
        -ApiBase 'http://127.0.0.1:9' -ResultsRoot $tmp -HostCommsUrl 'http://localhost:5113' 2>&1 | Out-String)
    Assert-True ($LASTEXITCODE -ne 0) 'run-bench exits non-zero when the host uses live Comms'
    Assert-True ($out -match 'live Comms') 'run-bench names the live Comms refusal'
    Assert-True (-not ($out -match 'API not reachable')) 'refused at preflight, before any API call'
    Assert-True (-not (Test-Path -LiteralPath $tmp) -or @(Get-ChildItem -LiteralPath $tmp -Recurse -Filter results.jsonl).Count -eq 0) 'no batch written'
    $ok = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'run-bench.ps1') -Config preflight -Trials 1 -Fixtures SampleProject `
        -ApiBase 'http://127.0.0.1:9' -ResultsRoot $tmp 2>&1 | Out-String)
    Assert-True ($ok -match 'API not reachable') 'default (dead endpoint) passes the Comms preflight and reaches the API check'

    # -ApiBase has no default: omitting it fails (non-interactive, so no prompt) before any API call.
    $noApi = (& pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'run-bench.ps1') -Config preflight -Trials 1 -Fixtures SampleProject `
        -ResultsRoot $tmp 2>&1 | Out-String)
    Assert-True ($LASTEXITCODE -ne 0) 'run-bench without -ApiBase exits non-zero'
    Assert-True ($noApi -match 'ApiBase') 'run-bench without -ApiBase names the missing parameter'
    Assert-True (-not ($noApi -match 'API not reachable')) 'no -ApiBase: nothing is called'

    $live = (& pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'run-bench.ps1') -Config preflight -Trials 1 -Fixtures SampleProject `
        -ApiBase 'http://localhost:5000' -ResultsRoot $tmp 2>&1 | Out-String)
    Assert-True ($LASTEXITCODE -ne 0) 'run-bench with -ApiBase :5000 exits non-zero'
    Assert-True ($live -match 'LIVE host') 'run-bench names the live host refusal'
    Assert-True (-not ($live -match 'API not reachable')) ':5000 refused at preflight, before any API call'
    Assert-True (-not (Test-Path -LiteralPath $tmp) -or @(Get-ChildItem -LiteralPath $tmp -Recurse -Filter results.jsonl).Count -eq 0) 'no batch written for the live host'

    $liveOk = (& pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'run-bench.ps1') -Config preflight -Trials 1 -Fixtures SampleProject `
        -ApiBase 'http://127.0.0.1:9' -LiveHostUrl 'http://127.0.0.1:9' -AllowLiveHost -ResultsRoot $tmp 2>&1 | Out-String)
    Assert-True ($liveOk -match 'LIVE host' -and $liveOk -match 'API not reachable') '-AllowLiveHost warns and proceeds to the API check'
}
finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
if ($failures -gt 0) { Write-Host ("FAILED: {0} assertion(s)" -f $failures) -ForegroundColor Red; exit 1 }
Write-Host 'ALL PASS' -ForegroundColor Green
exit 0
