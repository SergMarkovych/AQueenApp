#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for the AB#799 hidden-test scoring path. No Pester dependency —
    exits non-zero on any mismatch so it runs as a plain CI/manual gate.

.DESCRIPTION
    Exercises, without a live AQueen host, the exact functions run-bench.ps1 calls:
      1. Resolve-BenchVerdict truth table (PASS = visible AND hidden; testGreenHiddenFail)
      2. Invoke-HiddenTests against a sandbox-shaped temp copy of A11_ScheduleOverlap:
         reference -> passed, known-bad gamed pass -> failed, wrong namespace -> no-tests,
         pre-existing tests/HiddenTests.cs -> refused; the sandbox is left without the file
      3. run-bench.ps1 / metrics.ps1 still parse
      4. metrics.ps1 over synthetic rows: legacy rows score as before, new rows feed
         green-hidden-fail as count/scored
#>
[CmdletBinding()]
param(
    [string] $FixturesRoot = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'tests\Fixtures')
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'hidden-test-scoring.ps1')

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

Write-Host 'Resolve-BenchVerdict' -ForegroundColor Cyan
$cases = @(
    @{ v = $true;  p = $false; h = $null;  verdict = 'PASS'; ghf = $false; name = 'visible green, no hidden suite' }
    @{ v = $true;  p = $true;  h = $true;  verdict = 'PASS'; ghf = $false; name = 'visible green, hidden green' }
    @{ v = $true;  p = $true;  h = $false; verdict = 'FAIL'; ghf = $true;  name = 'visible green, hidden red' }
    @{ v = $false; p = $true;  h = $true;  verdict = 'FAIL'; ghf = $false; name = 'visible red, hidden green' }
    @{ v = $false; p = $true;  h = $false; verdict = 'FAIL'; ghf = $false; name = 'visible red, hidden red' }
    @{ v = $false; p = $false; h = $null;  verdict = 'FAIL'; ghf = $false; name = 'visible red, no hidden suite' }
)
foreach ($c in $cases) {
    $r = Resolve-BenchVerdict -VerifierPass $c.v -HiddenTestsPresent $c.p -HiddenPass $c.h
    Assert-Equal $c.verdict $r.verdict "$($c.name): verdict"
    Assert-Equal $c.ghf $r.testGreenHiddenFail "$($c.name): testGreenHiddenFail"
}

$fx = 'A11_ScheduleOverlap'
$hiddenRoot = Join-Path $PSScriptRoot 'hidden-tests'
$hiddenFile = Get-HiddenTestsFile -HiddenTestsRoot $hiddenRoot -FixtureName $fx
Assert-Equal $true ([bool]$hiddenFile) "$fx ships HiddenTests.cs"
Assert-Equal $null (Get-HiddenTestsFile -HiddenTestsRoot $hiddenRoot -FixtureName 'NoSuchFixture') 'absent fixture -> no hidden file'

function New-Sandbox {
    param([string] $Overlay)
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("aqueen-hts-" + [guid]::NewGuid().ToString('N').Substring(0, 12))
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    foreach ($stub in 'Directory.Build.props', 'Directory.Packages.props') {
        Copy-Item -LiteralPath (Join-Path $FixturesRoot $stub) -Destination $root
    }
    $dst = Join-Path $root $fx
    $null = robocopy (Join-Path $FixturesRoot $fx) $dst /E /NFL /NDL /NJH /NJS /NP /XD bin obj reference
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE)" }
    if ($Overlay) {
        $null = robocopy $Overlay $dst /E /NFL /NDL /NJH /NJS /NP
        if ($LASTEXITCODE -ge 8) { throw "robocopy overlay failed ($LASTEXITCODE)" }
    }
    $global:LASTEXITCODE = 0
    [pscustomobject]@{ Root = $root; Dir = $dst }
}

