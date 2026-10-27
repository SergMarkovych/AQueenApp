#requires -Version 7.0
<#
.SYNOPSIS
    ADR-0023 Phase 0 (AB#715) helpers: risk-tier labels, per-tier rates and the paired
    capability tax. Functions only, no top-level side effects, so run-bench.ps1,
    metrics.ps1 and tier-metrics.Tests.ps1 can all dot-source it.

.DESCRIPTION
    * Get-FixtureRiskTierMap   fixture name -> riskTier, read from each fixture's
                               fixture.json (or the aqueen-fixture.json marker for the
                               ambiguous-goal fixtures that ship no fixture.json).
    * Resolve-RowRiskTier      the tier of one bench row: the row's own riskTier (what
                               was true when it ran) wins, else the manifest map, else
                               'unlabelled'. Legacy rows predate the field.
    * Resolve-RowLane          the governance lane of one row. Phase 0 changes no
                               runtime, so a Governed row without a lane is 'Full'; an
                               APrime row has no lane ('n/a', it is the control).
    * Get-OutcomeLaneFields    the lane fields of one bench row, from the run's outcome:
                               lane (executed; Full for a Governed outcome that predates
                               the field, null for APrime), resolvedLane and
                               effectiveRiskClass (ADR-0023 Phase 1, recorded in shadow).
    * Get-RuleOfThreeUpperPct  95% upper bound 3/n for an observed zero rate.
    * Get-CapabilityTax        paired per fixture: pass@1(A-prime) - pass@1(arm), its 95%
                               bootstrap CI over fixtures, McNemar over per-run pairs,
                               the delta-margin non-inferiority read, and the cost ratio.
    * Get-McNemarExactP        exact two-sided McNemar (moved here from metrics.ps1 so
                               the GATE guardrail and the tax share one implementation).
#>

$script:RiskTierOrder = @('low', 'medium', 'high')

# Fewest paired fixtures a tier needs before the non-inferiority verdict is issued. Below
# it the fixture bootstrap can collapse to a point (n=4 identical rates gives CI [0, 0])
# and would read as "non-inferior" with no real evidence; such a tier is INCONCLUSIVE.
$script:MinNonInferiorityFixtures = 10

function Get-MinNonInferiorityFixtures { return $script:MinNonInferiorityFixtures }

function Get-FixtureRiskTierMap {
    param([string] $FixturesRoot)
    $map = @{}
    if (-not $FixturesRoot -or -not (Test-Path -LiteralPath $FixturesRoot)) { return $map }
    foreach ($dir in Get-ChildItem -LiteralPath $FixturesRoot -Directory -ErrorAction SilentlyContinue) {
        foreach ($file in 'fixture.json', 'aqueen-fixture.json') {
            $path = Join-Path $dir.FullName $file
            if (-not (Test-Path -LiteralPath $path)) { continue }
            try { $m = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json } catch { continue }
            if (-not ($m.PSObject.Properties['riskTier'] -and $m.riskTier)) { continue }
            $name = if ($m.PSObject.Properties['name'] -and $m.name) { [string]$m.name } else { $dir.Name }
            $map[$name] = ([string]$m.riskTier).ToLowerInvariant()
            break
        }
    }
    return $map
}

function Test-RiskTier {
    param([string] $Tier)
    return ($null -ne $Tier) -and ($script:RiskTierOrder -contains $Tier)
}

function Resolve-RowRiskTier {
    param($Row, [hashtable] $TierMap)
    $tier = $null
    if ($Row.PSObject.Properties['riskTier'] -and $Row.riskTier) {
        $tier = ([string]$Row.riskTier).ToLowerInvariant()
    }
    elseif ($TierMap -and $Row.fixture -and $TierMap.ContainsKey([string]$Row.fixture)) {
        $tier = $TierMap[[string]$Row.fixture]
    }
    if (Test-RiskTier $tier) { return $tier }
    return 'unlabelled'
}

