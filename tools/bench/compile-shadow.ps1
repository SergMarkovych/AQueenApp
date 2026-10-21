#requires -Version 7.0
<#
.SYNOPSIS
    ADR-0022 Phase 3 (AB#766) helpers: the compiler shadow's bench columns and parity
    numbers. Functions only, no top-level side effects, so run-bench.ps1, metrics.ps1 and
    compile-shadow.Tests.ps1 can all dot-source it.

.DESCRIPTION
    * Read-CompileShadowRecord     runs/<runId>/compile-shadow.json, or null when the run has
                                   none (ContractCompiler:Mode=Off, an APrime run, a runtime
                                   older than Phase 3, or an unreadable file) or when the record
                                   names another run or an unknown schemaVersion.
    * Get-CompileShadowRowFields   the additive row columns taken from that record. All null
                                   when there is no record.
    * Get-RunCostSplit             the run's cost from GET /api/runs/{id}/agents with the
                                   compiler-shadow actor taken out: costUsd keeps the meaning
                                   it has under Off (what the run itself spent) and
                                   shadowCostUsd carries the shadow's spend on its own.
    * Get-DriverRunTimeoutSec      the driver's per-run poll deadline: -PerRunTimeoutSec plus
                                   the shadow's own bound when the host runs Governed runs in
                                   ContractCompiler:Mode=Shadow, because the shadow compile runs
                                   before the Ant and can use up to ShadowTimeoutSeconds.
    * Get-CompileShadowSummary     per-config parity, clarify and refuse rates over the rows
                                   whose compile produced an outcome (compiled | clarify |
                                   refused); failed, timed-out and budget-exhausted compiles
                                   are counted apart as no-outcome. Parity = a compiled
                                   contract semantically identical to Plan's. This parity
                                   feeds the ADR-0022 §9 Live-default gate; until AB#845 seals
                                   shadow records, same-user run code can still forge one.
#>

$script:CompileShadowActor = 'compiler-shadow'
$script:ShadowOutcomeStatuses = @('compiled', 'clarify', 'refused')

# The record must name the run it sits under and carry a schema version this reader knows;
# anything else is a copied or foreign file and is read as no record (warned, not trusted).
# This stops accidents, not forgery: code running as the same user can still write a
# matching record until AB#845 seals shadow records.
$script:KnownShadowSchemaVersions = @(1)

function Read-CompileShadowRecord {
    [CmdletBinding()]
    param([string] $RunsRoot, [string] $RunId)
    if (-not $RunsRoot -or -not $RunId) { return $null }
    $path = Join-Path (Join-Path $RunsRoot $RunId) 'compile-shadow.json'
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try { $record = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json } catch { return $null }
    if (-not $record) { return $null }
    $recordRunId = if ($record.PSObject.Properties['runId']) { [string]$record.runId } else { $null }
    if ($recordRunId -ne $RunId) {
        Write-Warning ("compile-shadow.json under run {0} names run '{1}'; ignored." -f $RunId, $recordRunId)
        return $null
    }
    $version = if ($record.PSObject.Properties['schemaVersion']) { $record.schemaVersion } else { $null }
    if ($null -eq $version -or $script:KnownShadowSchemaVersions -notcontains [int]$version) {
        Write-Warning ("compile-shadow.json for run {0} has unknown schemaVersion '{1}'; ignored." -f $RunId, $version)
        return $null
    }
    return $record
}

function Get-CompileShadowRowFields {
    param($Record)
    $has = { param($name) $Record -and $Record.PSObject.Properties[$name] -and $null -ne $Record.$name }
    [ordered]@{
        compileShadowStatus      = if (& $has 'status') { [string]$Record.status } else { $null }
        compileShadowParity      = if (& $has 'parity') { [bool]$Record.parity } else { $null }
        compileShadowDifferences = if (& $has 'differences') { @($Record.differences) } else { $null }
        compileShadowRefusalCode = if (& $has 'refusalCode') { [string]$Record.refusalCode } else { $null }
        compileShadowTriggers    = if (& $has 'triggers') { @($Record.triggers) } else { $null }
        compileShadowModelCalls  = if (& $has 'modelCalls') { [int]$Record.modelCalls } else { $null }
    }
}

function ConvertFrom-UsdMoney {
    param($Money)
    if (-not $Money -or [string]$Money.currency -ne 'USD' -or $null -eq $Money.amount -or [string]$Money.amount -eq '') { return $null }
    $value = 0.0
    if (-not [double]::TryParse([string]$Money.amount, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref] $value)) { return $null }
    return $value
}

