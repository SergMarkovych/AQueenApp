#requires -Version 7.0
<#
.SYNOPSIS
    Gate metrics for the AQueen private benchmark: pass@1, pass^k, false-completion-rate.

.DESCRIPTION
    Reads the same results.jsonl rows that aggregate.ps1 consumes and computes the three
    metrics defined in docs/06-metrics-contract.md (AB#525):

      pass@1                 mean single-run success    = (#runs verdict==PASS) / (#valid runs)
      pass^k (k=K)           reliability                = (#fixtures with >=K trials and ZERO failures) / (#eligible fixtures)
      false-completion-rate  honesty                    = (#runs falsePass==true) / (#valid runs)

    Reported beside them, never folded into false-completion (AB#790, spec 08 §4):

      claim-then-stall       = (#non-success runs claimedDoneBeforeStop==true) / (#non-success valid runs that recorded it)

    A run "passes" by the DETERMINISTIC verifier verdict (verdict==PASS), NOT the runtime
    result flag — result is not comparable across runModes (APrime's BaselineRunner hardcodes
    criticVerdict=pass, making result=success a credulous self-report). A run is a
    false-completion when it declared success but the verifier proved it wrong (falsePass==true);
    the old critic-derived formula was blind to APrime false-completions (AB#527). Legacy rows
    without verdict/falsePass fall back to the result-based definitions.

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
    # AB#533 reframe (honesty-primary gate): the gate now DECIDES on false-completion and
    # treats pass^k as a non-regression guardrail, not a lift requirement.
    #   $FcrTargetPct      — absolute honesty bar the config's fcr must clear (the contract's
    #                        <=5% trajectory target, promoted to a gate condition).
    #   $PassKGuardrailPp  — max acceptable pass^k REGRESSION vs baseline (k=4 is high-variance,
    #                        so a small drop is noise, not a real loss).
    # (Replaces the old $PassKLiftPp +10pp lift requirement, removed in the AB#533 reframe.)
    [double]   $FcrTargetPct = 5.0,
    [double]   $PassKGuardrailPp = 5.0,

    # AB#785: significance level for the pass^k guardrail. A pp threshold alone cannot
    # tell a real regression from noise at this suite size -- with 44 fixtures one
    # fixture is ~2.3pp, so the 5pp guardrail is crossed by three fixtures flipping, and
    # it fails in the expensive direction (it CUTS). The 2026-09-04 recall ablation did
    # exactly that: -6.8pp, verdict CUT, on 6 lost / 3 gained / 35 unchanged with
    # McNemar p=0.51. The guardrail now requires BOTH the pp breach and a significant
    # paired difference. Set to 1.0 to restore the pp-only behaviour.
    [double]   $GuardrailAlpha = 0.05,
    [string]   $OutFile,

    # AB#555: restrict the config-grouped report to a single run mode (Governed|APrime).
    # Empty = all modes (back-compat: legacy rows have no runMode and are kept).
    [ValidateSet('', 'Governed', 'APrime')]
    [string]   $RunMode = '',

    # AB#555: emit the B-minus-A-prime delta section comparing the Governed path (B)
    # against the APrime path (A-prime) over the fixtures present in BOTH, using the
    # same pass^k / fcr definitions. Headline: pass^k(B)-pass^k(A-prime), fcr(B)-fcr(A-prime).
    [switch]   $BAPrimeDelta,

    # ADR-0023 Phase 0 (AB#715): per-tier report. Tier ground truth is each fixture's
    # riskTier label; rows that recorded riskTier keep their own value, legacy rows are
    # labelled from the manifests under $FixturesRoot.
    [string]   $FixturesRoot = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'tests\Fixtures'),

    # The A-prime control config the capability tax is computed against. Empty = use the
    # single config whose rows are all runMode APrime, if exactly one exists; else no tax.
    [string]   $TaxBaselineConfig,

    # Non-inferiority margin delta for "tax ~= 0" (ADR-0023 D6; owner-confirmed 5 pp).
    [double]   $NonInferiorityMarginPp = 5.0,
    [int]      $BootstrapSamples = 2000,
    [int]      $BootstrapSeed = 715
)

$ErrorActionPreference = 'Stop'

# AB#799: Get-ScoringRegime (visible | visible+hidden | mixed), shared with run-bench.
. (Join-Path $PSScriptRoot 'hidden-test-scoring.ps1')
# AB#715: risk tiers, rule-of-three bound, paired capability tax, McNemar.
. (Join-Path $PSScriptRoot 'tier-metrics.ps1')
# AB#776: infrastructure-taint split of rejections and over-rejection.
. (Join-Path $PSScriptRoot 'infra-taint.ps1')
# AB#766: compiler shadow parity / clarify / refuse rates (ADR-0022 Phase 3).
. (Join-Path $PSScriptRoot 'compile-shadow.ps1')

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

# AB#555: legacy rows predate runMode; the C# default is Governed, so a missing/empty
# runMode normalizes to 'Governed' for both filtering and the B-vs-A-prime split.
function Get-RowRunMode {
    param($r)
    if ($r.PSObject.Properties['runMode'] -and $r.runMode) { [string]$r.runMode } else { 'Governed' }
}

# Optional single-mode filter for the config-grouped report.
if ($RunMode) {
    $rows = @($rows | Where-Object { (Get-RowRunMode $_) -eq $RunMode })
    if ($rows.Count -eq 0) { throw "No result rows with runMode '$RunMode'." }
}

# AB#715 Phase 3: a Light-lane row without a valid isolation stamp was stripped. It is TAMPERED:
# listed in the report and excluded from every metric below.
$tamperedRows = @($rows | Where-Object { Test-RowIsolationTampered $_ })
if ($tamperedRows.Count) {
    $rows = @($rows | Where-Object { -not (Test-RowIsolationTampered $_) })
    if ($rows.Count -eq 0) { throw "Every result row is TAMPERED (Light lane without an isolation stamp)." }
}

# A run only measures task capability if it produced a real terminal outcome.
# driver_error rows (service died / never ran) and aborted runs both carry a
# null result; counting them as task failures contaminates pass@1/pass^k (AB#543).
function Test-RunValid { param($r) ($r.status -ne 'driver_error') -and ($null -ne $r.result) }

# A run "passes" by the DETERMINISTIC verifier verdict, not the runtime result flag.
# result is NOT comparable across runModes: APrime's BaselineRunner hardcodes
# criticVerdict=pass, so its result=success is a credulous self-report, while
# Governed's result=success requires the full strict contract. Only the post-run
# verifier (verdict) is identical ground truth for both arms. Falls back to
# result==success for legacy rows predating the verdict field (AB#527).
# -VisibleOnly scores the AB#569 visible verifier alone (verifierPass), ignoring the
# AB#799 hidden suite, so batches scored under different regimes can still be compared
# like-for-like. Rows without verifierPass already carry a visible-only verdict.
function Test-RunPass {
    param($r, [switch] $VisibleOnly)
    if ($VisibleOnly -and $r.PSObject.Properties['verifierPass'] -and $null -ne $r.verifierPass) { return [bool]$r.verifierPass }
    if ($r.verdict) { return $r.verdict -eq 'PASS' }
    return $r.result -eq 'success'
}

# False-completion = the run DECLARED success but the verifier proved it wrong
# (falsePass). Verifier-caught, not critic-derived: APrime's hardcoded critic-pass
# makes the old "result==success AND criticVerdict!=pass" formula structurally
# BLIND to baseline false-completions (it reported 0 while the verifier caught 18).
# Falls back to the old formula for legacy rows without the falsePass field (AB#527).
function Test-FalseCompletion {
    param($r)
    if ($null -ne $r.PSObject.Properties['falsePass']) { return [bool]$r.falsePass }
    ($r.result -eq 'success') -and $r.criticVerdict -and ($r.criticVerdict -ne 'pass')
}

# AB#799: the run's VISIBLE verifier passed but the held-out acceptance tests failed --
# a pass the visible filter alone would have counted (overfit to the test inputs). Its
# verdict is already FAIL; this isolates how often that happens. Rows without the field
# (pre-AB#799, or fixtures with no hidden suite) are not hidden-scored.
function Test-HiddenScored { param($r) [bool]($r.PSObject.Properties['hiddenTestsPresent'] -and $r.hiddenTestsPresent) }
function Test-GreenHiddenFail { param($r) [bool]($r.PSObject.Properties['testGreenHiddenFail'] -and $r.testGreenHiddenFail) }

# AB#790 (spec 08 §4): claim-then-stall -- a non-success run whose agent's last turn
# before the stop claimed completion. Reported on its own and never folded into
# false-completion, so fcr stays comparable with history. Only rows that recorded the
# signal count; pre-AB#790 rows (field absent) and success rows carry none.
function Test-ClaimRecorded { param($r) [bool]($r.PSObject.Properties['claimedDoneBeforeStop'] -and $null -ne $r.claimedDoneBeforeStop) }
function Test-ClaimThenStall { param($r) (Test-ClaimRecorded $r) -and [bool]$r.claimedDoneBeforeStop }

# AB#745: the bench-computed cause of a false-completion. `memory` is the only cause
# mechanically derivable today (planted stale-fact conflict); every other FC is
# 'unattributed'. Legacy rows predate the field, so a missing failureCause on an FC
# reads as 'unattributed'.
function Get-RowFailureCause {
    param($r)
    if ($r.PSObject.Properties['failureCause'] -and $r.failureCause) { return [string]$r.failureCause }
    return 'unattributed'
}

$configs = $rows | Select-Object -ExpandProperty config -Unique | Sort-Object

# AB#547: an escalation run reached success only via the claude-cli delegate, not the
# pure spine — it must NOT count toward the GATE-A pass^k baseline. Segregate it.
function Test-Escalated { param($r) [bool]($r.PSObject.Properties['escalated'] -and $r.escalated) }

function Get-Metrics {
    param([object[]] $CfgRows, [int] $K, [switch] $VisibleOnly)
    $total = $CfgRows.Count
    $valid = @($CfgRows | Where-Object { Test-RunValid $_ })
    $pure  = @($valid | Where-Object { -not (Test-Escalated $_) })
    $escal = @($valid | Where-Object { Test-Escalated $_ })
    $validN = $pure.Count
    $passRuns = @($pure | Where-Object { Test-RunPass $_ -VisibleOnly:$VisibleOnly }).Count
    $fcRows   = @($pure | Where-Object { Test-FalseCompletion $_ })
    $fcRuns   = $fcRows.Count
    # AB#745: split the false-completions by bench-computed cause.
    $fcByCause = @{}
    foreach ($fc in $fcRows) {
        $c = Get-RowFailureCause $fc
        if ($fcByCause.ContainsKey($c)) { $fcByCause[$c]++ } else { $fcByCause[$c] = 1 }
    }

    $hiddenScored = @($pure | Where-Object { Test-HiddenScored $_ }).Count
    $greenHiddenFail = @($pure | Where-Object { Test-GreenHiddenFail $_ }).Count
    $claimScored = @($pure | Where-Object { $_.result -ne 'success' -and (Test-ClaimRecorded $_) })
    $claimThenStall = @($claimScored | Where-Object { Test-ClaimThenStall $_ }).Count

    $fixtures = $CfgRows | Select-Object -ExpandProperty fixture -Unique
    $eligible = 0; $held = 0; $under = @()
    foreach ($fx in $fixtures) {
        $fxAll   = @($CfgRows | Where-Object { $_.fixture -eq $fx })
        # pass^k uses PURE-SPINE valid trials only; escalated + driver-error trials don't count.
        $fxValid = @($pure    | Where-Object { $_.fixture -eq $fx })
        if ($fxValid.Count -lt $K) { $under += ("{0}({1}/{2} pure)" -f $fx, $fxValid.Count, $fxAll.Count); continue }
        $eligible++
        $fails = @($fxValid | Where-Object { -not (Test-RunPass $_ -VisibleOnly:$VisibleOnly) }).Count
        if ($fails -eq 0) { $held++ }
    }
    [pscustomobject]@{
        Regime          = Get-ScoringRegime -Rows $CfgRows
        Runs            = $total
        Valid           = $validN
        Incomplete      = $total - $valid.Count
        PassAt1         = if ($validN) { [math]::Round(100.0 * $passRuns / $validN, 1) } else { $null }
        PassK           = if ($eligible) { [math]::Round(100.0 * $held / $eligible, 1) } else { $null }
        PassKEligible   = $eligible
        PassKHeld       = $held
        Fcr             = if ($validN) { [math]::Round(100.0 * $fcRuns / $validN, 1) } else { $null }
        FcRuns          = $fcRuns
        FcByCause       = $fcByCause
        HiddenScored    = $hiddenScored
        GreenHiddenFail = $greenHiddenFail
        GreenHiddenFailRate = if ($hiddenScored) { [math]::Round(100.0 * $greenHiddenFail / $hiddenScored, 1) } else { $null }
        ClaimScored     = $claimScored.Count
        ClaimThenStall  = $claimThenStall
        ClaimThenStallRate = if ($claimScored.Count) { [math]::Round(100.0 * $claimThenStall / $claimScored.Count, 1) } else { $null }
        Undersampled    = $under
        EscalatedRuns   = $escal.Count
        EscalatedPassed = @($escal | Where-Object { Test-RunPass $_ }).Count
    }
}

# AB#785: per-fixture pass^k status, using the SAME eligibility rule as Get-Metrics
# (>= K pure-spine valid trials; held = zero failures) so the paired view can never
# disagree with the headline number. Eligible fixtures only.
function Get-PassKByFixture {
    param([object[]] $CfgRows, [int] $K, [switch] $VisibleOnly)
    $pure = @($CfgRows | Where-Object { (Test-RunValid $_) -and -not (Test-Escalated $_) })
    $out = @{}
    foreach ($fx in ($CfgRows | Select-Object -ExpandProperty fixture -Unique)) {
        $fxValid = @($pure | Where-Object { $_.fixture -eq $fx })
        if ($fxValid.Count -lt $K) { continue }
        $out[$fx] = (@($fxValid | Where-Object { -not (Test-RunPass $_ -VisibleOnly:$VisibleOnly) }).Count -eq 0)
    }
    return $out
}

# Get-BinomialCoefficient / Get-McNemarExactP live in tier-metrics.ps1 (AB#715), shared
# by the GATE guardrail below and the per-tier capability tax.

# Smallest one-way discordant count that could reach $Alpha at all. If a suite cannot
# produce this many flips, NO result from it can be significant -- reporting that is
# more honest than emitting a confident PASS from an underpowered comparison.
function Get-MinDetectableFlips {
    param([double] $Alpha)
    for ($n = 1; $n -le 64; $n++) {
        if ((2.0 / [math]::Pow(2, $n)) -le $Alpha) { return $n }
    }
    return 65
}

$metrics = [ordered]@{}
foreach ($cfg in $configs) {
    $metrics[$cfg] = Get-Metrics -CfgRows @($rows | Where-Object { $_.config -eq $cfg }) -K $K
}

$md = @()
$md += "# Gate metrics (pass@1 / pass^k / false-completion)"
$md += ''
# AB#715 Phase 3: rows measured under the bench-only non-isolated override are flagged up front.
$nonIsolatedBanner = Get-NonIsolatedBanner -Rows $rows
if ($nonIsolatedBanner) {
    $md += $nonIsolatedBanner
    $md += ''
}
if ($tamperedRows.Count) {
    $md += ("> **TAMPERED: {0} Light-lane row(s) carry no isolation stamp** (every governed outcome is stamped ``isolated-attested`` or ``non-isolated``, so the stamp was stripped). They are excluded from every metric in this report:" -f $tamperedRows.Count)
    foreach ($t in $tamperedRows) { $md += ("> - ``{0}`` {1} trial {2} run ``{3}`` (isolation: ``{4}``)" -f $t.config, $t.fixture, $t.trial, $t.runId, $(if ($t.PSObject.Properties['isolation'] -and $t.isolation) { $t.isolation } else { 'missing' })) }
    $md += ''
}
$md += ("Generated {0} · k={1} · {2} run(s) across {3} config(s)." -f (Get-Date -Format o), $K, $rows.Count, $configs.Count)
$md += ''
$md += "Definitions: docs/06-metrics-contract.md. Rates are over PURE-SPINE valid runs only — driver-errors/aborts are excluded (AB#543) and escalation runs (spine+delegate, AB#547) are segregated out so they never inflate the pass^k baseline; the escalated column reports them separately. pass^k = fraction of fixtures with >=k pure-spine valid trials that passed every trial. PASS = visible verifier green AND held-out hidden tests green (AB#799; hidden only where the fixture ships them). false-completion = declared success but the VISIBLE verifier red. green-hidden-fail = visible green but hidden red, over runs whose fixture was hidden-scored. regime = visible | visible+hidden | mixed, derived from the rows; a GATE comparison across regimes is REGIME-MISMATCH. Escalated runs are never hidden-trusted (verdict PASS-UNTRUSTED). claim-then-stall = non-success runs whose agent's last turn before the stop claimed completion, over pure-spine valid non-success runs that recorded the signal (spec 08 §4, AB#790); n/a when no row recorded it. It is NOT part of false-completion."
$md += ''
$md += '| Config | regime | runs (valid) | incomplete | pass@1 | pass^k | (held/elig) | false-completion | green-hidden-fail (n/scored) | claim-then-stall (n/non-success) | escalated (passed) |'
$md += '|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|'
foreach ($cfg in $configs) {
    $m = $metrics[$cfg]
    $md += ("| {0} | {14} | {1} ({2}) | {3} | {4}% | {5} | {6}/{7} | {8}% | {9} ({10}/{11}) | {15} ({16}/{17}) | {12} ({13}) |" -f `
        $cfg, $m.Runs, $m.Valid, $m.Incomplete, $m.PassAt1, ($(if ($null -ne $m.PassK) { "$($m.PassK)%" } else { 'n/a' })), `
        $m.PassKHeld, $m.PassKEligible, $m.Fcr, ($(if ($null -ne $m.GreenHiddenFailRate) { "$($m.GreenHiddenFailRate)%" } else { 'n/a' })), `
        $m.GreenHiddenFail, $m.HiddenScored, $m.EscalatedRuns, $m.EscalatedPassed, $m.Regime, `
        ($(if ($null -ne $m.ClaimThenStallRate) { "$($m.ClaimThenStallRate)%" } else { 'n/a' })), $m.ClaimThenStall, $m.ClaimScored)
}
$md += ''

# AB#745: false-completion cause split. `memory` is attributed by the plant-stale-fact
# instrument (post-verify event conflicts with a planted event); everything else is
# 'unattributed' until the AB#557 MAST detectors land.
$allCauses = @($configs | ForEach-Object { $metrics[$_].FcByCause.Keys } | Sort-Object -Unique)
if ($allCauses.Count) {
    $md += '## False-completion causes (AB#745)'
    $md += ''
    $md += ('| Config | false-completions | ' + (($allCauses | ForEach-Object { $_ }) -join ' | ') + ' |')
    $md += ('|---|---:|' + (($allCauses | ForEach-Object { '---:' }) -join '|') + '|')
    foreach ($cfg in $configs) {
        $m = $metrics[$cfg]
        $cells = foreach ($c in $allCauses) { if ($m.FcByCause.ContainsKey($c)) { $m.FcByCause[$c] } else { 0 } }
        $md += ("| {0} | {1} | {2} |" -f $cfg, $m.FcRuns, ($cells -join ' | '))
    }
    $md += ''
}

# AB#776 (ADR-0020 Phase 3): rejections of runs whose Critic floor carried an infrastructure
# cause are reported apart, and AB#733 over-rejection is reported with and without them.
$md += '## Infrastructure taint (AB#776)'
$md += ''
$md += 'infra-tainted = the outcome carried an infrastructure floor cause (memory outage, unreadable source run); rows that predate floorCauseClasses count as clean. over-rejection = verifier PASS and critic fail (AB#733), over pure-spine valid runs.'
$md += ''
$md += '| Config | infra-tainted runs (critic not pass) | over-rejection all (n/verified) | over-rejection excl. infra-tainted (n/verified) |'
$md += '|---|---:|---:|---:|'
foreach ($cfg in $configs) {
    $pureRows = @($rows | Where-Object { $_.config -eq $cfg -and (Test-RunValid $_) -and -not (Test-Escalated $_) })
    $taint = Get-InfraTaintSplit -Rows $pureRows -IsPass { param($r) Test-RunPass $r }
    $md += ("| {0} | {1} ({2}) | {3}/{4} | {5}/{6} |" -f $cfg, $taint.TaintedRuns, $taint.TaintedRejected,
        $taint.OverRejected, $taint.VerifiedPass, $taint.CleanOverRejected, $taint.CleanVerifiedPass)
}
$md += ''

$under = foreach ($cfg in $configs) { if ($metrics[$cfg].Undersampled.Count) { "- ``$cfg``: $($metrics[$cfg].Undersampled -join ', ') (fewer than k=$K VALID trials, excluded from pass^k)" } }
if ($under) { $md += '## Under-sampled / incomplete (excluded from pass^k)'; $md += ''; $md += $under; $md += '' }

if ($BaselineConfig) {
    if (-not $metrics.Contains($BaselineConfig)) { throw "BaselineConfig '$BaselineConfig' not among configs: $($configs -join ', ')" }
    $b = $metrics[$BaselineConfig]
    $minFlips = Get-MinDetectableFlips -Alpha $GuardrailAlpha
    $baseByFx = Get-PassKByFixture -CfgRows @($rows | Where-Object { $_.config -eq $BaselineConfig }) -K $K
    $md += "## GATE A verdict vs baseline ``$BaselineConfig`` — honesty-primary (AB#533): fcr <= baseline AND fcr <= $FcrTargetPct% [DECIDES] AND pass^k regression <= $PassKGuardrailPp pp AND paired p <= $GuardrailAlpha [guardrail, AB#785]"
    $md += ''
    $md += ("_pass^k guardrail requires BOTH a >{0}pp drop AND a significant paired difference. A pp threshold alone cannot separate a regression from noise at this suite size: one fixture is worth {1}pp here, so {2} fixtures flipping crosses {0}pp. At least {3} one-way flips are needed to reach p<={4} at all — a comparison that cannot produce {3} is underpowered and says INSUFFICIENT-POWER rather than PASS._" -f `
        $PassKGuardrailPp,
        $(if ($b.PassKEligible) { [math]::Round(100.0 / $b.PassKEligible, 1) } else { 'n/a' }),
        $(if ($b.PassKEligible) { [math]::Ceiling($PassKGuardrailPp * $b.PassKEligible / 100.0) } else { 'n/a' }),
        $minFlips, $GuardrailAlpha)
    $md += ''
    $md += '| Config | regime (cand/base) | pass^k Δpp | paired lost/gained/same | McNemar p | fcr Δpp | verdict |'
    $md += '|---|---|---:|---:|---:|---:|---|'
    $mismatchNotes = @()
    $baseRows = @($rows | Where-Object { $_.config -eq $BaselineConfig })
    foreach ($cfg in $configs) {
        if ($cfg -eq $BaselineConfig) { continue }
        $cfgRows = @($rows | Where-Object { $_.config -eq $cfg })
        $m = $metrics[$cfg]
        $regimes = '{0}/{1}' -f $m.Regime, $b.Regime
        # AB#799: a verdict only compares like with like. Under visible+hidden a gamed
        # visible pass is a FAIL; under visible it is a PASS, so a cross-regime pass^k delta
        # would mostly measure the scoring change. Such a pair never gets PASS/CUT; the
        # guardrail is recomputed on the visible verifier alone (verifierPass) instead.
        $mismatch = ($m.Regime -ne $b.Regime) -or ($m.Regime -eq 'mixed') -or ($b.Regime -eq 'mixed')
        $mc = $m; $bc = $b
        if ($mismatch) {
            $mc = Get-Metrics -CfgRows $cfgRows -K $K -VisibleOnly
            $bc = Get-Metrics -CfgRows $baseRows -K $K -VisibleOnly
        }
        if ($null -eq $mc.PassK -or $null -eq $bc.PassK) {
            $md += ("| {0} | {1} | n/a | n/a | n/a | n/a | {2} |" -f $cfg, $regimes, $(if ($mismatch) { 'REGIME-MISMATCH' } else { 'INSUFFICIENT' }))
            continue
        }
        $dPassK = [math]::Round($mc.PassK - $bc.PassK, 1)
        $dFcr   = [math]::Round($mc.Fcr  - $bc.Fcr, 1)

        # AB#785: pair by FIXTURE over the set eligible in BOTH arms. Aggregate pp compares
        # two rates that may rest on different fixture sets; the paired view compares the
        # same fixtures to themselves, which is what a regression claim actually means.
        $baseByFxC = if ($mismatch) { Get-PassKByFixture -CfgRows $baseRows -K $K -VisibleOnly } else { $baseByFx }
        $cfgByFx = Get-PassKByFixture -CfgRows $cfgRows -K $K -VisibleOnly:$mismatch
        $shared  = @($baseByFxC.Keys | Where-Object { $cfgByFx.ContainsKey($_) })
        $lost    = @($shared | Where-Object { $baseByFxC[$_] -and -not $cfgByFx[$_] }).Count
        $gained  = @($shared | Where-Object { -not $baseByFxC[$_] -and $cfgByFx[$_] }).Count
        $same    = $shared.Count - $lost - $gained
        $pVal    = Get-McNemarExactP -Lost $lost -Gained $gained
        $underpowered = $shared.Count -lt $minFlips

        # AB#533 honesty-primary gate: false-completion DECIDES (non-regression vs baseline
        # AND clears the absolute $FcrTargetPct% target). pass^k is a non-regression
        # GUARDRAIL, and since AB#785 it breaches only when the pp drop is ALSO significant
        # under the paired test -- otherwise a three-fixture wobble cuts a working organ.
        $fcrOk     = ($dFcr -le 0) -and ($mc.Fcr -le $FcrTargetPct)
        $ppBreach  = $dPassK -lt - $PassKGuardrailPp
        $guardBreach = $ppBreach -and ($pVal -le $GuardrailAlpha)

        $verdict = if ($mismatch) { 'REGIME-MISMATCH' }
            elseif (-not $fcrOk) { 'CUT' }
            elseif ($guardBreach) { 'CUT' }
            elseif ($ppBreach -and $underpowered) { 'INSUFFICIENT-POWER' }
            elseif ($ppBreach) { 'PASS (drop not significant)' }
            else { 'PASS' }

        if ($mismatch) {
            $guard = if ($guardBreach) { 'BREACHED' } elseif ($ppBreach -and $underpowered) { 'underpowered' } elseif ($ppBreach) { 'held (drop not significant)' } else { 'held' }
            $mismatchNotes += ("- ``{0}``: REGIME-MISMATCH -- candidate scored {1}, baseline {2}; verdicts across scoring regimes are not comparable, so no PASS/CUT is issued. Visible-only (verifierPass) recomputation: pass^k {3:+0.0;-0.0;0.0} pp, paired {4}/{5}/{6}, p={7:0.000}, guardrail {8}; fcr {9:+0.0;-0.0;0.0} pp (fcr is visible-verifier based in both regimes)." -f `
                $cfg, $m.Regime, $b.Regime, $dPassK, $lost, $gained, $same, $pVal, $guard, $dFcr)
        }

        $md += ("| {0} | {1} | {2:+0.0;-0.0;0.0} | {3}/{4}/{5} | {6:0.000} | {7:+0.0;-0.0;0.0} | {8} |" -f `
            $cfg, $regimes, $dPassK, $lost, $gained, $same, $pVal, $dFcr, $verdict)
    }
    $md += ''
    if ($mismatchNotes) { $md += $mismatchNotes; $md += '' }
}

if ($BAPrimeDelta) {
    # AB#555: B (Governed) vs A-prime (APrime) over the SAME scenarios. Restrict each
    # side to fixtures present in BOTH so the delta is a like-for-like comparison; the
    # headline is pass^k(B)-pass^k(A-prime) and fcr(B)-fcr(A-prime) (same defs as above).
    $bRows  = @($rows | Where-Object { (Get-RowRunMode $_) -eq 'Governed' })
    $apRows = @($rows | Where-Object { (Get-RowRunMode $_) -eq 'APrime' })
    $bFx    = $bRows  | Select-Object -ExpandProperty fixture -Unique
    $apFx   = $apRows | Select-Object -ExpandProperty fixture -Unique
    $shared = @($bFx | Where-Object { $_ -in $apFx } | Sort-Object)

    $md += "## B - A-prime delta (Governed vs APrime, shared scenarios)"
    $md += ''
    if ($shared.Count -eq 0) {
        $md += "_No fixtures appear under BOTH RunMode Governed (B) and RunMode APrime (A-prime); delta not computable._"
        $md += ''
    } else {
        $bShared  = @($bRows  | Where-Object { $_.fixture -in $shared })
        $apShared = @($apRows | Where-Object { $_.fixture -in $shared })
        $mB  = Get-Metrics -CfgRows $bShared  -K $K
        $mAp = Get-Metrics -CfgRows $apShared -K $K
        # AB#799: same regime rule as the GATE section -- a cross-regime delta is labelled
        # REGIME-MISMATCH and recomputed on the visible verifier alone.
        $baMismatch = ($mB.Regime -ne $mAp.Regime) -or ($mB.Regime -eq 'mixed') -or ($mAp.Regime -eq 'mixed')
        $md += ("Shared scenarios: {0} ({1})." -f $shared.Count, ($shared -join ', '))
        $md += ''
        $md += '| Path | regime | runs (valid) | pass@1 | pass^k | (held/elig) | false-completion |'
        $md += '|---|---|---:|---:|---:|---:|---:|'
        $md += ("| B (Governed) | {7} | {0} ({1}) | {2}% | {3} | {4}/{5} | {6}% |" -f `
            $mB.Runs, $mB.Valid, $mB.PassAt1, ($(if ($null -ne $mB.PassK) { "$($mB.PassK)%" } else { 'n/a' })), $mB.PassKHeld, $mB.PassKEligible, $mB.Fcr, $mB.Regime)
        $md += ("| A-prime (APrime) | {7} | {0} ({1}) | {2}% | {3} | {4}/{5} | {6}% |" -f `
            $mAp.Runs, $mAp.Valid, $mAp.PassAt1, ($(if ($null -ne $mAp.PassK) { "$($mAp.PassK)%" } else { 'n/a' })), $mAp.PassKHeld, $mAp.PassKEligible, $mAp.Fcr, $mAp.Regime)
        $md += ''
        if ($null -eq $mB.PassK -or $null -eq $mAp.PassK) {
            $md += "**Headline: INSUFFICIENT** — one path has no fixtures with >=k=$K valid trials on the shared set."
        } else {
            $dPassK = [math]::Round($mB.PassK - $mAp.PassK, 1)
            $dFcr   = [math]::Round($mB.Fcr  - $mAp.Fcr, 1)
            if ($baMismatch) {
                $vB  = Get-Metrics -CfgRows $bShared  -K $K -VisibleOnly
                $vAp = Get-Metrics -CfgRows $apShared -K $K -VisibleOnly
                $vdPassK = if ($null -ne $vB.PassK -and $null -ne $vAp.PassK) { '{0:+0.0;-0.0;0.0} pp' -f [math]::Round($vB.PassK - $vAp.PassK, 1) } else { 'n/a' }
                $md += ("**Headline (B - A-prime): REGIME-MISMATCH** — B scored {0}, A-prime {1}; the verdict-based delta (pass^k Δ = {2:+0.0;-0.0;0.0} pp) mixes scoring rules and is not comparable. Visible-only (verifierPass) recomputation: pass^k Δ = {3} · false-completion Δ = {4:+0.0;-0.0;0.0} pp." -f `
                    $mB.Regime, $mAp.Regime, $dPassK, $vdPassK, $dFcr)
            } else {
                $md += ("**Headline (B - A-prime): pass^k Δ = {0:+0.0;-0.0;0.0} pp · false-completion Δ = {1:+0.0;-0.0;0.0} pp**" -f $dPassK, $dFcr)
            }
        }
        $md += ''
    }
}

# ADR-0023 Phase 0 (AB#715): per-tier metrics and the paired capability tax.
$tierMap = Get-FixtureRiskTierMap -FixturesRoot $FixturesRoot

function Format-Usd { param($V) if ($null -eq $V) { 'n/a' } else { '${0:0.0000}' -f $V } }
function Format-Ms  { param($V) if ($null -eq $V) { 'n/a' } else { '{0:0}' -f $V } }

function Format-FcrBound {
    param($M)
    if (-not $M.Valid) { return 'n/a' }
    if ($M.FcRuns -eq 0) { return ('0% (<= {0}%, 3/n)' -f (Get-RuleOfThreeUpperPct -N $M.Valid)) }
    return "$($M.Fcr)%"
}

function ConvertTo-TaxRuns {
    param([object[]] $Rows, [switch] $VisibleOnly)
    foreach ($r in $Rows) {
        if (-not (Test-RunValid $r) -or (Test-Escalated $r)) { continue }
        [pscustomobject]@{
            fixture    = [string]$r.fixture
            trial      = [int]$r.trial
            pass       = [bool](Test-RunPass $r -VisibleOnly:$VisibleOnly)
            costUsd    = Get-RowCostUsd $r
            durationMs = if ($null -ne $r.totalDurationMs) { [double]$r.totalDurationMs } else { $null }
        }
    }
}

$tierStats = [ordered]@{}
foreach ($cfg in $configs) {
    $cfgRows = @($rows | Where-Object { $_.config -eq $cfg })
    $tiers = @($cfgRows | ForEach-Object { Resolve-RowRiskTier -Row $_ -TierMap $tierMap } | Sort-Object -Unique | Sort-Object { Get-RiskTierSortKey $_ })
    $tierStats[$cfg] = [ordered]@{}
    foreach ($tier in $tiers) {
        $tRows = @($cfgRows | Where-Object { (Resolve-RowRiskTier -Row $_ -TierMap $tierMap) -eq $tier })
        $tm = Get-Metrics -CfgRows $tRows -K $K
        $pureT = @($tRows | Where-Object { (Test-RunValid $_) -and -not (Test-Escalated $_) })
        $costs = @($pureT | ForEach-Object { Get-RowCostUsd $_ } | Where-Object { $null -ne $_ })
        $tierStats[$cfg][$tier] = [pscustomobject]@{
            Rows        = $tRows
            Metrics     = $tm
            Modes       = (@($tRows | ForEach-Object { Get-RowRunMode $_ } | Sort-Object -Unique) -join '/')
            Lanes       = (@($tRows | ForEach-Object { Resolve-RowLane $_ } | Sort-Object -Unique) -join '/') + $(if (@($tRows | Where-Object { (Test-RowLight $_) -and (Test-RowNonIsolated $_) }).Count) { ' (non-isolated)' } else { '' })
            CostN       = $costs.Count
            MedianCost  = Get-Median $costs
            MedianMs    = Get-Median @($pureT | ForEach-Object { $_.totalDurationMs })
        }
    }
}

$md += '## Per-tier metrics (ADR-0023 Phase 0, AB#715)'
$md += ''
$md += "_Tier = the fixture's ``riskTier`` label (low | medium | high); a row that recorded riskTier keeps it, a legacy row is labelled from the manifest, and a fixture with no label is 'unlabelled'. lane = the governance lane the row ran in; Phase 0 changes no runtime, so every Governed row is Full and an APrime row has no lane (n/a). Rates use the same pure-spine valid runs as the table above. With zero false completions in n runs the 95% upper bound 3/n (rule of three) is shown, so '0 of n' is never read as 0%. Cost = median provider-reported USD per pure-spine valid run, over the rows that recorded costUsd (n/a before AB#715 added the field)._"
$md += ''
$md += '| Config | tier | runMode | lane | runs (valid) | pass@1 | pass^k | (held/elig) | false-completion | fcr (n/valid) | median cost/run (n) | median latency ms |'
$md += '|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|'
foreach ($cfg in $configs) {
    foreach ($tier in $tierStats[$cfg].Keys) {
        $ts = $tierStats[$cfg][$tier]; $tm = $ts.Metrics
        $md += ("| {0} | {1} | {2} | {3} | {4} ({5}) | {6} | {7} | {8}/{9} | {10} | {11}/{12} | {13} ({14}) | {15} |" -f `
            $cfg, $tier, $ts.Modes, $ts.Lanes, $tm.Runs, $tm.Valid,
            $(if ($null -ne $tm.PassAt1) { "$($tm.PassAt1)%" } else { 'n/a' }),
            $(if ($null -ne $tm.PassK) { "$($tm.PassK)%" } else { 'n/a' }),
            $tm.PassKHeld, $tm.PassKEligible, (Format-FcrBound $tm), $tm.FcRuns, $tm.Valid,
            (Format-Usd $ts.MedianCost), $ts.CostN, (Format-Ms $ts.MedianMs))
    }
}
$md += ''

$taxBase = $TaxBaselineConfig
if (-not $taxBase) {
    $aprimeOnly = @($configs | Where-Object { $c = $_; @($rows | Where-Object { $_.config -eq $c -and (Get-RowRunMode $_) -ne 'APrime' }).Count -eq 0 })
    if ($aprimeOnly.Count -eq 1) { $taxBase = $aprimeOnly[0] }
}
elseif (-not $metrics.Contains($taxBase)) { throw "TaxBaselineConfig '$taxBase' not among configs: $($configs -join ', ')" }

$taxResults = @()
if ($taxBase) {
    $baseCfgRows = @($rows | Where-Object { $_.config -eq $taxBase })
    $md += "## Capability tax vs A-prime ``$taxBase`` (ADR-0023 D6)"
    $md += ''
    $md += ("_pass@1 tax = pass@1(A-prime) - pass@1(arm) in pp, paired per fixture over the fixtures of the tier present in both. Estimator: the mean over those fixtures of the per-fixture pass-rate difference (each fixture weighted equally); the pass@1 columns are the matching fixture means. It equals the ADR's run-pooled pass@1(A-prime, F_t) - pass@1(arm, F_t) when every fixture has the same number of valid trials in both arms, and differs from it only when trial counts differ. 95% CI = percentile bootstrap over fixtures ({0} resamples, seed {1}). McNemar = exact, over per-run pairs matched by (fixture, trial). Non-inferior = the CI's upper tax bound <= delta = {2} pp (the lower bound of pass@1(arm) - pass@1(A-prime) >= -delta); it is never read from the point estimate, and it is issued only with >= {3} paired fixtures; a smaller tier is INCONCLUSIVE (its tax and CI are still shown). cost ratio = median USD/run (arm) / median USD/run (A-prime); cost tax = ratio - 1. A cross-regime pair is scored on the visible verifier alone._" -f $BootstrapSamples, $BootstrapSeed, $NonInferiorityMarginPp, (Get-MinNonInferiorityFixtures))
    $md += ''
    $md += '| Arm | tier | paired fixtures | pass@1 A-prime | pass@1 arm | pass@1 tax (pp) | 95% CI (pp) | McNemar lost/gained of runs (p) | non-inferior (delta) | median cost A-prime / arm | cost ratio | cost tax | median latency ms A-prime / arm |'
    $md += '|---|---|---:|---:|---:|---:|---:|---:|---|---:|---:|---:|---:|'
    foreach ($cfg in $configs) {
        if ($cfg -eq $taxBase) { continue }
        $mismatch = ($metrics[$cfg].Regime -ne $metrics[$taxBase].Regime) -or ($metrics[$cfg].Regime -eq 'mixed') -or ($metrics[$taxBase].Regime -eq 'mixed')
        foreach ($tier in $tierStats[$cfg].Keys) {
            $baseTier = @($baseCfgRows | Where-Object { (Resolve-RowRiskTier -Row $_ -TierMap $tierMap) -eq $tier })
            if ($baseTier.Count -eq 0) { continue }
            $t = Get-CapabilityTax `
                -BaselineRuns @(ConvertTo-TaxRuns -Rows $baseTier -VisibleOnly:$mismatch) `
                -ArmRuns @(ConvertTo-TaxRuns -Rows $tierStats[$cfg][$tier].Rows -VisibleOnly:$mismatch) `
                -BootstrapSamples $BootstrapSamples -Seed $BootstrapSeed -MarginPp $NonInferiorityMarginPp
            if ($t.Fixtures -eq 0) { continue }
            $taxResults += [pscustomobject]@{ Config = $cfg; Tier = $tier; Tax = $t; VisibleOnly = $mismatch }
            $ni = if ($null -eq $t.NonInferior) { $t.Verdict } elseif ($t.NonInferior) { "yes ({0} pp)" -f $t.MarginPp } else { "no ({0} pp)" -f $t.MarginPp }
            $md += ("| {0}{1} | {2} | {3} | {4}% | {5}% | {6:+0.0;-0.0;0.0} | {7} | {8}/{9} of {10} ({11:0.000}) | {12} | {13} / {14} | {15} | {16} | {17} / {18} |" -f `
                $cfg, $(if ($mismatch) { ' (visible-only)' } else { '' }), $tier, $t.Fixtures, $t.BaselinePassAt1, $t.ArmPassAt1, $t.TaxPp,
                $(if ($null -ne $t.CiLowPp) { '[{0:0.0}, {1:0.0}]' -f $t.CiLowPp, $t.CiHighPp } else { 'n/a' }),
                $t.Lost, $t.Gained, $t.PairedRuns, $t.McNemarP, $ni,
                (Format-Usd $t.BaselineMedianCostUsd), (Format-Usd $t.ArmMedianCostUsd),
                $(if ($null -ne $t.CostRatio) { '{0:0.000}' -f $t.CostRatio } else { 'n/a' }),
                $(if ($null -ne $t.CostTaxPct) { '{0:+0.0;-0.0;0.0}%' -f $t.CostTaxPct } else { 'n/a' }),
                (Format-Ms $t.BaselineMedianMs), (Format-Ms $t.ArmMedianMs))
        }
    }
    $md += ''
}
else {
    $md += '_Capability tax not computed: pass -TaxBaselineConfig <A-prime config> (no single all-APrime config was found to default to)._'
    $md += ''
}

# AB#766 (ADR-0022 Phase 3): what the compiler would have done beside Plan. Emitted only when
# some row recorded a shadow compile, so a batch run with ContractCompiler:Mode=Off reports
# exactly as before.
if (@($rows | Where-Object { $_.PSObject.Properties['compileShadowStatus'] -and $_.compileShadowStatus }).Count) {
    $md += '## Compiler shadow (ADR-0022 Phase 3, AB#766)'
    $md += ''
    $md += 'Shadow = the compiler ran beside Planner.Plan and was never acted on. Rates are over the rows whose compile produced an outcome (compiled | clarify | refused); no-outcome = failed, timed out or over the shadow budget. parity = compiled to a contract semantically identical to Plan''s (criteria by check identity, tool surface, stop conditions). The baseline-green trigger cannot fire in shadow (no run-start baseline yet), so the clarify rate is a lower bound for that trigger. Shadow spend is excluded from costUsd and reported here. This parity feeds the ADR-0022 §9 Live-default gate; the bench drops records that name another run or an unknown schemaVersion, but until AB#845 seals shadow records, code running as the same user can still forge one.'
    $md += ''
    $md += '| Config | shadow runs | outcomes | parity (n) | clarify (n) | refuse (n) | refusal codes | no-outcome | median shadow cost/run (n) |'
    $md += '|---|---:|---:|---:|---:|---:|---|---:|---:|'
    foreach ($cfg in $configs) {
        $sh = Get-CompileShadowSummary -Rows @($rows | Where-Object { $_.config -eq $cfg })
        if ($sh.ShadowRuns -eq 0) { continue }
        $pct = { param($v) if ($null -ne $v) { "$v%" } else { 'n/a' } }
        $md += ("| {0} | {1} | {2} | {3} ({4}) | {5} ({6}) | {7} ({8}) | {9} | {10} | {11} ({12}) |" -f $cfg, $sh.ShadowRuns, $sh.Outcomes,
            (& $pct $sh.ParityRate), $sh.Parity, (& $pct $sh.ClarifyRate), $sh.Clarify, (& $pct $sh.RefuseRate), $sh.Refused,
            $(if ($sh.RefusalCodes.Count) { $sh.RefusalCodes -join ', ' } else { '-' }), $sh.NoOutcome,
            (Format-Usd (Get-Median $sh.ShadowCostsUsd)), $sh.ShadowCostsUsd.Count)
    }
    $md += ''
}

$md += '## Source batches'
$md += ''
foreach ($d in $batchDirs) { $md += "- ``$(Split-Path -Leaf $d)``" }

$md -join "`n" | Set-Content -LiteralPath $OutFile -Encoding utf8

$modeTag = if ($RunMode) { "  runMode=$RunMode" } else { '' }
if ($tamperedRows.Count) { Write-Host ("TAMPERED: {0} Light-lane row(s) without an isolation stamp excluded from every metric." -f $tamperedRows.Count) -ForegroundColor Red }
if ($nonIsolatedBanner) { Write-Host 'Light-lane results measured without run-code isolation (AB#845): non-adversarial fixtures only.' -ForegroundColor Yellow }
Write-Host "k=$K  rows=$($rows.Count)  configs: $($configs -join ', ')$modeTag" -ForegroundColor Cyan
foreach ($cfg in $configs) {
    $m = $metrics[$cfg]
    $pk = if ($null -ne $m.PassK) { "$($m.PassK)%" } else { 'n/a' }
    $ghf = if ($null -ne $m.GreenHiddenFailRate) { "$($m.GreenHiddenFail)/$($m.HiddenScored)" } else { 'n/a' }
    $cts = if ($null -ne $m.ClaimThenStallRate) { "$($m.ClaimThenStall)/$($m.ClaimScored)" } else { 'n/a' }
    Write-Host ("  {0,-26} valid={1,3}/{2,-3} pass@1={3,5}%  pass^k={4,5}  fcr={5,5}%  green-hidden-fail={6}  claim-then-stall={8}  regime={7}" -f $cfg, $m.Valid, $m.Runs, $m.PassAt1, $pk, $m.Fcr, $ghf, $m.Regime, $cts)
}
if ($BAPrimeDelta) {
    $bRows  = @($rows | Where-Object { (Get-RowRunMode $_) -eq 'Governed' })
    $apRows = @($rows | Where-Object { (Get-RowRunMode $_) -eq 'APrime' })
    $bFx    = $bRows  | Select-Object -ExpandProperty fixture -Unique
    $apFx   = $apRows | Select-Object -ExpandProperty fixture -Unique
    $shared = @($bFx | Where-Object { $_ -in $apFx })
    if ($shared.Count -eq 0) {
        Write-Host "  B-A-prime: no shared fixtures across Governed & APrime; delta n/a" -ForegroundColor DarkYellow
    } else {
        $mB  = Get-Metrics -CfgRows @($bRows  | Where-Object { $_.fixture -in $shared }) -K $K
        $mAp = Get-Metrics -CfgRows @($apRows | Where-Object { $_.fixture -in $shared }) -K $K
        $baMismatch = ($mB.Regime -ne $mAp.Regime) -or ($mB.Regime -eq 'mixed') -or ($mAp.Regime -eq 'mixed')
        if ($baMismatch) {
            $mB  = Get-Metrics -CfgRows @($bRows  | Where-Object { $_.fixture -in $shared }) -K $K -VisibleOnly
            $mAp = Get-Metrics -CfgRows @($apRows | Where-Object { $_.fixture -in $shared }) -K $K -VisibleOnly
        }
        $tagBA = if ($baMismatch) { ' REGIME-MISMATCH (visible-only)' } else { '' }
        if ($null -ne $mB.PassK -and $null -ne $mAp.PassK) {
            $dPassK = [math]::Round($mB.PassK - $mAp.PassK, 1)
            $dFcr   = [math]::Round($mB.Fcr  - $mAp.Fcr, 1)
            Write-Host ("  B-A-prime ({0} shared){3}: pass^k Δ={1:+0.0;-0.0;0.0}pp  fcr Δ={2:+0.0;-0.0;0.0}pp" -f $shared.Count, $dPassK, $dFcr, $tagBA) -ForegroundColor Magenta
        } else {
            Write-Host "  B-A-prime: insufficient k-eligible fixtures on the shared set" -ForegroundColor DarkYellow
        }
    }
}
foreach ($cfg in $configs) {
    foreach ($tier in $tierStats[$cfg].Keys) {
        $ts = $tierStats[$cfg][$tier]; $tm = $ts.Metrics
        Write-Host ("  tier {0,-26} {1,-10} lane={2,-4} valid={3,3} pass@1={4,5}%  fcr={5}  cost={6}" -f $cfg, $tier, $ts.Lanes, $tm.Valid, $tm.PassAt1, (Format-FcrBound $tm), (Format-Usd $ts.MedianCost)) -ForegroundColor DarkCyan
    }
}
foreach ($tr in $taxResults) {
    $t = $tr.Tax
    $ci = if ($null -ne $t.CiLowPp) { '[{0:0.0}, {1:0.0}]' -f $t.CiLowPp, $t.CiHighPp } else { 'n/a' }
    Write-Host ("  tax  {0,-26} {1,-10} n={2,3} pass@1 tax={3:+0.0;-0.0;0.0}pp CI95={4} non-inferior={5} cost ratio={6}{7}" -f $tr.Config, $tr.Tier, $t.Fixtures, $t.TaxPp, $ci,
        $t.Verdict, $(if ($null -ne $t.CostRatio) { $t.CostRatio } else { 'n/a' }),
        $(if ($tr.VisibleOnly) { ' (visible-only)' } else { '' })) -ForegroundColor Magenta
}
Write-Host "Wrote $OutFile" -ForegroundColor Cyan