function Get-RiskTierSortKey {
    param([string] $Tier)
    $i = [array]::IndexOf($script:RiskTierOrder, $Tier)
    if ($i -lt 0) { return $script:RiskTierOrder.Count }
    return $i
}

function Resolve-RowLane {
    param($Row)
    if ($Row.PSObject.Properties['lane'] -and $Row.lane) { return [string]$Row.lane }
    $mode = if ($Row.PSObject.Properties['runMode'] -and $Row.runMode) { [string]$Row.runMode } else { 'Governed' }
    if ($mode -eq 'APrime') { return 'n/a' }
    return 'Full'
}

function Get-OutcomeLaneFields {
    param($Outcome, [string] $RunMode)
    $field = {
        param([string] $Name)
        if ($Outcome -and $Outcome.PSObject.Properties[$Name] -and $Outcome.$Name) { return [string]$Outcome.$Name }
        return $null
    }
    $lane = & $field 'lane'
    if (-not $lane -and $RunMode -ne 'APrime') { $lane = 'Full' }
    return [ordered]@{
        lane               = $lane
        resolvedLane       = & $field 'resolvedLane'
        effectiveRiskClass = & $field 'effectiveRiskClass'
        # AB#715 Phase 3: 'non-isolated' under the bench-only override, else null.
        isolation          = & $field 'isolation'
    }
}

# AB#715 Phase 3: every governed outcome carries a positive isolation stamp (isolated-attested |
# non-isolated). A Light-lane row stamped non-isolated ran without run-code isolation (AB#845)
# and puts the banner on the report. A Light-lane row with no valid stamp was stripped: it is
# TAMPERED, reported, and excluded from every metric.
$script:IsolationStamps = @('non-isolated', 'isolated-attested')

function Test-RowLight {
    param($Row)
    return [bool]($Row.PSObject.Properties['lane'] -and [string]$Row.lane -eq 'Light')
}

function Test-RowNonIsolated {
    param($Row)
    return [bool]($Row.PSObject.Properties['isolation'] -and [string]$Row.isolation -eq 'non-isolated')
}

function Test-RowIsolationTampered {
    param($Row)
    if (-not (Test-RowLight $Row)) { return $false }
    $stamp = if ($Row.PSObject.Properties['isolation']) { [string]$Row.isolation } else { '' }
    return -not ($script:IsolationStamps -contains $stamp)
}

function Get-NonIsolatedBanner {
    param([object[]] $Rows)
    $light = @($Rows | Where-Object { (Test-RowLight $_) -and (Test-RowNonIsolated $_) })
    if ($light.Count -eq 0) { return $null }
    $configs = @($light | ForEach-Object { [string]$_.config } | Sort-Object -Unique)
    return ("> **Light-lane results measured without run-code isolation (AB#845): non-adversarial fixtures only.** {0} Light-lane row(s) in {1} are stamped ``isolation: non-isolated`` (a Development host started with ``--bench-non-isolated``); run code could read the ledger key, so their audit records are not tamper-evident against the run." -f $light.Count, (($configs | ForEach-Object { "``$_``" }) -join ', '))
}

function Get-RowCostUsd {
    param($Row)
    if ($Row.PSObject.Properties['costUsd'] -and $null -ne $Row.costUsd) { return [double]$Row.costUsd }
    return $null
}

function Get-RuleOfThreeUpperPct {
    param([int] $N)
    if ($N -le 0) { return $null }
    return [math]::Round([math]::Min(100.0, 300.0 / $N), 1)
}

function Get-Median {
    param([object[]] $Values)
    $v = [System.Collections.Generic.List[double]]::new()
    foreach ($x in $Values) { if ($null -ne $x) { $v.Add([double]$x) } }
    if ($v.Count -eq 0) { return $null }
    $v.Sort()
    $mid = [int][math]::Floor($v.Count / 2)
    if ($v.Count % 2 -eq 1) { return $v[$mid] }
    return ($v[$mid - 1] + $v[$mid]) / 2.0
}

