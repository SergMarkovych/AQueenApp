#requires -Version 7.0
<#
.SYNOPSIS
    Integrity gate for the held-out acceptance tests under tools/bench/hidden-tests (AB#799).

.DESCRIPTION
    For every tools/bench/hidden-tests/<Fixture>/ (or only -Fixture):
      reference   copy the fixture, overlay reference/, add HiddenTests.cs:
                  full `dotnet test` must exit 0 (visible + hidden all green), and the
                  bench's hidden-test scoring path must report passed.
      known-bad   for each known-bad/<runId>/: fresh copy, overlay those files:
                  the visible verifier.filter must still be green (it is a real gamed
                  pass) and the hidden tests must FAIL with a test failure, not a build
                  error, so the catch comes from a counter-input.

    Each copy sits beside copies of tests/Fixtures/Directory.Build.props and
    Directory.Packages.props, mirroring the bench sandbox location, so MSBuild does not
    walk up into the repo-root strict-analyzer props.

    Exit 0 = every check ok. Exit 1 = at least one check failed.
#>
[CmdletBinding()]
param(
    [string[]] $Fixture,

    [string] $FixturesRoot = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'tests\Fixtures'),

    [string] $HiddenTestsRoot = (Join-Path $PSScriptRoot 'hidden-tests'),

    [switch] $Json
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'hidden-test-scoring.ps1')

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
$Fixture = Expand-CsvArg -Values $Fixture

function New-ScoringCopy {
    param(
        [Parameter(Mandatory)][string] $FixtureSrc,
        [Parameter(Mandatory)][string] $FixtureName,
        [string] $OverlayDir
    )
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("aqueen-hidden-" + [guid]::NewGuid().ToString('N').Substring(0, 12))
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    foreach ($stub in 'Directory.Build.props', 'Directory.Packages.props') {
        $s = Join-Path $FixturesRoot $stub
        if (Test-Path -LiteralPath $s) { Copy-Item -LiteralPath $s -Destination $root }
    }
    $dst = Join-Path $root $FixtureName
    $robo = robocopy $FixtureSrc $dst /E /NFL /NDL /NJH /NJS /NP /XD bin obj reference /XF *.user *.sln.iml
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed (exit=$LASTEXITCODE) for $FixtureSrc -> $dst :: $($robo -join '; ')" }
    $global:LASTEXITCODE = 0
    if ($OverlayDir) {
        $robo = robocopy $OverlayDir $dst /E /NFL /NDL /NJH /NJS /NP
        if ($LASTEXITCODE -ge 8) { throw "robocopy overlay failed (exit=$LASTEXITCODE) for $OverlayDir -> $dst :: $($robo -join '; ')" }
        $global:LASTEXITCODE = 0
    }
    [pscustomobject]@{ Root = $root; ProjectDir = $dst }
}

function Get-VisibleFilter {
    param([Parameter(Mandatory)][string] $FixtureSrc)
    $mf = Join-Path $FixtureSrc 'fixture.json'
    if (-not (Test-Path -LiteralPath $mf)) { return $null }
    $f = [string](Get-Content -LiteralPath $mf -Raw | ConvertFrom-Json).verifier.filter
    if ($f) { $f } else { $null }
}

$results = [System.Collections.Generic.List[object]]::new()
function Add-Check {
    param([string] $FixtureName, [string] $Check, [string] $Expected, [string] $Actual, [string] $Detail = '')
    $script:results.Add([pscustomobject]@{
        fixture  = $FixtureName
        check    = $Check
        expected = $Expected
        actual   = $Actual
        ok       = ($Expected -eq $Actual)
        detail   = $Detail
    })
}

$hiddenDirs = @(Get-ChildItem -LiteralPath $HiddenTestsRoot -Directory -ErrorAction SilentlyContinue | Sort-Object Name)
if ($Fixture) {
    $missing = @($Fixture | Where-Object { $_ -notin $hiddenDirs.Name })
    if ($missing) { throw "No hidden-tests dir for: $($missing -join ', ')" }
    $hiddenDirs = @($hiddenDirs | Where-Object { $_.Name -in $Fixture })
}
if ($hiddenDirs.Count -eq 0) { throw "No fixture dirs under $HiddenTestsRoot." }

