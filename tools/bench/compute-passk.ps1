#requires -Version 7.0
[CmdletBinding()]
param(
    # Batch directory under results\ (or a glob/prefix). If omitted, the most
    # recent dir matching -ConfigPrefix is used.
    [string] $BatchDir,
    [string] $ResultsRoot = 'D:\git\AQueenApp\tools\bench\results',
    [string] $ConfigPrefix = 'qwen14b-passk'
)
$ErrorActionPreference = 'Stop'

if (-not $BatchDir) {
    $cand = Get-ChildItem -Path $ResultsRoot -Directory -Filter "$ConfigPrefix*" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $cand) { throw "No batch dir matching '$ConfigPrefix*' under $ResultsRoot." }
    $BatchDir = $cand.FullName
}
$jsonl = Join-Path $BatchDir 'results.jsonl'
if (-not (Test-Path $jsonl)) { throw "No results.jsonl in $BatchDir" }

$rows = Get-Content -LiteralPath $jsonl | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json }
Write-Host ("Batch: {0}" -f (Split-Path $BatchDir -Leaf))
Write-Host ("Rows : {0}" -f $rows.Count)

function Choose([int]$n,[int]$k) {
    if ($k -lt 0 -or $k -gt $n) { return [double]0 }
    if ($k -eq 0 -or $k -eq $n) { return [double]1 }
    $k = [math]::Min($k, $n - $k)
    $r = [double]1
    for ($i = 0; $i -lt $k; $i++) { $r = $r * ($n - $i) / ($i + 1) }
    return $r
}
# Unbiased pass@k for one fixture: 1 - C(n-c,k)/C(n,k); =1 when n-c<k.
function PassAtK([int]$n,[int]$c,[int]$k) {
    if ($n -lt $k) { return [double]'NaN' }
    if (($n - $c) -lt $k) { return [double]1 }
    return 1.0 - (Choose ($n-$c) $k) / (Choose $n $k)
}

# Group by fixture. completedN = trials reaching terminal state (status != driver_error).
# passes = verdict == 'PASS'. We report two denominators:
#   EXCL = drop driver_error trials (n = completedN)
#   FAIL = count driver_error trials as failures (n = totalN, c unchanged)
$byFix = $rows | Group-Object fixture | ForEach-Object {
    $g = $_.Group
    $total = @($g).Count
    $completed = @($g | Where-Object { $_.status -ne 'driver_error' }).Count
    $passes = @($g | Where-Object { $_.verdict -eq 'PASS' }).Count
    $cat = ($g[0].fixture -replace '^([ABC])\d.*','$1'); if ($cat.Length -ne 1) { $cat = '-' }
    [pscustomobject]@{
        fixture = $g[0].fixture; category = $cat
        total = $total; completed = $completed; passes = $passes
        driverErr = $total - $completed
    }
}

function Summarize($set, $label, $useDenom) {
    $ks = 1,2,3
    $acc = @{}; foreach ($k in $ks) { $acc[$k] = [System.Collections.Generic.List[double]]::new() }
    foreach ($f in $set) {
        $n = if ($useDenom -eq 'EXCL') { $f.completed } else { $f.total }
        foreach ($k in $ks) { $v = PassAtK $n $f.passes $k; if (-not [double]::IsNaN($v)) { $acc[$k].Add($v) } }
    }
    $cells = @($set).Count
    $line = foreach ($k in $ks) {
        $vals = $acc[$k]
        $mean = if ($vals.Count) { ($vals | Measure-Object -Average).Average } else { [double]'NaN' }
        '{0,-8}' -f ('{0:P0}' -f $mean)
    }
    Write-Host ("  {0,-28} pass@1/2/3:  {1}  (n_fix={2})" -f $label, ($line -join ' '), $cells)
}

Write-Host "`n=== pass@k  (driver_error EXCLUDED from denominator) ==="
Summarize $byFix 'ALL dev' 'EXCL'
foreach ($c in 'A','B','C') { Summarize (@($byFix | Where-Object category -eq $c)) "category $c" 'EXCL' }

Write-Host "`n=== pass@k  (driver_error COUNTED AS FAIL) ==="
Summarize $byFix 'ALL dev' 'FAIL'
foreach ($c in 'A','B','C') { Summarize (@($byFix | Where-Object category -eq $c)) "category $c" 'FAIL' }

$totTrials = @($rows).Count
$totPass = @($rows | Where-Object verdict -eq 'PASS').Count
$totDriver = @($rows | Where-Object status -eq 'driver_error').Count
$totFalse = @($rows | Where-Object falsePass -eq $true).Count
Write-Host ("`nRaw per-trial: {0}/{1} PASS = {2:P1}   | driver_error trials: {3}   | falsePass caught by gate: {4}" -f `
    $totPass, $totTrials, ($totPass/[math]::Max($totTrials,1)), $totDriver, $totFalse)

Write-Host "`n--- Per-fixture (passes/completed, driverErr) ---"
$byFix | Sort-Object category, fixture |
    Format-Table fixture, category, @{n='pass/comp';e={"$($_.passes)/$($_.completed)"}}, driverErr -Auto