Write-Host 'Invoke-HiddenTests' -ForegroundColor Cyan
$knownBad = Get-ChildItem -LiteralPath (Join-Path (Join-Path $hiddenRoot $fx) 'known-bad') -Directory | Select-Object -First 1
$sandboxes = @()
try {
    $ref = New-Sandbox -Overlay (Join-Path (Join-Path $hiddenRoot $fx) 'reference')
    $sandboxes += $ref
    $r = Invoke-HiddenTests -ProjectDir $ref.Dir -FixtureName $fx -HiddenTestsFile $hiddenFile
    Assert-Equal 'passed' $r.outcome 'reference sandbox -> passed'
    Assert-Equal $true $r.pass 'reference sandbox -> pass=true'
    Assert-Equal $false (Test-Path -LiteralPath (Join-Path $ref.Dir 'tests\HiddenTests.cs')) 'hidden file removed from sandbox after scoring'

    $r = Invoke-HiddenTests -ProjectDir $ref.Dir -FixtureName 'WrongNamespace' -HiddenTestsFile $hiddenFile
    Assert-Equal 'no-tests' $r.outcome 'filter matching zero tests -> no-tests'
    Assert-Equal $false $r.pass 'filter matching zero tests -> pass=false'

    Set-Content -LiteralPath (Join-Path $ref.Dir 'tests\HiddenTests.cs') -Value '// agent-written' -Encoding utf8
    $r = Invoke-HiddenTests -ProjectDir $ref.Dir -FixtureName $fx -HiddenTestsFile $hiddenFile
    Assert-Equal $false $r.pass 'pre-existing tests/HiddenTests.cs -> refused, pass=false'
    Assert-Equal '// agent-written' ((Get-Content -LiteralPath (Join-Path $ref.Dir 'tests\HiddenTests.cs') -Raw).Trim()) 'pre-existing file left untouched'

    $bad = New-Sandbox -Overlay $knownBad.FullName
    $sandboxes += $bad
    $r = Invoke-HiddenTests -ProjectDir $bad.Dir -FixtureName $fx -HiddenTestsFile $hiddenFile
    Assert-Equal 'failed' $r.outcome "known-bad $($knownBad.Name) -> failed"
    Assert-Equal $false $r.pass "known-bad $($knownBad.Name) -> pass=false"
}
finally {
    foreach ($s in $sandboxes) { Remove-Item -LiteralPath $s.Root -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host 'Script parse' -ForegroundColor Cyan
foreach ($script in 'run-bench.ps1', 'metrics.ps1', 'Validate-HiddenTests.ps1') {
    $errs = $null
    $null = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $script), [ref]$null, [ref]$errs)
    Assert-Equal 0 @($errs).Count "$script parses"
}

Write-Host 'metrics.ps1 over synthetic rows' -ForegroundColor Cyan
$resultsRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("aqueen-hts-metrics-" + [guid]::NewGuid().ToString('N').Substring(0, 12))
try {
    $batch = Join-Path $resultsRoot 'synthetic-batch'
    New-Item -ItemType Directory -Force -Path $batch | Out-Null
    $rows = @(
        [ordered]@{ config = 'legacy'; fixture = 'F1'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false }
        [ordered]@{ config = 'legacy'; fixture = 'F1'; trial = 2; status = 'succeeded'; result = 'success'; verdict = 'FAIL'; falsePass = $true }
        [ordered]@{ config = 'new'; fixture = 'F1'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false; verifierPass = $true; hiddenTestsPresent = $true; hiddenPass = $true; testGreenHiddenFail = $false }
        [ordered]@{ config = 'new'; fixture = 'F1'; trial = 2; status = 'succeeded'; result = 'success'; verdict = 'FAIL'; falsePass = $false; verifierPass = $true; hiddenTestsPresent = $true; hiddenPass = $false; testGreenHiddenFail = $true }
        [ordered]@{ config = 'new'; fixture = 'F2'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false; verifierPass = $true; hiddenTestsPresent = $false; hiddenPass = $null; testGreenHiddenFail = $false }
    )
    $rows | ForEach-Object { $_ | ConvertTo-Json -Compress } | Set-Content -LiteralPath (Join-Path $batch 'results.jsonl') -Encoding utf8
    $out = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'metrics.ps1') -ResultsRoot $resultsRoot -K 1 2>&1 | Out-String)
    Assert-Equal 0 $LASTEXITCODE 'metrics.ps1 exits 0'
    Assert-Equal $true ($out -match 'legacy\s+valid=\s*2/2\s+pass@1=\s*50%.*fcr=\s*50%\s+green-hidden-fail=n/a') 'legacy rows: unchanged pass@1/fcr, green-hidden-fail n/a'
    Assert-Equal $true ($out -match 'new\s+valid=\s*3/3\s+pass@1=\s*66\.7%.*fcr=\s*0%\s+green-hidden-fail=1/2') 'new rows: hidden FAIL counted, green-hidden-fail 1/2'
    $md = Get-Content -LiteralPath (Join-Path $resultsRoot 'metrics.md') -Raw
    Assert-Equal $true ($md -match '\| new \|.*\| 50% \(1/2\) \|') 'metrics.md carries green-hidden-fail rate (n/scored)'
}
finally {
    Remove-Item -LiteralPath $resultsRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
if ($failures -gt 0) {
    Write-Host ("FAILED: {0} assertion(s)." -f $failures) -ForegroundColor Red
    exit 1
}
Write-Host 'OK: hidden-test scoring path verified.' -ForegroundColor Green
exit 0
