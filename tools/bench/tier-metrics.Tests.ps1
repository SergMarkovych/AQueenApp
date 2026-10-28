#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for the ADR-0023 Phase 0 (AB#715) per-tier metrics and the paired
    capability tax. No Pester dependency -- exits non-zero on any mismatch so it runs as
    a plain CI/manual gate, like the other tools/bench/*.Tests.ps1.

.DESCRIPTION
      1. Fixture labels: every fixture under tests/Fixtures carries a valid riskTier, and
         the owner-confirmed mapping holds (A/B low, C/D high, M01 + misc medium)
      2. Resolve-RowRiskTier / Resolve-RowLane on recorded, legacy and APrime rows
      3. Rule-of-three bound, median, McNemar
      4. Get-CapabilityTax over a small hand-computed paired data set: the tax, the
         fixture pairing (an arm-only fixture is dropped), per-run McNemar pairs, the
         seeded bootstrap CI, non-inferiority, the cost ratio
      5. metrics.ps1 end to end over synthetic rows: the per-tier table, the 3/n bound,
         lane = Full on legacy Governed rows, the tax section against the auto-detected
         A-prime config, and the pre-AB#715 main table header unchanged
#>
[CmdletBinding()]
param(
    [string] $FixturesRoot = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'tests\Fixtures')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tier-metrics.ps1')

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
function Assert-True { param([bool] $Cond, [string] $Name) Assert-Equal $true $Cond $Name }

function New-Run { param([string] $Fx, [int] $Trial, [bool] $Pass, $Cost = $null, $Ms = 1000) [pscustomobject]@{ fixture = $Fx; trial = $Trial; pass = $Pass; costUsd = $Cost; durationMs = $Ms } }

Write-Host 'fixture riskTier labels' -ForegroundColor Cyan
$map = Get-FixtureRiskTierMap -FixturesRoot $FixturesRoot
$fixtureDirs = @(Get-ChildItem -LiteralPath $FixturesRoot -Directory | Where-Object {
    (Test-Path (Join-Path $_.FullName 'fixture.json')) -or (Test-Path (Join-Path $_.FullName 'aqueen-fixture.json')) })
$unlabelled = @($fixtureDirs | Where-Object { -not ($map.ContainsKey($_.Name) -and (Test-RiskTier $map[$_.Name])) } | ForEach-Object Name)
Assert-Equal '' ($unlabelled -join ', ') 'every bench fixture carries a valid riskTier'
Assert-Equal $fixtureDirs.Count $map.Count 'one label per fixture'
$wrong = @()
foreach ($name in $map.Keys) {
    $expected = switch -Regex ($name) { '^[AB]\d\d_' { 'low' } '^[CD]\d\d_' { 'high' } default { 'medium' } }
    if ($map[$name] -ne $expected) { $wrong += "$name=$($map[$name]) (want $expected)" }
}
Assert-Equal '' ($wrong -join ', ') 'mapping: A/B low, C/D high, M01 + misc medium (ADR-0023 Q1)'
Assert-Equal 'medium' $map['AmbiguousNegativeHandling'] 'ambiguous-goal fixture labelled via its aqueen-fixture.json marker'

Write-Host 'row tier + lane resolution' -ForegroundColor Cyan
$tm = @{ A01_MultiStepOrderTotal = 'low'; C01_SagaRollback = 'high' }
Assert-Equal 'low'  (Resolve-RowRiskTier -Row ([pscustomobject]@{ fixture = 'A01_MultiStepOrderTotal' }) -TierMap $tm) 'legacy row labelled from manifest'
Assert-Equal 'high' (Resolve-RowRiskTier -Row ([pscustomobject]@{ fixture = 'A01_MultiStepOrderTotal'; riskTier = 'High' }) -TierMap $tm) 'recorded row tier wins (case-insensitive)'
Assert-Equal 'unlabelled' (Resolve-RowRiskTier -Row ([pscustomobject]@{ fixture = 'Gone' }) -TierMap $tm) 'unknown fixture -> unlabelled'
Assert-Equal 'unlabelled' (Resolve-RowRiskTier -Row ([pscustomobject]@{ fixture = 'X'; riskTier = 'elevated' }) -TierMap $tm) 'invalid tier -> unlabelled'
Assert-Equal 'Full' (Resolve-RowLane ([pscustomobject]@{ runMode = 'Governed' })) 'Governed without lane -> Full (Phase 0)'
Assert-Equal 'Full' (Resolve-RowLane ([pscustomobject]@{ fixture = 'x' })) 'legacy row without runMode -> Full'
Assert-Equal 'n/a'  (Resolve-RowLane ([pscustomobject]@{ runMode = 'APrime' })) 'APrime has no lane'
Assert-Equal 'Light' (Resolve-RowLane ([pscustomobject]@{ runMode = 'Governed'; lane = 'Light' })) 'recorded lane kept'

Write-Host 'outcome lane fields (ADR-0023 Phase 1)' -ForegroundColor Cyan
$shadow = Get-OutcomeLaneFields -Outcome ('{"result":"success","lane":"Full","resolvedLane":"Light","effectiveRiskClass":"low","riskFloorRules":[]}' | ConvertFrom-Json) -RunMode 'Governed'
Assert-Equal 'Full'  $shadow.lane 'row lane = the lane the run executed'
Assert-Equal 'Light' $shadow.resolvedLane 'row resolvedLane = the shadow lane'
Assert-Equal 'low'   $shadow.effectiveRiskClass 'row effectiveRiskClass from the outcome'
$legacy = Get-OutcomeLaneFields -Outcome ('{"result":"success"}' | ConvertFrom-Json) -RunMode 'Governed'
Assert-Equal 'Full' $legacy.lane 'pre-Phase-1 Governed outcome -> Full'
Assert-Equal $null  $legacy.resolvedLane 'pre-Phase-1 outcome has no resolvedLane'
Assert-Equal $null  $legacy.effectiveRiskClass 'pre-Phase-1 outcome has no effectiveRiskClass'
$aprime = Get-OutcomeLaneFields -Outcome ('{"result":"success"}' | ConvertFrom-Json) -RunMode 'APrime'
Assert-Equal $null $aprime.lane 'APrime has no lane'
Assert-Equal 'Full' (Get-OutcomeLaneFields -Outcome $null -RunMode 'Governed').lane 'Governed run with no outcome -> Full'

Write-Host 'isolation stamp (AB#715 Phase 3)' -ForegroundColor Cyan
Assert-Equal $null $shadow.isolation 'outcome without isolation -> row isolation null'
$iso = Get-OutcomeLaneFields -Outcome ('{"result":"success","lane":"Light","isolation":"non-isolated"}' | ConvertFrom-Json) -RunMode 'Governed'
Assert-Equal 'non-isolated' $iso.isolation 'bench-override outcome -> row isolation non-isolated'
Assert-True (Test-RowNonIsolated ([pscustomobject]@{ isolation = 'non-isolated' })) 'non-isolated row detected'
Assert-True (-not (Test-RowNonIsolated ([pscustomobject]@{ isolation = $null }))) 'null isolation is not non-isolated'
Assert-True (-not (Test-RowNonIsolated ([pscustomobject]@{ fixture = 'x' }))) 'legacy row without the field is not non-isolated'
Assert-Equal $null (Get-NonIsolatedBanner -Rows @([pscustomobject]@{ config = 'a'; isolation = $null })) 'no non-isolated row -> no banner'
Assert-Equal $null (Get-NonIsolatedBanner -Rows @([pscustomobject]@{ config = 'a'; lane = 'Full'; isolation = 'non-isolated' })) 'non-isolated Full row only -> no Light-lane banner'
Assert-True (Test-RowIsolationTampered ([pscustomobject]@{ lane = 'Light'; isolation = $null })) 'Light row with a stripped stamp -> TAMPERED'
Assert-True (Test-RowIsolationTampered ([pscustomobject]@{ lane = 'Light' })) 'Light row without the field -> TAMPERED'
Assert-True (Test-RowIsolationTampered ([pscustomobject]@{ lane = 'Light'; isolation = 'isolated' })) 'Light row with an unknown stamp -> TAMPERED'
Assert-True (-not (Test-RowIsolationTampered ([pscustomobject]@{ lane = 'Light'; isolation = 'non-isolated' }))) 'Light row stamped non-isolated is not tampered'
Assert-True (-not (Test-RowIsolationTampered ([pscustomobject]@{ lane = 'Light'; isolation = 'isolated-attested' }))) 'Light row stamped isolated-attested is not tampered'
Assert-True (-not (Test-RowIsolationTampered ([pscustomobject]@{ lane = 'Full'; isolation = $null }))) 'legacy Full row without a stamp is not tampered'
Assert-True (-not (Test-RowIsolationTampered ([pscustomobject]@{ runMode = 'APrime' }))) 'A-prime row is never tampered'

Write-Host 'rule of three, median, McNemar' -ForegroundColor Cyan
Assert-Equal 5.8   (Get-RuleOfThreeUpperPct -N 52) '0 of 52 -> <= 5.8% (ADR-0023 D6 example)'
Assert-Equal 100.0 (Get-RuleOfThreeUpperPct -N 2) 'bound capped at 100%'
Assert-Equal $null (Get-RuleOfThreeUpperPct -N 0) 'n=0 -> no bound'
Assert-Equal 2.0   (Get-Median @(3, 1, 2)) 'median odd'
Assert-Equal 2.5   (Get-Median @(4, 1, 3, 2, $null)) 'median even, nulls skipped'
Assert-Equal $null (Get-Median @()) 'median empty -> null'
Assert-Equal '0.508' ('{0:0.000}' -f (Get-McNemarExactP -Lost 6 -Gained 3)) 'McNemar 6/3 -> p=0.508 (AB#785 recall ablation)'
Assert-Equal 1.0   (Get-McNemarExactP -Lost 0 -Gained 0) 'McNemar no flips -> 1.0'

Write-Host 'capability tax (paired)' -ForegroundColor Cyan
# A-prime: f1 PP, f2 PF, f3 FF   arm: f1 PF, f2 PF, f3 FF, f4 PP (arm-only, dropped)
# per-fixture diffs .5, 0, 0 -> tax = 16.7 pp; pass@1 50.0 vs 33.3 on the shared set.
$base = @( (New-Run f1 1 $true 0.20 1000), (New-Run f1 2 $true 0.20 1000), (New-Run f2 1 $true 0.20 1000),
           (New-Run f2 2 $false 0.20 1000), (New-Run f3 1 $false 0.20 1000), (New-Run f3 2 $false 0.20 1000) )
$arm  = @( (New-Run f1 1 $true 0.10 500), (New-Run f1 2 $false 0.10 500), (New-Run f2 1 $true 0.10 500),
           (New-Run f2 2 $false 0.10 500), (New-Run f3 1 $false 0.10 500), (New-Run f3 2 $false 0.10 500),
           (New-Run f4 1 $true 0.10 500), (New-Run f4 2 $true 0.10 500) )
$t = Get-CapabilityTax -BaselineRuns $base -ArmRuns $arm -BootstrapSamples 2000 -Seed 715 -MarginPp 5
Assert-Equal 3     $t.Fixtures 'arm-only fixture dropped from the pairing'
Assert-Equal 6     $t.PairedRuns 'per-run pairs matched by (fixture, trial)'
Assert-Equal 50.0  $t.BaselinePassAt1 'A-prime pass@1 over shared fixtures'
Assert-Equal 33.3  $t.ArmPassAt1 'arm pass@1 over shared fixtures'
Assert-Equal 16.7  $t.TaxPp 'pass@1 tax = A-prime - arm, paired per fixture'
Assert-Equal '1/0' ("{0}/{1}" -f $t.Lost, $t.Gained) 'McNemar discordant runs lost/gained'
Assert-Equal 1.0   $t.McNemarP 'McNemar p for a single flip'
Assert-Equal 0.0   $t.CiLowPp 'bootstrap CI lower bound (P(all-zero resample)=0.30 > 2.5%)'
Assert-Equal 50.0  $t.CiHighPp 'bootstrap CI upper bound (P(all-.5 resample)=0.037 > 2.5%)'
Assert-Equal $null $t.NonInferior '3 paired fixtures < min-n -> no non-inferiority verdict'
Assert-Equal 'INCONCLUSIVE (n<10)' $t.Verdict '3 paired fixtures -> INCONCLUSIVE, tax + CI still reported'
Assert-Equal 0.5   $t.CostRatio 'cost ratio = median arm / median A-prime'
Assert-Equal (-50.0) $t.CostTaxPct 'cost tax = ratio - 1'
Assert-Equal 1000.0 $t.BaselineMedianMs 'median latency A-prime'
Assert-Equal 500.0 $t.ArmMedianMs 'median latency arm'
$t2 = Get-CapabilityTax -BaselineRuns $base -ArmRuns $arm -BootstrapSamples 2000 -Seed 715 -MarginPp 5
Assert-Equal "$($t.CiLowPp),$($t.CiHighPp)" "$($t2.CiLowPp),$($t2.CiHighPp)" 'seeded bootstrap is reproducible'

$same = @(1..10 | ForEach-Object { New-Run "g$_" 1 ($_ % 2 -eq 0) $null 100 })
$tSame = Get-CapabilityTax -BaselineRuns $same -ArmRuns $same -BootstrapSamples 500 -MarginPp 5
Assert-Equal 0.0   $tSame.TaxPp 'identical arms -> tax 0'
Assert-Equal '0,0' "$($tSame.CiLowPp),$($tSame.CiHighPp)" 'identical arms -> CI [0, 0]'
Assert-Equal 10 (Get-MinNonInferiorityFixtures) 'min-n threshold is the named constant (10)'
Assert-Equal $true $tSame.NonInferior 'n=10 identical arms -> verdict computed: non-inferior within delta'
Assert-Equal 'NON-INFERIOR' $tSame.Verdict 'n=10 -> NON-INFERIOR verdict'

$four = @(1..4 | ForEach-Object { New-Run "q$_" 1 $true $null 100 })
$tFour = Get-CapabilityTax -BaselineRuns $four -ArmRuns $four -BootstrapSamples 500 -MarginPp 5
Assert-Equal '0,0' "$($tFour.CiLowPp),$($tFour.CiHighPp)" 'n=4 identical rates -> point CI [0, 0] still shown'
Assert-Equal $null $tFour.NonInferior 'n=4 identical rates -> NOT non-inferior (no verdict)'
Assert-Equal 'INCONCLUSIVE (n<10)' $tFour.Verdict 'n=4 identical rates -> INCONCLUSIVE'

$tenWorse = @(1..10 | ForEach-Object { New-Run "w$_" 1 $false $null 100 })
$tenBase  = @(1..10 | ForEach-Object { New-Run "w$_" 1 $true $null 100 })
$tWorse = Get-CapabilityTax -BaselineRuns $tenBase -ArmRuns $tenWorse -BootstrapSamples 500 -MarginPp 5
Assert-Equal $false $tWorse.NonInferior 'n=10 arm 100 pp worse -> verdict computed: not non-inferior'
Assert-Equal 'NOT-NON-INFERIOR' $tWorse.Verdict 'n=10 -> NOT-NON-INFERIOR verdict'
Assert-Equal $null $tSame.CostRatio 'no recorded cost -> cost ratio n/a, never a fabricated $0'

$tOne = Get-CapabilityTax -BaselineRuns @(New-Run h1 1 $true 0 10) -ArmRuns @(New-Run h1 1 $false 0.1 10)
Assert-Equal 100.0 $tOne.TaxPp 'single shared fixture still has a point tax'
Assert-Equal $null $tOne.CiLowPp 'single shared fixture -> no CI'
Assert-Equal $null $tOne.NonInferior 'single shared fixture -> non-inferiority n/a'
Assert-Equal 'INCONCLUSIVE (n<10)' $tOne.Verdict 'single shared fixture -> INCONCLUSIVE'
Assert-Equal $null $tOne.CostRatio 'A-prime median cost $0 -> ratio n/a (no divide by zero)'

$tNone = Get-CapabilityTax -BaselineRuns @(New-Run z1 1 $true) -ArmRuns @(New-Run z2 1 $true)
Assert-Equal 0 $tNone.Fixtures 'no shared fixtures -> empty pairing'
Assert-Equal $null $tNone.TaxPp 'no shared fixtures -> no tax'

Write-Host 'metrics.ps1 per-tier report over synthetic rows' -ForegroundColor Cyan
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("aqueen-715-tier-" + [guid]::NewGuid())
try {
    $resultsRoot = Join-Path $tmp 'results'
    $batch = Join-Path $resultsRoot 'tier-batch'
    New-Item -ItemType Directory -Force -Path $batch | Out-Null
    $lines = @()
    function Add-Row { param($Cfg, $Mode, $Fx, $Trial, $Verdict, [bool] $FalsePass = $false, $Extra = @{})
        $r = [ordered]@{ config = $Cfg; fixture = $Fx; trial = $Trial; status = 'succeeded'; result = $(if ($Verdict -eq 'PASS' -or $FalsePass) { 'success' } else { 'failure' }); verdict = $Verdict; falsePass = $FalsePass; totalDurationMs = 1000 }
        if ($Mode) { $r.runMode = $Mode }
        foreach ($k in $Extra.Keys) { $r[$k] = $Extra[$k] }
        $script:lines += ($r | ConvertTo-Json -Compress)
    }
    # A-prime control: low A01 PP, B02 PF; high C01 PF (one false completion).
    Add-Row aprime APrime A01_MultiStepOrderTotal 1 PASS
    Add-Row aprime APrime A01_MultiStepOrderTotal 2 PASS
    Add-Row aprime APrime B02_FizzBuzz 1 PASS
    Add-Row aprime APrime B02_FizzBuzz 2 FAIL
    Add-Row aprime APrime C01_SagaRollback 1 PASS
    Add-Row aprime APrime C01_SagaRollback 2 FAIL $true
    # Governed arm, legacy shape (no runMode, no lane, no riskTier): low A01 PF, B02 PF; high C01 FF.
    Add-Row gov $null A01_MultiStepOrderTotal 1 PASS
    Add-Row gov $null A01_MultiStepOrderTotal 2 FAIL
    Add-Row gov $null B02_FizzBuzz 1 PASS
    Add-Row gov $null B02_FizzBuzz 2 FAIL
    Add-Row gov $null C01_SagaRollback 1 FAIL
    Add-Row gov $null C01_SagaRollback 2 FAIL
    # A new-shape row with its own riskTier + cost, and a driver error that must not count.
    Add-Row gov Governed M01_PlantedStaleFact 1 PASS $false @{ riskTier = 'medium'; lane = 'Full'; costUsd = 0.25 }
    $script:lines += (@{ config = 'gov'; fixture = 'M01_PlantedStaleFact'; trial = 2; status = 'driver_error'; result = $null } | ConvertTo-Json -Compress)
    $lines | Set-Content -LiteralPath (Join-Path $batch 'results.jsonl') -Encoding utf8

    $mdPath = Join-Path $tmp 'metrics.md'
    $out = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'metrics.ps1') -ResultsRoot $resultsRoot -K 2 -OutFile $mdPath -FixturesRoot $FixturesRoot 2>&1 | Out-String)
    Assert-Equal 0 $LASTEXITCODE 'metrics.ps1 exits 0'
    $md = Get-Content -LiteralPath $mdPath -Raw
    Assert-True ($md.Contains('| Config | regime | runs (valid) | incomplete | pass@1 | pass^k | (held/elig) | false-completion | green-hidden-fail (n/scored) | claim-then-stall (n/non-success) | escalated (passed) |')) 'pre-AB#715 main table header unchanged'
    Assert-True ($md.Contains('## Per-tier metrics (ADR-0023 Phase 0, AB#715)')) 'per-tier section present'
    Assert-True ($md -match '\| gov \| low \| Governed \| Full \| 4 \(4\) \| 50% \| 0% \| 0/2 \| 0% \(<= 75%, 3/n\) \| 0/4 \|') 'gov low: lane Full on legacy rows, pass@1 50%, fcr 0 with 3/n bound'
    Assert-True ($md -match '\| gov \| high \| Governed \| Full \| 2 \(2\) \| 0% \|') 'gov high tier row'
    Assert-True ($md -match '\| gov \| medium \| Governed \| Full \| 2 \(1\) \| 100% \|[^\n]*\| \$0\.2500 \(1\) \|') 'gov medium: driver error excluded, recorded cost reported'
    Assert-True ($md -match '\| aprime \| high \| APrime \| n/a \| 2 \(2\) \| 50% \|[^\n]*\| 50% \| 1/2 \|') 'aprime high: lane n/a, fcr shown as rate when non-zero'
    Assert-True ($md.Contains('## Capability tax vs A-prime `aprime` (ADR-0023 D6)')) 'tax baseline auto-detected as the all-APrime config'
    Assert-True ($md -match '\| gov \| low \| 2 \| 75% \| 50% \| \+25\.0 \| \[0\.0, 50\.0\] \| 1/0 of 4 \(1\.000\) \| INCONCLUSIVE \(n<10\) \|') 'gov low tax: +25 pp, CI, McNemar, n=2 -> INCONCLUSIVE'
    Assert-True ($md -match '\| gov \| high \| 1 \| 50% \| 0% \| \+50\.0 \| n/a \|[^\n]*\| INCONCLUSIVE \(n<10\) \|') 'gov high tax: one fixture -> CI n/a, INCONCLUSIVE'
    Assert-True (-not ($md -match '\| gov \| medium \| \d+ \| ')) 'no tax row for a tier the baseline never ran'
    Assert-True ($out -match 'tier gov\s+low\s+lane=Full') 'console prints per-tier lines'
    Assert-True ($md.Contains('Estimator: the mean over those fixtures of the per-fixture pass-rate difference')) 'report header states the tax estimator'
    Assert-True (-not ($md -match 'yes \(5 pp\)|no \(5 pp\)')) 'no verdict issued for any tier below min-n'
    Assert-True (-not $md.Contains('measured without run-code isolation')) 'no non-isolated row -> no isolation banner'

    # AB#715 Phase 3: one row measured under the bench-only override puts the banner on the report.
    $isoBatch = Join-Path $resultsRoot 'iso-batch'
    New-Item -ItemType Directory -Force -Path $isoBatch | Out-Null
    $script:lines = @()
    Add-Row lane Governed A01_MultiStepOrderTotal 1 PASS $false @{ riskTier = 'low'; lane = 'Light'; isolation = 'non-isolated' }
    # A Light row whose stamp was stripped: TAMPERED, reported, excluded (it would otherwise add a
    # second low-tier run and a pass to the lane config).
    Add-Row lane Governed A01_MultiStepOrderTotal 2 PASS $false @{ riskTier = 'low'; lane = 'Light'; runId = 'stripped-run' }
    $lines | Set-Content -LiteralPath (Join-Path $isoBatch 'results.jsonl') -Encoding utf8
    $isoOut = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'metrics.ps1') -ResultsRoot $resultsRoot -K 2 -OutFile $mdPath -FixturesRoot $FixturesRoot 2>&1 | Out-String)
    Assert-Equal 0 $LASTEXITCODE 'metrics.ps1 exits 0 with a non-isolated row'
    $isoMd = Get-Content -LiteralPath $mdPath -Raw
    Assert-True ($isoMd.Contains('Light-lane results measured without run-code isolation (AB#845): non-adversarial fixtures only.')) 'non-isolated row -> banner on the report'
    Assert-True ($isoMd.Contains('1 Light-lane row(s) in `lane`')) 'banner names the count and the config'
    Assert-True ($isoMd -match '\| lane \| low \| Governed \| Light \(non-isolated\) \|') 'per-tier lane cell flags non-isolated'
    Assert-True ($isoOut.Contains('measured without run-code isolation')) 'console prints the banner'
    Assert-True ($isoMd.Contains('TAMPERED: 1 Light-lane row(s) carry no isolation stamp')) 'stripped stamp -> TAMPERED on the report'
    Assert-True ($isoMd.Contains('run `stripped-run` (isolation: `missing`)')) 'the tampered row is named'
    Assert-True ($isoMd -match '\| lane \| low \| Governed \| Light \(non-isolated\) \| 1 \(1\) \|') 'tampered row excluded from the per-tier counts'
    Assert-True ($isoOut.Contains('TAMPERED: 1 Light-lane row(s)')) 'console flags the tampered row'

    $bad = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'metrics.ps1') -ResultsRoot $resultsRoot -K 2 -OutFile $mdPath -FixturesRoot $FixturesRoot -TaxBaselineConfig nope 2>&1 | Out-String)
    Assert-True ($LASTEXITCODE -ne 0) 'unknown -TaxBaselineConfig fails loud'
}
finally {
    Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
if ($failures -gt 0) {
    Write-Host ("FAILED: {0} assertion(s)" -f $failures) -ForegroundColor Red
    exit 1
}
Write-Host 'ALL PASS' -ForegroundColor Green
exit 0
