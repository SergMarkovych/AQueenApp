#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for the AB#766 (ADR-0022 Phase 3) compiler shadow bench helpers. No
    Pester dependency: exits non-zero on any mismatch.

.DESCRIPTION
    Covers the additive row columns read from compile-shadow.json, the shadow/run cost
    split over GET /api/runs/{id}/agents, and the per-config parity / clarify / refuse
    summary metrics.ps1 reports.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compile-shadow.ps1')

$failures = 0
function Assert-Equal {
    param($Expected, $Actual, [string] $Name)
    if ($Expected -eq $Actual) {
        Write-Host ("  PASS  {0}" -f $Name) -ForegroundColor Green
    } else {
        Write-Host ("  FAIL  {0}: expected '{1}', got '{2}'" -f $Name, $Expected, $Actual) -ForegroundColor Red
        $script:failures++
    }
}

function New-Agents {
    param([string] $Total, [string] $Shadow)
    $agents = @([pscustomobject]@{ actorId = 'ide-ant'; cost = [pscustomobject]@{ currency = 'USD'; amount = '0.30' } })
    if ($Shadow) { $agents += [pscustomobject]@{ actorId = 'compiler-shadow'; cost = [pscustomobject]@{ currency = 'USD'; amount = $Shadow } } }
    [pscustomobject]@{ agents = $agents; totals = [pscustomobject]@{ cost = [pscustomobject]@{ currency = 'USD'; amount = $Total } } }
}

function New-Row {
    param([string] $Status, $Parity, [string] $Code, $ShadowCost)
    $row = [ordered]@{ config = 'c'; compileShadowStatus = $Status; compileShadowParity = $Parity; compileShadowRefusalCode = $Code; shadowCostUsd = $ShadowCost }
    [pscustomobject]$row
}

# --- cost split ---
$split = Get-RunCostSplit -Agents (New-Agents -Total '0.30')
Assert-Equal 0.30 $split.costUsd 'no shadow actor -> costUsd is the total (Off unchanged)'
Assert-Equal $null $split.shadowCostUsd 'no shadow actor -> shadowCostUsd null'

$split = Get-RunCostSplit -Agents (New-Agents -Total '0.42' -Shadow '0.12')
Assert-Equal 0.30 ([math]::Round($split.costUsd, 6)) 'shadow spend is taken out of costUsd'
Assert-Equal 0.12 $split.shadowCostUsd 'shadow spend reported on its own'

$split = Get-RunCostSplit -Agents ([pscustomobject]@{ agents = @(); totals = [pscustomobject]@{ cost = [pscustomobject]@{ currency = 'EUR'; amount = '1' } } })
Assert-Equal $null $split.costUsd 'non-USD total -> n/a, never a fabricated $0'

$split = Get-RunCostSplit -Agents (New-Agents -Total '0.42' -Shadow 'abc')
Assert-Equal $null $split.costUsd 'unparseable shadow cost -> run cost n/a rather than over-counted'

# --- row fields ---
$fields = Get-CompileShadowRowFields -Record $null
Assert-Equal 6 $fields.Count 'six additive shadow columns'
Assert-Equal $true (@($fields.Values | Where-Object { $null -ne $_ }).Count -eq 0) 'no record -> every shadow column null'

$record = '{"status":"compiled","parity":false,"differences":["criteria: [] vs [fileUnchanged:tests/**]"],"modelCalls":1}' | ConvertFrom-Json
$fields = Get-CompileShadowRowFields -Record $record
Assert-Equal 'compiled' $fields.compileShadowStatus 'status copied'
Assert-Equal $false $fields.compileShadowParity 'parity false kept as false, not null'
Assert-Equal 1 @($fields.compileShadowDifferences).Count 'differences copied'
Assert-Equal $null $fields.compileShadowRefusalCode 'absent refusal code -> null'
Assert-Equal 1 $fields.compileShadowModelCalls 'model calls copied'