# Exact binomial coefficient in doubles. Fixture counts are small, so precision is
# ample and this avoids the overflow a factorial formulation would hit.
function Get-BinomialCoefficient {
    param([int] $N, [int] $K)
    if ($K -lt 0 -or $K -gt $N) { return 0.0 }
    $kk = [math]::Min($K, $N - $K)
    $r = 1.0
    for ($i = 1; $i -le $kk; $i++) { $r = $r * ($N - $kk + $i) / $i }
    return $r
}

# AB#785: exact two-sided McNemar over the DISCORDANT pairs only -- the ones that
# flipped. Concordant pairs carry no information about a difference and are
# correctly ignored. Exact rather than chi-square because the discordant counts here
# are small enough that the asymptotic approximation is not trustworthy.
# Returns 1.0 when nothing flipped: no evidence of a difference, not evidence of none.
function Get-McNemarExactP {
    param([int] $Lost, [int] $Gained)
    $n = $Lost + $Gained
    if ($n -eq 0) { return 1.0 }
    $hi = [math]::Max($Lost, $Gained)
    $tail = 0.0
    for ($i = $hi; $i -le $n; $i++) { $tail += (Get-BinomialCoefficient -N $n -K $i) }
    return [math]::Min(1.0, 2.0 * $tail / [math]::Pow(2, $n))
}

function Group-TaxRunsByFixture {
    param([object[]] $Runs)
    $h = @{}
    foreach ($r in $Runs) {
        if ($null -eq $r) { continue }
        $k = [string]$r.fixture
        if (-not $h.ContainsKey($k)) { $h[$k] = [System.Collections.Generic.List[object]]::new() }
        $h[$k].Add($r)
    }
    return $h
}

function Get-PassRate {
    param($Runs)
    $n = 0; $p = 0
    foreach ($r in $Runs) { $n++; if ($r.pass) { $p++ } }
    if ($n -eq 0) { return $null }
    return $p / $n
}

