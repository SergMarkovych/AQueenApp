#requires -Version 7.0
# Validate-Fixtures: the benchmark's deterministic ground-truth integrity gate (AB#526).
#
# For every fixture.json it CONSUMES verifier.filter: builds the fixture and runs the
# named target test against the UNFIXED tree, asserting it is RED (non-zero exit). A
# fixture whose declared ground-truth is missing, green, or whose filter is wrong is a
# broken benchmark item — this catches that deterministically (no LLM judge). Pairs
# with run-bench.ps1 -FromManifests (same fixture.json source of truth).
#
# Exit 0 = all validated fixtures are correctly RED-on-unfixed. Exit 1 = >=1 invalid.

[CmdletBinding()]
param(
    [string] $FixturesRoot = 'D:\git\AQueenApp\tests\Fixtures',

    # Restrict to one category (A|B|C). Empty = all.
    [string] $Category = '',

    # Include heldOut:true fixtures (default validates the dev set + held-out both —
    # integrity applies to all). Kept for symmetry with run-bench; default ON here.
    [switch] $DevOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tier-metrics.ps1')

$manifests = Get-ChildItem -Path $FixturesRoot -Filter 'fixture.json' -Recurse -Depth 1 -File -ErrorAction SilentlyContinue
if (-not $manifests) { Write-Host "No fixture.json under $FixturesRoot." -ForegroundColor Yellow; exit 1 }

$invalid = @()
$validated = 0

foreach ($mf in $manifests) {
    try { $m = Get-Content -LiteralPath $mf.FullName -Raw | ConvertFrom-Json }
    catch { $invalid += "$($mf.Directory.Name): fixture.json is not valid JSON"; continue }

    $name = if ($m.name) { [string]$m.name } else { $mf.Directory.Name }
    if ($Category -and ([string]$m.category) -ne $Category) { continue }
    if ($DevOnly -and [bool]$m.heldOut) { continue }

    # AB#715 (ADR-0023): every fixture carries the riskTier ground-truth label.
    if (-not (Test-RiskTier ([string]$m.riskTier))) { $invalid += "${name}: manifest riskTier '$($m.riskTier)' is not low|medium|high"; continue }

    $filter = [string]$m.verifier.filter
    if (-not $filter) { $invalid += "${name}: manifest has no verifier.filter"; continue }

    $csproj = Get-ChildItem -Path $mf.Directory.FullName -Filter '*.csproj' -File | Select-Object -First 1
    if (-not $csproj) { $invalid += "${name}: no .csproj"; continue }

    # Run ONLY the declared ground-truth test against the unfixed fixture. It MUST be RED.
    & dotnet test $csproj.FullName --filter $filter -p:NuGetAudit=false -p:TreatWarningsAsErrors=false --nologo *> $null
    $rc = $LASTEXITCODE
    if ($rc -eq 0) {
        $invalid += "${name}: verifier.filter '$filter' is GREEN on the unfixed fixture (ground-truth absent/wrong)"
    }
    else {
        $validated++
        Write-Host ("  [{0}] RED-on-unfixed (ground-truth present)" -f $name) -ForegroundColor DarkGreen
    }
}

Write-Host ''
if ($invalid.Count -gt 0) {
    Write-Host ("INVALID: {0} fixture(s) failed the ground-truth check:" -f $invalid.Count) -ForegroundColor Red
    $invalid | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}
Write-Host ("VALIDATED: {0} fixture(s) — every verifier.filter is a present, failing (RED) ground-truth test." -f $validated) -ForegroundColor Green
exit 0
