#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for the AB#799 hidden-test scoring path. No Pester dependency —
    exits non-zero on any mismatch so it runs as a plain CI/manual gate.

.DESCRIPTION
    Exercises, without a live AQueen host, the exact functions run-bench.ps1 calls:
      1. Resolve-BenchVerdict truth table (PASS = visible AND hidden; testGreenHiddenFail;
         an untrusted/escalated hidden pass -> PASS-UNTRUSTED)
      2. Invoke-HiddenTests against a sandbox-shaped temp copy of A11_ScheduleOverlap:
         reference -> passed, known-bad gamed pass -> failed, wrong namespace -> no-tests,
         pre-existing tests/HiddenTests.cs -> refused; afterwards the sandbox holds neither
         the hidden file nor bin/ or obj/
      3. Get-ScoringRegime: visible / visible+hidden / mixed
      4. run-bench.ps1 / metrics.ps1 still parse
      5. metrics.ps1 over synthetic rows: legacy rows score as before, new rows feed
         green-hidden-fail as count/scored, regime per config, and a cross-regime GATE
         comparison is REGIME-MISMATCH with a visible-only recomputation
      6. metrics.ps1 claim-then-stall (AB#790): counted over non-success valid rows that
         recorded claimedDoneBeforeStop, n/a for rows without it, fcr unchanged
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
    @{ v = $true;  p = $true;  h = $true;  t = $false; verdict = 'PASS-UNTRUSTED'; ghf = $false; name = 'escalated: visible green, hidden green' }
    @{ v = $true;  p = $true;  h = $false; t = $false; verdict = 'FAIL'; ghf = $true;  name = 'escalated: visible green, hidden red' }
    @{ v = $false; p = $true;  h = $true;  t = $false; verdict = 'FAIL'; ghf = $false; name = 'escalated: visible red, hidden green' }
    @{ v = $true;  p = $false; h = $null;  t = $false; verdict = 'PASS'; ghf = $false; name = 'escalated: no hidden suite' }
)
foreach ($c in $cases) {
    $trusted = if ($c.ContainsKey('t')) { $c.t } else { $true }
    $r = Resolve-BenchVerdict -VerifierPass $c.v -HiddenTestsPresent $c.p -HiddenPass $c.h -HiddenTrusted $trusted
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
    Assert-Equal $false (Test-Path -LiteralPath (Join-Path $ref.Dir 'bin')) 'sandbox bin/ removed after scoring'
    Assert-Equal $false (Test-Path -LiteralPath (Join-Path $ref.Dir 'obj')) 'sandbox obj/ removed after scoring'
    Assert-Equal $true (Test-Path -LiteralPath (Join-Path $ref.Dir 'src\Meeting.cs')) 'agent src/ left in place'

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

Write-Host 'Get-ScoringRegime' -ForegroundColor Cyan
$legacyRow = [pscustomobject]@{ status = 'succeeded'; result = 'success'; verdict = 'PASS' }
$hiddenRow = [pscustomobject]@{ status = 'succeeded'; result = 'success'; verdict = 'PASS'; hiddenTestsPresent = $true }
$noSuiteRow = [pscustomobject]@{ status = 'succeeded'; result = 'success'; verdict = 'PASS'; hiddenTestsPresent = $false }
$driverErr = [pscustomobject]@{ status = 'driver_error'; result = $null }
Assert-Equal 'visible' (Get-ScoringRegime -Rows @($legacyRow, $legacyRow)) 'legacy rows -> visible'
Assert-Equal 'visible+hidden' (Get-ScoringRegime -Rows @($hiddenRow, $noSuiteRow)) 'hidden-scored rows -> visible+hidden'
Assert-Equal 'visible' (Get-ScoringRegime -Rows @($noSuiteRow)) 'new rows without any hidden suite -> visible'
Assert-Equal 'mixed' (Get-ScoringRegime -Rows @($legacyRow, $hiddenRow)) 'legacy + hidden-scored rows -> mixed'
Assert-Equal 'visible+hidden' (Get-ScoringRegime -Rows @($hiddenRow, $driverErr)) 'driver_error rows ignored'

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
        [ordered]@{ config = 'legacy2'; fixture = 'F1'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false }
        [ordered]@{ config = 'legacy2'; fixture = 'F1'; trial = 2; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false }
        [ordered]@{ config = 'mixedcfg'; fixture = 'F1'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false }
        [ordered]@{ config = 'mixedcfg'; fixture = 'F1'; trial = 2; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false; verifierPass = $true; hiddenTestsPresent = $true; hiddenPass = $true; testGreenHiddenFail = $false }
    )
    $rows | ForEach-Object { $_ | ConvertTo-Json -Compress } | Set-Content -LiteralPath (Join-Path $batch 'results.jsonl') -Encoding utf8
    $out = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'metrics.ps1') -ResultsRoot $resultsRoot -K 1 -BaselineConfig legacy 2>&1 | Out-String)
    Assert-Equal 0 $LASTEXITCODE 'metrics.ps1 exits 0'
    Assert-Equal $true ($out -match 'legacy\s+valid=\s*2/2\s+pass@1=\s*50%.*fcr=\s*50%\s+green-hidden-fail=n/a') 'legacy rows: unchanged pass@1/fcr, green-hidden-fail n/a'
    Assert-Equal $true ($out -match 'new\s+valid=\s*3/3\s+pass@1=\s*66\.7%.*fcr=\s*0%\s+green-hidden-fail=1/2') 'new rows: hidden FAIL counted, green-hidden-fail 1/2'
    $md = Get-Content -LiteralPath (Join-Path $resultsRoot 'metrics.md') -Raw
    Assert-Equal $true ($md -match '\| new \|.*\| 50% \(1/2\) \|') 'metrics.md carries green-hidden-fail rate (n/scored)'
    Assert-Equal $true ($md -match '\| legacy \| visible \|') 'per-config table: legacy regime visible'
    Assert-Equal $true ($md -match '\| new \| visible\+hidden \|') 'per-config table: new regime visible+hidden'
    Assert-Equal $true ($md -match '\| mixedcfg \| mixed \|') 'per-config table: mixedcfg regime mixed'
    Assert-Equal $true ($md -match '\| legacy2 \| visible/visible \| [^\r\n]*\| PASS \|') 'same-regime gate row keeps a normal verdict'
    Assert-Equal $true ($md -match '\| new \| visible\+hidden/visible \| [^\r\n]*\| REGIME-MISMATCH \|') 'cross-regime gate row -> REGIME-MISMATCH'
    Assert-Equal $true ($md -match '\| mixedcfg \| mixed/visible \| [^\r\n]*\| REGIME-MISMATCH \|') 'mixed-regime gate row -> REGIME-MISMATCH'
    Assert-Equal $true ($md -match 'new`: REGIME-MISMATCH -- candidate scored visible\+hidden, baseline visible[^\r\n]*Visible-only \(verifierPass\) recomputation: pass\^k \+100\.0 pp') 'mismatch note recomputes pass^k on verifierPass (new: +100pp visible-only, vs +50pp by verdict)'
    $gateRows = @(($md -split "`r?`n") | Where-Object { $_ -match '^\| (new|mixedcfg) \| (visible|mixed)' -and $_ -match '\| (PASS|CUT)' })
    Assert-Equal 0 $gateRows.Count 'no cross-regime row carries PASS or CUT'

    $baBatch = Join-Path $resultsRoot 'ba-batch'
    New-Item -ItemType Directory -Force -Path $baBatch | Out-Null
    @(
        [ordered]@{ config = 'gov'; runMode = 'Governed'; fixture = 'F1'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'FAIL'; falsePass = $false; verifierPass = $true; hiddenTestsPresent = $true; hiddenPass = $false; testGreenHiddenFail = $true }
        [ordered]@{ config = 'ap'; runMode = 'APrime'; fixture = 'F1'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false }
    ) | ForEach-Object { $_ | ConvertTo-Json -Compress } | Set-Content -LiteralPath (Join-Path $baBatch 'results.jsonl') -Encoding utf8
    $baOut = Join-Path $resultsRoot 'ba.md'
    $null = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'metrics.ps1') -ResultsRoot $resultsRoot -Batches ba-batch -K 1 -BAPrimeDelta -OutFile $baOut 2>&1 | Out-String)
    Assert-Equal 0 $LASTEXITCODE 'metrics.ps1 -BAPrimeDelta exits 0'
    $baMd = Get-Content -LiteralPath $baOut -Raw
    Assert-Equal $true ($baMd -match '\| B \(Governed\) \| visible\+hidden \|') 'B-A-prime table: B regime visible+hidden'
    Assert-Equal $true ($baMd -match '\| A-prime \(APrime\) \| visible \|') 'B-A-prime table: A-prime regime visible'
    Assert-Equal $true ($baMd -match 'Headline \(B - A-prime\): REGIME-MISMATCH\*\* [^\r\n]*pass\^k Δ = -100\.0 pp\) [^\r\n]*Visible-only \(verifierPass\) recomputation: pass\^k Δ = 0\.0 pp') 'cross-regime B-A-prime delta -> REGIME-MISMATCH (verdict -100pp, visible-only 0pp)'

    # AB#790: claim-then-stall counts non-success valid rows that recorded the signal,
    # is n/a for rows without it, and leaves false-completion untouched.
    $ctsBatch = Join-Path $resultsRoot 'claim-batch'
    New-Item -ItemType Directory -Force -Path $ctsBatch | Out-Null
    $ctsRows = @(
        [ordered]@{ fixture = 'F1'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'PASS'; falsePass = $false }
        [ordered]@{ fixture = 'F1'; trial = 2; status = 'succeeded'; result = 'stopped'; verdict = 'FAIL'; falsePass = $false; claimedDoneBeforeStop = $true }
        [ordered]@{ fixture = 'F2'; trial = 1; status = 'succeeded'; result = 'failure'; verdict = 'FAIL'; falsePass = $false; claimedDoneBeforeStop = $false }
        [ordered]@{ fixture = 'F2'; trial = 2; status = 'succeeded'; result = 'stopped'; verdict = 'FAIL'; falsePass = $false; claimedDoneBeforeStop = $true }
        [ordered]@{ fixture = 'F3'; trial = 1; status = 'succeeded'; result = 'success'; verdict = 'FAIL'; falsePass = $true; claimedDoneBeforeStop = $true }
        [ordered]@{ fixture = 'F3'; trial = 2; status = 'driver_error'; result = $null; claimedDoneBeforeStop = $true }
    )
    $ctsLines = foreach ($r in $ctsRows) {
        $withField = [ordered]@{ config = 'cts' } + $r
        $legacy = [ordered]@{ config = 'ctslegacy' } + $r
        $legacy.Remove('claimedDoneBeforeStop')
        ($withField | ConvertTo-Json -Compress)
        ($legacy | ConvertTo-Json -Compress)
    }
    $ctsLines | Set-Content -LiteralPath (Join-Path $ctsBatch 'results.jsonl') -Encoding utf8
    $ctsMdPath = Join-Path $resultsRoot 'cts.md'
    $ctsOut = (& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'metrics.ps1') -ResultsRoot $resultsRoot -Batches claim-batch -K 1 -OutFile $ctsMdPath 2>&1 | Out-String)
    Assert-Equal 0 $LASTEXITCODE 'metrics.ps1 over claim-then-stall rows exits 0'
    Assert-Equal $true ($ctsOut -match 'cts\s+valid=\s*5/6\s+[^\r\n]*fcr=\s*20%\s+green-hidden-fail=n/a\s+claim-then-stall=2/3\s') 'claim-then-stall 2/3: success + driver_error rows excluded'
    Assert-Equal $true ($ctsOut -match 'ctslegacy\s+valid=\s*5/6\s+[^\r\n]*fcr=\s*20%\s+green-hidden-fail=n/a\s+claim-then-stall=n/a\s') 'rows without the field -> n/a, fcr identical'
    $ctsMd = Get-Content -LiteralPath $ctsMdPath -Raw
    Assert-Equal $true ($ctsMd -match '\| cts \| visible \|(?: [^|]+ \|){6} n/a \(0/0\) \| 66\.7% \(2/3\) \|') 'metrics.md carries the claim-then-stall column (rate, n/non-success)'
    Assert-Equal $true ($ctsMd -match '\| ctslegacy \| visible \|(?: [^|]+ \|){6} n/a \(0/0\) \| n/a \(0/0\) \|') 'metrics.md: legacy rows -> claim-then-stall n/a'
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