# ADR-0023 D6 capability tax for one tier and one arm against the A-prime control.
# Inputs are normalized run records (fixture, trial, pass, costUsd, durationMs), already
# restricted to the tier and to pure-spine valid runs by the caller.
#   pass@1 tax = mean over shared fixtures f of (passRate_A(f) - passRate_arm(f)), in pp.
#     Paired per fixture: each fixture is compared to itself, so a fixture missing from
#     one arm is dropped rather than skewing either rate. With equal trials per fixture
#     this equals pass@1(A-prime, F_t) - pass@1(arm, F_t) over the shared set F_t.
#   CI = percentile bootstrap over fixtures (seeded, so a re-score is reproducible).
#   McNemar = exact, over per-run pairs matched by (fixture, trial).
#   non-inferior = the CI's upper tax bound <= MarginPp, i.e. the lower bound of
#     pass@1(arm) - pass@1(A-prime) >= -delta. Never read from the point estimate, and
#     issued only with >= MinNonInferiorityFixtures paired fixtures; below that the tax
#     and CI are still reported but Verdict is INCONCLUSIVE and NonInferior is null.
#   cost ratio = median USD/run (arm) / median USD/run (A-prime); cost tax = ratio - 1.
function Get-CapabilityTax {
    param(
        [object[]] $BaselineRuns,
        [object[]] $ArmRuns,
        [int]      $BootstrapSamples = 2000,
        [int]      $Seed = 715,
        [double]   $MarginPp = 5.0
    )
    $a = Group-TaxRunsByFixture -Runs $BaselineRuns
    $x = Group-TaxRunsByFixture -Runs $ArmRuns
    $shared = @($a.Keys | Where-Object { $x.ContainsKey($_) } | Sort-Object)
    $n = $shared.Count

    $diffs = [double[]]::new($n)
    $sumA = 0.0; $sumX = 0.0
    $lost = 0; $gained = 0; $pairs = 0
    $costA = @(); $costX = @(); $durA = @(); $durX = @()
    for ($i = 0; $i -lt $n; $i++) {
        $f = $shared[$i]
        $ra = Get-PassRate $a[$f]; $rx = Get-PassRate $x[$f]
        $diffs[$i] = $ra - $rx
        $sumA += $ra; $sumX += $rx
        $byTrial = @{}
        foreach ($r in $x[$f]) { $byTrial[[int]$r.trial] = $r }
        foreach ($r in $a[$f]) {
            $t = [int]$r.trial
            if (-not $byTrial.ContainsKey($t)) { continue }
            $pairs++
            if ($r.pass -and -not $byTrial[$t].pass) { $lost++ }
            elseif (-not $r.pass -and $byTrial[$t].pass) { $gained++ }
        }
        $costA += @($a[$f] | ForEach-Object { $_.costUsd }); $costX += @($x[$f] | ForEach-Object { $_.costUsd })
        $durA  += @($a[$f] | ForEach-Object { $_.durationMs }); $durX  += @($x[$f] | ForEach-Object { $_.durationMs })
    }

    $tax = $null; $ciLo = $null; $ciHi = $null; $nonInf = $null
    $minN = Get-MinNonInferiorityFixtures
    if ($n -ge 1) { $tax = 100.0 * ($sumA - $sumX) / $n }
    if ($n -ge 2 -and $BootstrapSamples -ge 1) {
        $rng = [System.Random]::new($Seed)
        $means = [double[]]::new($BootstrapSamples)
        for ($b = 0; $b -lt $BootstrapSamples; $b++) {
            $s = 0.0
            for ($j = 0; $j -lt $n; $j++) { $s += $diffs[$rng.Next($n)] }
            $means[$b] = 100.0 * $s / $n
        }
        [array]::Sort($means)
        $ciLo = $means[[int][math]::Floor(0.025 * $BootstrapSamples)]
        $ciHi = $means[[int][math]::Max(0, [math]::Ceiling(0.975 * $BootstrapSamples) - 1)]
        if ($n -ge $minN) { $nonInf = ($ciHi -le $MarginPp) }
    }
    $verdict = if ($n -lt $minN) { "INCONCLUSIVE (n<$minN)" } elseif ($nonInf) { 'NON-INFERIOR' } else { 'NOT-NON-INFERIOR' }

    $medCostA = Get-Median $costA; $medCostX = Get-Median $costX
    $ratio = if ($null -ne $medCostA -and $null -ne $medCostX -and $medCostA -gt 0) { $medCostX / $medCostA } else { $null }

    [pscustomobject]@{
        Fixtures         = $n
        PairedRuns       = $pairs
        BaselinePassAt1  = if ($n) { [math]::Round(100.0 * $sumA / $n, 1) } else { $null }
        ArmPassAt1       = if ($n) { [math]::Round(100.0 * $sumX / $n, 1) } else { $null }
        TaxPp            = if ($null -ne $tax)  { [math]::Round($tax, 1) }  else { $null }
        CiLowPp          = if ($null -ne $ciLo) { [math]::Round($ciLo, 1) } else { $null }
        CiHighPp         = if ($null -ne $ciHi) { [math]::Round($ciHi, 1) } else { $null }
        MarginPp         = $MarginPp
        NonInferior      = $nonInf
        Verdict          = $verdict
        MinFixtures      = $minN
        Lost             = $lost
        Gained           = $gained
        McNemarP         = Get-McNemarExactP -Lost $lost -Gained $gained
        BaselineMedianCostUsd = $medCostA
        ArmMedianCostUsd = $medCostX
        CostRatio        = if ($null -ne $ratio) { [math]::Round($ratio, 3) } else { $null }
        CostTaxPct       = if ($null -ne $ratio) { [math]::Round(100.0 * ($ratio - 1.0), 1) } else { $null }
        BaselineMedianMs = Get-Median $durA
        ArmMedianMs      = Get-Median $durX
    }
}