$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("aqueen-shadow-" + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path (Join-Path $tmp 'RUN1') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $tmp 'RUN1/compile-shadow.json') -Value '{"schemaVersion":1,"runId":"RUN1","status":"refused","parity":false,"refusalCode":"governance_weakening"}' -Encoding utf8
    Assert-Equal 'refused' (Read-CompileShadowRecord -RunsRoot $tmp -RunId 'RUN1').status 'record read from runs/<runId>/compile-shadow.json'
    Assert-Equal $null (Read-CompileShadowRecord -RunsRoot $tmp -RunId 'RUN2') 'missing file -> null (Off / APrime)'
    Set-Content -LiteralPath (Join-Path $tmp 'RUN1/compile-shadow.json') -Value '{"schemaVersion":1,"runId":"OTHER","status":"compiled","parity":true}' -Encoding utf8
    Assert-Equal $null (Read-CompileShadowRecord -RunsRoot $tmp -RunId 'RUN1' -WarningAction SilentlyContinue) 'record naming another run -> rejected'
    Set-Content -LiteralPath (Join-Path $tmp 'RUN1/compile-shadow.json') -Value '{"runId":"RUN1","status":"compiled","parity":true}' -Encoding utf8
    Assert-Equal $null (Read-CompileShadowRecord -RunsRoot $tmp -RunId 'RUN1' -WarningAction SilentlyContinue) 'record without schemaVersion -> rejected'
    Set-Content -LiteralPath (Join-Path $tmp 'RUN1/compile-shadow.json') -Value '{"schemaVersion":2,"runId":"RUN1","status":"compiled","parity":true}' -Encoding utf8
    Assert-Equal $null (Read-CompileShadowRecord -RunsRoot $tmp -RunId 'RUN1' -WarningAction SilentlyContinue) 'unknown schemaVersion -> rejected'
    Set-Content -LiteralPath (Join-Path $tmp 'RUN1/compile-shadow.json') -Value '{"status":' -Encoding utf8
    Assert-Equal $null (Read-CompileShadowRecord -RunsRoot $tmp -RunId 'RUN1') 'torn file -> null, never a driver error'
} finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

# --- driver timeout ---
Assert-Equal 600 (Get-DriverRunTimeoutSec -PerRunTimeoutSec 600 -CompilerMode 'Off' -RunMode 'Governed' -ShadowTimeoutSec 120) 'Off -> timeout unchanged'
Assert-Equal 720 (Get-DriverRunTimeoutSec -PerRunTimeoutSec 600 -CompilerMode 'Shadow' -RunMode 'Governed' -ShadowTimeoutSec 120) 'Shadow Governed -> + ShadowTimeoutSec'
Assert-Equal 600 (Get-DriverRunTimeoutSec -PerRunTimeoutSec 600 -CompilerMode 'Shadow' -RunMode 'APrime' -ShadowTimeoutSec 120) 'APrime is never compiled -> unchanged'

# --- summary ---
$rows = @(
    (New-Row 'compiled' $true $null 0.01),
    (New-Row 'compiled' $false $null 0.02),
    (New-Row 'clarify' $false $null 0.01),
    (New-Row 'refused' $false 'governance_weakening' 0.0),
    (New-Row 'timed_out' $null $null 0.03),
    [pscustomobject]@{ config = 'c'; costUsd = 0.3 }
)
$s = Get-CompileShadowSummary -Rows $rows
Assert-Equal 5 $s.ShadowRuns 'rows without a shadow status are not shadow runs'
Assert-Equal 4 $s.Outcomes 'outcomes = compiled + clarify + refused'
Assert-Equal 1 $s.Parity 'parity counts only compiled-and-identical'
Assert-Equal 25.0 $s.ParityRate 'parity rate over outcomes'
Assert-Equal 25.0 $s.ClarifyRate 'clarify rate over outcomes'
Assert-Equal 25.0 $s.RefuseRate 'refuse rate over outcomes'
Assert-Equal 1 $s.NoOutcome 'timed out counted apart'
Assert-Equal 'governance_weakening:1' ($s.RefusalCodes -join ',') 'refusal codes tallied'
Assert-Equal 5 $s.ShadowCostsUsd.Count 'shadow costs collected for the median'

$empty = Get-CompileShadowSummary -Rows @([pscustomobject]@{ config = 'c' })
Assert-Equal 0 $empty.ShadowRuns 'an Off batch has no shadow runs'
Assert-Equal $null $empty.ParityRate 'no outcomes -> rate n/a, not 0%'

if ($failures -gt 0) {
    Write-Host ("{0} assertion(s) failed." -f $failures) -ForegroundColor Red
    exit 1
}
Write-Host 'All compile-shadow assertions passed.' -ForegroundColor Green
