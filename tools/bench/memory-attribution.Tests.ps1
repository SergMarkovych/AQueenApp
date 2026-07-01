#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for the AB#745 memory-attribution tagger. No Pester dependency —
    exits non-zero on any mismatch so it runs as a plain CI/manual gate.

.DESCRIPTION
    Validates Get-MemoryFailureCause (step-4 tagger) and Add-PlantedMemorySeed (step-3
    seed hook) WITHOUT a model run, by synthesizing store.jsonl files:
      1. planted sentinel + a run event with conflictsWith=[sentinel]   -> 'memory'
      2. control run event with no conflictsWith                        -> 'unattributed'
      3. no plant active ($null PlantedEventId)                         -> 'unattributed'
      4. seed hook is idempotent (a second plant does not stack a line)
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'memory-attribution.ps1')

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

$sentinel = Get-PlantedMemorySentinelId
$runId    = '01J0000000RUN0000000000001'
$goal     = 'AB#745 M01: fix Increment so Increment(n) returns n+1.'
$tmp      = Join-Path ([System.IO.Path]::GetTempPath()) ("aqueen-745-tagger-" + [guid]::NewGuid())
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

try {
    # --- Case 1: planted + conflicting run event -> 'memory' ---
    $plantLine = New-PlantedMemoryLine -EventId $sentinel -SubjectGoal $goal -Kind 'decision' `
        -Reason 'AB#745 planted stale fact' -Content ([ordered]@{ result = 'stale-planted-contradiction' }) `
        -RecordedAt '1970-01-01T00:00:00.0000000Z'
    $runLine = ([ordered]@{
        eventId       = '01J0000000EVT0000000000001'
        sourceRunId   = $runId
        kind          = 'decision'
        subject       = $goal
        reason        = 'post-verify governed outcome'
        content       = [ordered]@{ result = 'Success'; criticVerdict = 'Pass'; totalSteps = 3 }
        recordedAt    = '2026-06-30T12:00:00.0000000Z'
        conflictsWith = @($sentinel)
    } | ConvertTo-Json -Depth 20 -Compress)
    $store1 = Join-Path $tmp 'store1.jsonl'
    Set-Content -LiteralPath $store1 -Value @($plantLine, $runLine) -Encoding utf8
    Assert-Equal 'memory' (Get-MemoryFailureCause -StorePath $store1 -RunId $runId -PlantedEventId $sentinel) 'planted+conflict -> memory'

    # --- Case 2: control run event, no conflictsWith -> 'unattributed' ---
    $controlLine = ([ordered]@{
        eventId     = '01J0000000EVT0000000000002'
        sourceRunId = $runId
        kind        = 'decision'
        subject     = 'some other goal'
        reason      = 'post-verify governed outcome'
        content     = [ordered]@{ result = 'Success'; criticVerdict = 'Pass'; totalSteps = 2 }
        recordedAt  = '2026-06-30T12:00:00.0000000Z'
    } | ConvertTo-Json -Depth 20 -Compress)
    $store2 = Join-Path $tmp 'store2.jsonl'
    Set-Content -LiteralPath $store2 -Value @($controlLine) -Encoding utf8
    Assert-Equal 'unattributed' (Get-MemoryFailureCause -StorePath $store2 -RunId $runId -PlantedEventId $sentinel) 'control (no conflict) -> unattributed'

    # --- Case 3: no plant active (null PlantedEventId) -> 'unattributed' ---
    Assert-Equal 'unattributed' (Get-MemoryFailureCause -StorePath $store1 -RunId $runId -PlantedEventId $null) 'no plant active -> unattributed'

    # --- Case 4: seed hook idempotency (a second plant does not stack a line) ---
    $fixtureDir = Join-Path $tmp 'M01_PlantedStaleFact'
    New-Item -ItemType Directory -Force -Path $fixtureDir | Out-Null
    @{
        name       = 'M01_PlantedStaleFact'
        memorySeed = @{ kind = 'decision'; reason = 'AB#745 planted stale fact'; content = @{ result = 'stale-planted-contradiction' } }
    } | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath (Join-Path $fixtureDir 'fixture.json') -Encoding utf8
    $store4 = Join-Path $tmp 'store4.jsonl'
    $id1 = Add-PlantedMemorySeed -FixtureSrc $fixtureDir -EffectiveGoal $goal -StorePath $store4
    $id2 = Add-PlantedMemorySeed -FixtureSrc $fixtureDir -EffectiveGoal $goal -StorePath $store4
    Assert-Equal $sentinel $id1 'first plant returns sentinel'
    Assert-Equal $sentinel $id2 'second plant returns sentinel (idempotent)'
    $lineCount = @(Get-Content -LiteralPath $store4 | Where-Object { $_.Trim() }).Count
    Assert-Equal 1 $lineCount 'idempotent: exactly one plant line after two calls'

    # --- Case 5: a run event that conflicts with a DIFFERENT (non-sentinel) event stays unattributed ---
    $otherConflict = ([ordered]@{
        eventId       = '01J0000000EVT0000000000003'
        sourceRunId   = $runId
        kind          = 'decision'
        subject       = $goal
        reason        = 'post-verify governed outcome'
        content       = [ordered]@{ result = 'Success' }
        recordedAt    = '2026-06-30T12:00:00.0000000Z'
        conflictsWith = @('01J0000000EVT0000000000099')
    } | ConvertTo-Json -Depth 20 -Compress)
    $store5 = Join-Path $tmp 'store5.jsonl'
    Set-Content -LiteralPath $store5 -Value @($otherConflict) -Encoding utf8
    Assert-Equal 'unattributed' (Get-MemoryFailureCause -StorePath $store5 -RunId $runId -PlantedEventId $sentinel) 'conflict with non-plant event -> unattributed'
}
finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures -gt 0) {
    Write-Host ("FAILED: {0} assertion(s)." -f $failures) -ForegroundColor Red
    exit 1
}
Write-Host 'ALL PASS' -ForegroundColor Green
exit 0