# A missing or non-USD total is n/a, never a fabricated $0. A run with no compiler-shadow
# actor has no shadow spend to report (null); its costUsd is the total, as before Phase 3.
function Get-RunCostSplit {
    param($Agents)
    $total = if ($Agents -and $Agents.PSObject.Properties['totals']) { ConvertFrom-UsdMoney $Agents.totals.cost } else { $null }
    $shadowEntry = if ($Agents -and $Agents.PSObject.Properties['agents']) {
        @($Agents.agents) | Where-Object { $_ -and [string]$_.actorId -eq $script:CompileShadowActor } | Select-Object -First 1
    } else { $null }
    $shadow = if ($shadowEntry) { ConvertFrom-UsdMoney $shadowEntry.cost } else { $null }
    $run = $total
    if ($null -ne $total -and $shadowEntry) {
        $run = if ($null -ne $shadow) { [math]::Max(0.0, $total - $shadow) } else { $null }
    }
    [pscustomobject]@{ costUsd = $run; shadowCostUsd = $shadow }
}

function Get-DriverRunTimeoutSec {
    param([int] $PerRunTimeoutSec, [string] $CompilerMode, [string] $RunMode, [int] $ShadowTimeoutSec)
    if ($CompilerMode -eq 'Shadow' -and $RunMode -ne 'APrime') { return $PerRunTimeoutSec + [math]::Max(0, $ShadowTimeoutSec) }
    return $PerRunTimeoutSec
}

function Get-CompileShadowSummary {
    param([object[]] $Rows)
    $shadowRows = @($Rows | Where-Object { $_ -and $_.PSObject.Properties['compileShadowStatus'] -and $_.compileShadowStatus })
    $outcomes = @($shadowRows | Where-Object { $script:ShadowOutcomeStatuses -contains [string]$_.compileShadowStatus })
    $count = { param($status) @($shadowRows | Where-Object { [string]$_.compileShadowStatus -eq $status }).Count }
    $rate = { param($n) if ($outcomes.Count) { [math]::Round(100.0 * $n / $outcomes.Count, 1) } else { $null } }
    $parity = @($outcomes | Where-Object { $_.compileShadowParity -eq $true }).Count
    $clarify = & $count 'clarify'
    $refused = & $count 'refused'
    $codes = @($shadowRows | Where-Object { $_.PSObject.Properties['compileShadowRefusalCode'] -and $_.compileShadowRefusalCode } |
        Group-Object { [string]$_.compileShadowRefusalCode } | Sort-Object Name | ForEach-Object { '{0}:{1}' -f $_.Name, $_.Count })
    $costs = @($shadowRows | Where-Object { $_.PSObject.Properties['shadowCostUsd'] -and $null -ne $_.shadowCostUsd } | ForEach-Object { [double]$_.shadowCostUsd })
    [pscustomobject]@{
        ShadowRuns      = $shadowRows.Count
        Outcomes        = $outcomes.Count
        Compiled        = & $count 'compiled'
        Parity          = $parity
        ParityRate      = & $rate $parity
        Clarify         = $clarify
        ClarifyRate     = & $rate $clarify
        Refused         = $refused
        RefuseRate      = & $rate $refused
        NoOutcome       = $shadowRows.Count - $outcomes.Count
        RefusalCodes    = $codes
        ShadowCostsUsd  = $costs
    }
}