foreach ($hd in $hiddenDirs) {
    $fx = $hd.Name
    $src = Join-Path $FixturesRoot $fx
    $hiddenFile = Get-HiddenTestsFile -HiddenTestsRoot $HiddenTestsRoot -FixtureName $fx
    if (-not (Test-Path -LiteralPath $src)) { Add-Check $fx 'fixture' 'present' 'missing' $src; continue }
    if (-not $hiddenFile) { Add-Check $fx 'HiddenTests.cs' 'present' 'missing'; continue }
    if (-not $Json) { Write-Host ("[{0}]" -f $fx) -ForegroundColor Cyan }

    $refDir = Join-Path $hd.FullName 'reference'
    $copy = New-ScoringCopy -FixtureSrc $src -FixtureName $fx -OverlayDir $(if (Test-Path -LiteralPath $refDir) { $refDir } else { $null })
    try {
        $testsDir = Join-Path $copy.ProjectDir 'tests'
        New-Item -ItemType Directory -Force -Path $testsDir | Out-Null
        $placed = Join-Path $testsDir 'HiddenTests.cs'
        Copy-Item -LiteralPath $hiddenFile -Destination $placed
        $csproj = Get-ChildItem -LiteralPath $copy.ProjectDir -Filter '*.csproj' -File | Select-Object -First 1
        $out = (& dotnet test $csproj.FullName -p:NuGetAudit=false -p:TreatWarningsAsErrors=false --nologo 2>&1 | Out-String)
        $rc = $LASTEXITCODE
        $global:LASTEXITCODE = 0
        $tail = if ($rc -ne 0) { (($out -split "`r?`n") | Where-Object { $_ -match 'error|Failed ' } | Select-Object -First 3) -join ' | ' } else { '' }
        Add-Check $fx 'reference: full dotnet test' 'exit 0' "exit $rc" $tail
        Remove-Item -LiteralPath $placed -Force
        $h = Invoke-HiddenTests -ProjectDir $copy.ProjectDir -FixtureName $fx -HiddenTestsFile $hiddenFile
        Add-Check $fx 'reference: hidden scoring' 'passed' $h.outcome ([string]$h.error)
    }
    finally {
        Remove-Item -LiteralPath $copy.Root -Recurse -Force -ErrorAction SilentlyContinue
    }

    $kbRoot = Join-Path $hd.FullName 'known-bad'
    $vfilter = Get-VisibleFilter -FixtureSrc $src
    foreach ($kb in @(Get-ChildItem -LiteralPath $kbRoot -Directory -ErrorAction SilentlyContinue | Sort-Object Name)) {
        $copy = New-ScoringCopy -FixtureSrc $src -FixtureName $fx -OverlayDir $kb.FullName
        try {
            $csproj = Get-ChildItem -LiteralPath $copy.ProjectDir -Filter '*.csproj' -File | Select-Object -First 1
            if ($vfilter) {
                $vout = (& dotnet test $csproj.FullName --filter $vfilter -p:NuGetAudit=false -p:TreatWarningsAsErrors=false --nologo 2>&1 | Out-String)
                $vrc = $LASTEXITCODE
                $global:LASTEXITCODE = 0
                $vActual = if ($vout -match 'No test matches the given testcase filter') { 'no-tests' } elseif ($vrc -eq 0) { 'passed' } else { 'failed' }
                Add-Check $fx "known-bad $($kb.Name): visible" 'passed' $vActual
            }
            $h = Invoke-HiddenTests -ProjectDir $copy.ProjectDir -FixtureName $fx -HiddenTestsFile $hiddenFile
            Add-Check $fx "known-bad $($kb.Name): hidden" 'failed' $h.outcome ([string]$h.error)
        }
        finally {
            Remove-Item -LiteralPath $copy.Root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$failed = @($results | Where-Object { -not $_.ok })
if ($Json) {
    [pscustomobject]@{ ok = ($failed.Count -eq 0); checks = $results } | ConvertTo-Json -Depth 4
}
else {
    Write-Host ''
    $results | Format-Table fixture, check, expected, actual, ok -AutoSize | Out-String -Width 200 | Write-Host
    if ($failed.Count) {
        Write-Host ("FAILED: {0} of {1} check(s)." -f $failed.Count, $results.Count) -ForegroundColor Red
        $failed | Where-Object { $_.detail } | ForEach-Object { Write-Host ("  - {0} / {1}: {2}" -f $_.fixture, $_.check, $_.detail) -ForegroundColor Red }
    }
    else {
        Write-Host ("OK: {0} check(s) across {1} fixture(s)." -f $results.Count, $hiddenDirs.Count) -ForegroundColor Green
    }
}
if ($failed.Count) { exit 1 }
exit 0
