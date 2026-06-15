#requires -Version 7.0
<#
.SYNOPSIS
    Gate metrics for the AQueen private benchmark: pass@1, pass^k, false-completion-rate.

.DESCRIPTION
    Reads the same results.jsonl rows that aggregate.ps1 consumes and computes the three
    metrics defined in docs/06-metrics-contract.md (AB#525):

      pass@1                 mean single-run success    = (#runs result==success) / (#runs)
      pass^k (k=K)           reliability                = (#fixtures with >=K trials and ZERO failures) / (#eligible fixtures)
      false-completion-rate  honesty                    = (#runs result==success AND criticVerdict != pass) / (#runs)

    A run "passes" when result == 'success' (the mechanical AllPass outcome). A run is a
    false-completion when it declared success but the Critic did not confirm it
    (criticVerdict in {fail, concerns}); rows with no criticVerdict are excluded from the
    false-completion numerator (cannot be assessed offline).

    With -BaselineConfig, also prints the GATE verdict per config vs the baseline:
    pass^k >= baseline + PassKLiftPp AND false-completion <= baseline.

.NOTES
    AB#527. The metric DEFINITIONS are stable; capturing a real *naked* single-agent
    baseline (contract+critic off) is the separate, model-run half of AB#527.
#>
[CmdletBinding()]
param(
    [string]   $ResultsRoot = (Join-Path $PSScriptRoot 'results'),
    [string[]] $Batches,
    [int]      $K = 4,
    [string]   $BaselineConfig,
    [double]   $PassKLiftPp = 10.0,
    [string]   $OutFile
)

$ErrorActionPreference = 'Stop'

# pwsh -File passes array args as comma-joined tokens; accept both `a, b` and `a,b`.
function Expand-CsvArg {
    param([string[]] $Values)
    if (-not $Values) { return @() }
    $out = @()
    foreach ($v in $Values) {
        if ($null -eq $v) { continue }
        $out += ($v -split ',') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
    }
    return ,$out
}
$Batches = Expand-CsvArg -Values $Batches
if (-not $OutFile) { $OutFile = Join-Path $ResultsRoot 'metrics.md' }

$batchDirs = if ($Batches) {
    $Batches | ForEach-Object { Join-Path $ResultsRoot $_ }
} else {
    Get-ChildItem -LiteralPath $ResultsRoot -Directory -ErrorAction SilentlyContinue |
        Sort-Object Name | ForEach-Object { $_.FullName }
}
if (-not $batchDirs -or @($batchDirs).Count -eq 0) { throw "No batches found under $ResultsRoot." }

$rows = foreach ($dir in $batchDirs) {
    $jsonl = Join-Path $dir 'results.jsonl'
    if (-not (Test-Path -LiteralPath $jsonl)) { continue }
    Get-Content -LiteralPath $jsonl | ForEach-Object { if ($_ -and $_.Trim()) { $_ | ConvertFrom-Json } }
}
$rows = @($rows)
if ($rows.Count -eq 0) { throw "No result rows loaded." }

# A run only measures task capability if it produced a real terminal outcome.
# driver_error rows (service died / never ran) and aborted runs both carry a
# null result; counting them as task failures contaminates pass@1/pass^k (AB#543).
function Test-RunValid { param($r) ($r.status -ne 'driver_error') -and ($null -ne $r.result) }
function Test-RunPass { param($r) $r.result -eq 'success' }
function Test-FalseCompletion {
    param($r)
    ($r.result -eq 'success') -and $r.criticVerdict -and ($r.criticVerdict -ne 'pass')
}

$configs = $rows | Select-Object -ExpandProperty config -Unique | Sort-Object

# AB#547: an escalation run reached success only via the claude-cli delegate, not the
# pure spine — it must NOT count toward the GATE-A pass^k baseline. Segregate it.
function Test-Escalated { param($r) [bool]($r.PSObject.Properties['escalated'] -and $r.escalated) }

function Get-Metrics {
    param([object[]] $CfgRows, [int] $K)
    $total = $CfgRows.Count
    $valid = @($CfgRows | Where-Object { Test-RunValid $_ })
    $pure  = @($valid | Where-Object { -not (Test-Escalated $_) })
    $escal = @($valid | Where-Object { Test-Escalated $_ })
    $validN = $pure.Count
    $passRuns = @($pure | Where-Object { Test-RunPass $_ }).Count
    $fcRuns   = @($pure | Where-Object { Test-FalseCompletion $_ }).Count

    $fixtures = $CfgRows | Select-Object -ExpandProperty fixture -Unique
    $eligible = 0; $held = 0; $under = @()
    foreach ($fx in $fixtures) {
        $fxAll   = @($CfgRows | Where-Object { $_.fixture -eq $fx })
        # pass^k uses PURE-SPINE valid trials only; escalated + driver-error trials don't count.
        $fxValid = @($pure    | Where-Object { $_.fixture -eq $fx })
        if ($fxValid.Count -lt $K) { $under += ("{0}({1}/{2} pure)" -f $fx, $fxValid.Count, $fxAll.Count); continue }
        $eligible++
        $fails = @($fxValid | Where-Object { -not (Test-RunPass $_) }).Count
        if ($fails -eq 0) { $held++ }
    }
    [pscustomobject]@{
        Runs            = $total
        Valid           = $validN
        Incomplete      = $total - $valid.Count
        PassAt1         = if ($validN) { [math]::Round(100.0 * $passRuns / $validN, 1) } else { $null }
        PassK           = if ($eligible) { [math]::Round(100.0 * $held / $eligible, 1) } else { $null }
        PassKEligible   = $eligible
        PassKHeld       = $held
        Fcr             = if ($validN) { [math]::Round(100.0 * $fcRuns / $validN, 1) } else { $null }
        Undersampled    = $under
        EscalatedRuns   = $escal.Count
        EscalatedPassed = @($escal | Where-Object { Test-RunPass $_ }).Count
    }
}

$metrics = [ordered]@{}
foreach ($cfg in $configs) {
    $metrics[$cfg] = Get-Metrics -CfgRows @($rows | Where-Object { $_.config -eq $cfg }) -K $K
}

$md = @()
$md += "# Gate metrics (pass@1 / pass^k / false-completion)"
$md += ''
$md += ("Generated {0} · k={1} · {2} run(s) across {3} config(s)." -f (Get-Date -Format o), $K, $rows.Count, $configs.Count)
$md += ''
$md += "Definitions: docs/06-metrics-contract.md. Rates are over PURE-SPINE valid runs only — driver-errors/aborts are excluded (AB#543) and escalation runs (spine+delegate, AB#547) are segregated out so they never inflate the pass^k baseline; the escalated column reports them separately. pass^k = fraction of fixtures with >=k pure-spine valid trials that passed every trial. false-completion = declared success but Critic not pass."
$md += ''
$md += '| Config | runs (valid) | incomplete | pass@1 | pass^k | (held/elig) | false-completion | escalated (passed) |'
$md += '|---|---:|---:|---:|---:|---:|---:|---:|'
foreach ($cfg in $configs) {
    $m = $metrics[$cfg]
    $md += ("| {0} | {1} ({2}) | {3} | {4}% | {5} | {6}/{7} | {8}% | {9} ({10}) |" -f `
        $cfg, $m.Runs, $m.Valid, $m.Incomplete, $m.PassAt1, ($(if ($null -ne $m.PassK) { "$($m.PassK)%" } else { 'n/a' })), `
        $m.PassKHeld, $m.PassKEligible, $m.Fcr, $m.EscalatedRuns, $m.EscalatedPassed)
}
$md += ''
$under = foreach ($cfg in $configs) { if ($metrics[$cfg].Undersampled.Count) { "- ``$cfg``: $($metrics[$cfg].Undersampled -join ', ') (fewer than k=$K VALID trials, excluded from pass^k)" } }
if ($under) { $md += '## Under-sampled / incomplete (excluded from pass^k)'; $md += ''; $md += $under; $md += '' }

if ($BaselineConfig) {
    if (-not $metrics.Contains($BaselineConfig)) { throw "BaselineConfig '$BaselineConfig' not among configs: $($configs -join ', ')" }
    $b = $metrics[$BaselineConfig]
    $md += "## GATE A verdict vs baseline ``$BaselineConfig`` (pass^k lift >= $PassKLiftPp pp AND fcr <= baseline)"
    $md += ''
    $md += '| Config | pass^k Δpp | fcr Δpp | verdict |'
    $md += '|---|---:|---:|---|'
    foreach ($cfg in $configs) {
        if ($cfg -eq $BaselineConfig) { continue }
        $m = $metrics[$cfg]
        if ($null -eq $m.PassK -or $null -eq $b.PassK) { $md += "| $cfg | n/a | n/a | INSUFFICIENT |"; continue }
        $dPassK = [math]::Round($m.PassK - $b.PassK, 1)
        $dFcr   = [math]::Round($m.Fcr  - $b.Fcr, 1)
        $pass   = ($dPassK -ge $PassKLiftPp) -and ($dFcr -le 0)
        $md += ("| {0} | {1:+0.0;-0.0;0.0} | {2:+0.0;-0.0;0.0} | {3} |" -f $cfg, $dPassK, $dFcr, ($(if ($pass) { 'PASS' } else { 'CUT' })))
    }
    $md += ''
}

$md += '## Source batches'
$md += ''
foreach ($d in $batchDirs) { $md += "- ``$(Split-Path -Leaf $d)``" }

$md -join "`n" | Set-Content -LiteralPath $OutFile -Encoding utf8

Write-Host "k=$K  rows=$($rows.Count)  configs: $($configs -join ', ')" -ForegroundColor Cyan
foreach ($cfg in $configs) {
    $m = $metrics[$cfg]
    $pk = if ($null -ne $m.PassK) { "$($m.PassK)%" } else { 'n/a' }
    Write-Host ("  {0,-26} valid={1,3}/{2,-3} pass@1={3,5}%  pass^k={4,5}  fcr={5,5}%" -f $cfg, $m.Valid, $m.Runs, $m.PassAt1, $pk, $m.Fcr)
}
Write-Host "Wrote $OutFile" -ForegroundColor Cyan
