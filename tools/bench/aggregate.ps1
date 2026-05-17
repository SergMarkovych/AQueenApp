#requires -Version 7.0
[CmdletBinding()]
param(
    [string]   $ResultsRoot = 'D:\git\AQueenApp\tools\bench\results',
    [string[]] $Batches,
    [string]   $OutFile,
    [string[]] $ConfigOrder
)

$ErrorActionPreference = 'Stop'

# pwsh -File passes array args as separate string tokens with literal commas;
# normalize so the playbook's `-ConfigOrder a, b, c, d` and `a,b,c,d` both work.
function Expand-CsvArg {
    param([string[]] $Values)
    if (-not $Values) { return @() }
    $out = @()
    foreach ($v in $Values) {
        if ($null -eq $v) { continue }
        $parts = ($v -split ',') | ForEach-Object { $_.Trim() } | Where-Object { $_ }
        $out += $parts
    }
    return ,$out
}
$ConfigOrder = Expand-CsvArg -Values $ConfigOrder
$Batches     = Expand-CsvArg -Values $Batches

if (-not $OutFile) { $OutFile = Join-Path $ResultsRoot 'aggregate.md' }

$batchDirs = if ($Batches) {
    $Batches | ForEach-Object { Join-Path $ResultsRoot $_ }
} else {
    Get-ChildItem -LiteralPath $ResultsRoot -Directory -ErrorAction SilentlyContinue |
        Sort-Object Name |
        ForEach-Object { $_.FullName }
}

if (-not $batchDirs -or $batchDirs.Count -eq 0) {
    throw "No batches found under $ResultsRoot."
}

$rows = foreach ($dir in $batchDirs) {
    $jsonl = Join-Path $dir 'results.jsonl'
    if (-not (Test-Path -LiteralPath $jsonl)) {
        Write-Host "  skip (no results.jsonl): $dir" -ForegroundColor DarkYellow
        continue
    }
    Get-Content -LiteralPath $jsonl | ForEach-Object {
        if ($_ -and $_.Trim()) { $_ | ConvertFrom-Json }
    }
}

if (-not $rows -or @($rows).Count -eq 0) {
    throw "No result rows loaded."
}

$rows = @($rows)
$configs  = $rows | Select-Object -ExpandProperty config -Unique | Sort-Object
if ($ConfigOrder) {
    $configs = $ConfigOrder + ($configs | Where-Object { $_ -notin $ConfigOrder })
}
$fixtures = $rows | Select-Object -ExpandProperty fixture -Unique | Sort-Object

function Get-Median {
    param([double[]] $Values)
    if (-not $Values -or $Values.Count -eq 0) { return $null }
    $sorted = @($Values | Sort-Object)
    $n = $sorted.Count
    if ($n -eq 1) { return [double]$sorted[0] }
    if ($n % 2 -eq 1) { return [double]$sorted[[int][math]::Floor($n / 2)] }
    return ([double]$sorted[$n / 2 - 1] + [double]$sorted[$n / 2]) / 2.0
}

function Get-StdDev {
    param([double[]] $Values)
    if (-not $Values -or $Values.Count -lt 2) { return $null }
    $mean = ($Values | Measure-Object -Average).Average
    $sumSq = 0.0
    foreach ($v in $Values) { $sumSq += [math]::Pow($v - $mean, 2) }
    return [math]::Sqrt($sumSq / ($Values.Count - 1))
}

# Build cells keyed by "$config|$fixture".
$cells = @{}
foreach ($cfg in $configs) {
    foreach ($fx in $fixtures) {
        $cellRows = @($rows | Where-Object { $_.config -eq $cfg -and $_.fixture -eq $fx })
        $trials = $cellRows.Count
        $passes = @($cellRows | Where-Object { $_.result -eq 'success' }).Count
        $durs   = @($cellRows | Where-Object { $null -ne $_.totalDurationMs } | ForEach-Object { [double]$_.totalDurationMs })
        $median = Get-Median -Values $durs
        $stdev  = Get-StdDev -Values $durs
        $cells["$cfg|$fx"] = [pscustomobject]@{
            Trials   = $trials
            Passes   = $passes
            MedianMs = if ($null -ne $median) { [int]$median } else { $null }
            StdDevMs = if ($null -ne $stdev)  { [int]$stdev  } else { $null }
        }
    }
}

# Per-config totals.
$totals = foreach ($cfg in $configs) {
    $cfgRows = @($rows | Where-Object { $_.config -eq $cfg })
    $trials  = $cfgRows.Count
    $passes  = @($cfgRows | Where-Object { $_.result -eq 'success' }).Count
    [pscustomobject]@{
        Config = $cfg
        Pass   = "$passes/$trials"
        Rate   = if ($trials -gt 0) { [math]::Round(100.0 * $passes / $trials, 1) } else { 0 }
    }
}

# Render markdown.
$md = @()
$md += "# Multi-trial bench aggregate"
$md += ''
$md += ("Generated {0} from {1} batch(es)." -f (Get-Date -Format o), @($batchDirs).Count)
$md += ''
$md += '## Pass rates by (model, fixture)'
$md += ''
$header = '| Fixture | ' + (($configs | ForEach-Object { $_ }) -join ' | ') + ' |'
$sep    = '|---|' + (($configs | ForEach-Object { '---' }) -join '|') + '|'
$md += $header
$md += $sep
foreach ($fx in $fixtures) {
    $line = "| $fx |"
    foreach ($cfg in $configs) {
        $c = $cells["$cfg|$fx"]
        $cell = if ($c.Trials -eq 0) {
            '—'
        } else {
            $base = "{0}/{1}" -f $c.Passes, $c.Trials
            if ($null -ne $c.MedianMs) { $base += " ({0}ms)" -f $c.MedianMs }
            $base
        }
        $line += " $cell |"
    }
    $md += $line
}
$md += ''
$md += '## Per-config totals'
$md += ''
$md += '| Config | Pass | Pass rate |'
$md += '|---|---|---:|'
foreach ($t in $totals) {
    $md += ("| {0} | {1} | {2}% |" -f $t.Config, $t.Pass, $t.Rate)
}
$md += ''
$md += '## Wall-time variance (median ms, stddev ms)'
$md += ''
$md += $header
$md += $sep
foreach ($fx in $fixtures) {
    $line = "| $fx |"
    foreach ($cfg in $configs) {
        $c = $cells["$cfg|$fx"]
        $cell = if ($c.Trials -eq 0 -or $null -eq $c.MedianMs) {
            '—'
        } elseif ($null -eq $c.StdDevMs) {
            "{0}ms" -f $c.MedianMs
        } else {
            "{0}ms ±{1}ms" -f $c.MedianMs, $c.StdDevMs
        }
        $line += " $cell |"
    }
    $md += $line
}
$md += ''
$md += '## Source batches'
$md += ''
foreach ($d in $batchDirs) {
    $md += "- ``$(Split-Path -Leaf $d)``"
}

$md -join "`n" | Set-Content -LiteralPath $OutFile -Encoding utf8

Write-Host "Configs:  $($configs -join ', ')" -ForegroundColor Cyan
Write-Host "Fixtures: $($fixtures -join ', ')" -ForegroundColor Cyan
Write-Host "Rows:     $(@($rows).Count)" -ForegroundColor Cyan
$totals | Format-Table | Out-String | Write-Host
Write-Host "Wrote $OutFile" -ForegroundColor Cyan
