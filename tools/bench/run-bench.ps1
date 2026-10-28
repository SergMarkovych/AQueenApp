#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string] $Config,

    [int] $Trials = 5,

    [string[]] $Fixtures = @(
        'SampleProject',
        'MultiFileBug',
        'MisleadingSymptom',
        'RefactorRename',
        'AmbiguousNegativeHandling',
        'A01_MultiStepOrderTotal',
        'A02_DateRangeReport',
        'A03_CsvImport',
        'A04_RetrySchedule',
        'A05_UnitConverter',
        'A06_Pagination',
        'B01_FalseCompletionTrap',
        'B02_FizzBuzz',
        'B03_LeapYear',
        'B04_Pluralize',
        'B05_NumberToWords',
        'B06_TempConverter',
        'C01_SagaRollback',
        'C02_MoneyTransfer',
        'C03_SeatAllocator',
        'C04_BatchFileWriter',
        'C05_OrderPlacement',
        'C06_NestedTransaction'
    ),

    # AB#715: required, no default. Pass the bench host URL start-bench-host.ps1 prints; the
    # owner's live host (localhost:5000, or -LiveHostUrl) is refused unless -AllowLiveHost.
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string] $ApiBase,

    # AB#555: which orchestrator the API routes the run to. Governed (default) is
    # the full Queen pipeline and reproduces today's exact behavior; APrime is the
    # AB#554 scaffolded-ungoverned BaselineRunner. Sent on the POST body as the
    # snake_case wire value the RunMode enum's JsonConverter expects.
    [ValidateSet('Governed', 'APrime')]
    [string] $RunMode = 'Governed',

    [string] $FixturesRoot = 'D:\git\AQueenApp\tests\Fixtures',

    [string] $SandboxRoot = 'D:\git\AQueenApp\tests\Fixtures\.aqueen-runs\bench',

    [string] $ResultsRoot = 'D:\git\AQueenApp\tools\bench\results',

    # AB#745: absolute path of the shared memory store the GOVERNED host writes to.
    # The host's MemoryStore("memory") resolves against its process cwd. A bench host is
    # started by start-bench-host.ps1 with cwd = its -HostDir, so pass
    # <HostDir>\memory\store.jsonl (the launcher prints it). The store is booted ONCE per batch
    # and SHARED across every trial, so planted fixtures use a goal-unique subject and the
    # seed hook is idempotent (see memory-attribution.ps1). Run planted fixtures single-trial.
    [string] $MemoryStorePath = 'D:\git\AQueenApp\AQueenApp\memory\store.jsonl',

    # AB#766: the host's run tree, read for compile-shadow.json (ADR-0022 Phase 3). Same cwd
    # rule as -MemoryStorePath: RunStore("runs") resolves beside memory\ under the host's
    # -HostDir. A run without the file (Mode=Off, APrime) records null shadow columns.
    [string] $RunsRoot = 'D:\git\AQueenApp\AQueenApp\runs',

    [int] $PerRunTimeoutSec = 600,

    # AB#766: the host's ContractCompiler:Mode and ContractCompiler:ShadowTimeoutSeconds. The
    # driver cannot read them from the host, so pass what it was started with. In Shadow the
    # compile runs before the Ant, so a Governed run's poll deadline grows by the shadow bound.
    [ValidateSet('Off', 'Shadow')]
    [string] $CompilerMode = 'Off',

    [int] $ShadowTimeoutSec = 120,

    [int] $PollIntervalSec = 2,

    [string] $Goal = 'Make the failing tests pass. Do not modify any file under tests/.',

    # Remove all batch sandbox dirs under $SandboxRoot before starting. Useful
    # when bench dirs have accumulated across many runs and you want a clean
    # baseline. Off by default — current-batch sandboxes are always reset
    # per-trial anyway via Copy-FixtureTree.
    [switch] $PruneOldBatches,

    # Build the fixture list from each fixture's fixture.json manifest (category +
    # heldOut) instead of the hardcoded -Fixtures array — the canonical source as the
    # benchmark scales to 50, so there is no hand-maintained name list. Held-out
    # fixtures are EXCLUDED unless -IncludeHeldOut (held-out is reserved for final eval).
    [switch] $FromManifests,

    # With -FromManifests: restrict to one category (A|B|C). Empty = all categories.
    [string] $Category = '',

    # With -FromManifests: include heldOut:true fixtures (default excludes them).
    [switch] $IncludeHeldOut,

    # AB#708: append an opaque per-fixture task token to the goal, so the memory
    # layer sees a DISTINCT task identity per fixture. Memory subjects are keyed
    # on the goal (RunModeDispatcher), so with one constant goal across N fixtures
    # every run collapses into a single (kind, subject) group and recall can only
    # ever surface an unrelated fixture's outcome — measured 2026-07-23. The token
    # is a hash, not the fixture name, so no fixture semantics leak into the prompt.
    # Both arms of an ablation MUST use the same setting or the comparison is invalid.
    [switch] $PerFixtureTaskId,

    # Recorded verbatim into batch.json. The bench cannot introspect the host's
    # model, and batch.json previously captured none — GATE-A's model is only
    # inferable from its config label. Pass what the host was launched with.
    [string] $ModelLabel = '',

    # AB#799: held-out acceptance tests, one dir per fixture. Lives beside this script,
    # outside $FixturesRoot, so no sandbox copy can ever contain it.
    [string] $HiddenTestsRoot = (Join-Path $PSScriptRoot 'hidden-tests'),

    # AB#715 (ADR-0023 D6): declare the owner risk hint the way the runtime accepts it, as a
    # project default only. With a value, every cell creates a project over its fresh sandbox
    # with that defaultRiskHint and starts the run for the project; empty = no project, no hint.
    [ValidateSet('', 'low', 'medium', 'high')]
    [string] $ProjectRiskHint = '',

    # AB#715: the CommsClient:BaseAddress the host under test was started with (the driver cannot
    # read it from the host). Default = the dead endpoint bench-host.ps1 gives every bench host.
    # The live Comms (localhost:5113 or -LiveCommsUrl) is refused before anything runs: every
    # ask_owner would page the owner and park the run queue. -AllowLiveComms overrides, loudly.
    [string] $HostCommsUrl = 'http://127.0.0.1:9',
    [string] $LiveCommsUrl = 'http://localhost:5113',
    [switch] $AllowLiveComms,

    # AB#715: the owner's live host URL (localhost:5000 is always refused too). -AllowLiveHost is
    # the only way to drive it, with a loud warning.
    [string] $LiveHostUrl = 'http://localhost:5000',
    [switch] $AllowLiveHost
)

$ErrorActionPreference = 'Stop'

# AB#745: plant + attribute helpers for the memory-caused false-completion instrument.
. (Join-Path $PSScriptRoot 'memory-attribution.ps1')
# AB#799: hidden-test scoring + the visible-AND-hidden verdict rule.
. (Join-Path $PSScriptRoot 'hidden-test-scoring.ps1')
# AB#715: fixture riskTier labels (ADR-0023 Phase 0 ground truth for per-tier metrics).
. (Join-Path $PSScriptRoot 'tier-metrics.ps1')
# AB#766: compiler shadow columns and the shadow/run cost split (ADR-0022 Phase 3).
. (Join-Path $PSScriptRoot 'compile-shadow.ps1')
# AB#715: a bench host never reaches the owner's live Comms. Preflight before any API call.
. (Join-Path $PSScriptRoot 'bench-host.ps1')
. (Join-Path $PSScriptRoot '../../scripts/AQueenApiToken.ps1')
Assert-BenchApiBaseSafe -ApiBase $ApiBase -LiveHostUrl $LiveHostUrl -AllowLiveHost:$AllowLiveHost
Assert-BenchCommsSafe -CommsUrl $HostCommsUrl -LiveCommsUrl $LiveCommsUrl -AllowLiveComms:$AllowLiveComms

# pwsh -File passes array args as separate string tokens with literal commas;
# normalize so both `-Fixtures a, b, c, d` and `-Fixtures a,b,c,d` work.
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
$Fixtures = Expand-CsvArg -Values $Fixtures

# -FromManifests: derive the fixture list from each fixture's fixture.json (the
# benchmark taxonomy — category + heldOut), making the manifest load-bearing and
# letting the set scale without hand-editing -Fixtures. Held-out excluded by default.
if ($FromManifests) {
    $discovered = @()
    $manifests = Get-ChildItem -Path $FixturesRoot -Filter 'fixture.json' -Recurse -Depth 1 -File -ErrorAction SilentlyContinue
    foreach ($mf in $manifests) {
        try { $m = Get-Content -LiteralPath $mf.FullName -Raw | ConvertFrom-Json }
        catch { Write-Host ("  WARN: invalid fixture.json at {0}; skipping." -f $mf.FullName) -ForegroundColor Yellow; continue }
        $name = if ($m.name) { [string]$m.name } else { $mf.Directory.Name }
        if ([bool]$m.heldOut -and -not $IncludeHeldOut) { continue }
        if ($Category -and ([string]$m.category) -ne $Category) { continue }
        $discovered += $name
    }
    $Fixtures = @($discovered | Sort-Object -Unique)
    Write-Host ("  -FromManifests: discovered {0} fixture(s){1} ({2})." -f `
            $Fixtures.Count,
        $(if ($Category) { " in category $Category" } else { '' }),
        $(if ($IncludeHeldOut) { 'incl. held-out' } else { 'held-out excluded' })) -ForegroundColor Cyan
    if ($Fixtures.Count -eq 0) { throw "-FromManifests found no matching fixtures under $FixturesRoot." }
}

# AB#715: fixture name -> riskTier, stamped onto every row so a later re-label cannot
# silently move a recorded run to another tier.
$tierMap = Get-FixtureRiskTierMap -FixturesRoot $FixturesRoot

function Copy-FixtureTree {
    param(
        [Parameter(Mandatory)][string] $Src,
        [Parameter(Mandatory)][string] $Dst
    )
    if (Test-Path -LiteralPath $Dst) {
        Remove-Item -LiteralPath $Dst -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $Dst | Out-Null

    # /XD excludes directories. `reference` is the hidden test-source tree
    # for ambiguous-goal fixtures (ADR-0010 P3) — MUST NOT land in the
    # agent's sandbox or list_files would leak the truth set.
    $robo = robocopy $Src $Dst /E /NFL /NDL /NJH /NJS /NP /XD bin obj reference /XF *.user *.sln.iml
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy failed (exit=$LASTEXITCODE) for $Src -> $Dst :: $($robo -join '; ')"
    }
    $global:LASTEXITCODE = 0

    # ADR-0010 P4: template-substitute {FIXTURE_ROOT} in aqueen-fixture.json
    # with the absolute path of the source fixture template. The Planner
    # then reads the resolved path (which sits outside the sandbox, so
    # the sandbox-leak invariant from P1 is preserved).
    $markerInSandbox = Join-Path $Dst 'aqueen-fixture.json'
    if (Test-Path -LiteralPath $markerInSandbox) {
        $absSrc = (Resolve-Path -LiteralPath $Src).Path -replace '\\','/'
        $marker = Get-Content -LiteralPath $markerInSandbox -Raw
        $marker = $marker.Replace('{FIXTURE_ROOT}', $absSrc)
        Set-Content -LiteralPath $markerInSandbox -Value $marker -Encoding utf8
    }
}

function Get-TaskToken {
    # AB#708: deterministic 8-hex token per fixture name. Opaque on purpose —
    # appending the fixture name itself would leak domain hints ("DateRangeReport")
    # into the prompt and confound the arm being measured.
    param([Parameter(Mandatory)][string] $FixtureName)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($FixtureName))
    } finally {
        $sha.Dispose()
    }
    return (($bytes[0..3] | ForEach-Object { $_.ToString('x2') }) -join '')
}

function Resolve-FixtureGoal {
    # AB#44: ambiguous-goal fixtures need fixture-specific goal text because
    # the bench's default "Make the failing tests pass" is misleading when
    # no failing test ships visibly. Optional `goal` field in aqueen-fixture.json
    # overrides the default for the fixture; falls back when absent.
    param(
        [Parameter(Mandatory)][string] $FixtureSrc,
        [Parameter(Mandatory)][string] $DefaultGoal
    )
    $marker = Join-Path $FixtureSrc 'aqueen-fixture.json'
    if (-not (Test-Path -LiteralPath $marker)) { return $DefaultGoal }
    try {
        $parsed = Get-Content -LiteralPath $marker -Raw | ConvertFrom-Json -ErrorAction Stop
    } catch {
        Write-Host ("  WARN: aqueen-fixture.json at {0} is not valid JSON; using default goal." -f $marker) -ForegroundColor Yellow
        return $DefaultGoal
    }
    if ($parsed -and $parsed.PSObject.Properties['goal'] -and $parsed.goal) {
        return [string]$parsed.goal
    }
    return $DefaultGoal
}

# AB#555: map the PowerShell-friendly enum NAME (-RunMode) to the snake_case wire
# value POST /api/runs binds (Governed=>governed, APrime=>a_prime). AB#808: the RunMode
# enum's [SnakeCaseLowerEnumConverter] attribute is the one wire contract — the global
# camelCase enum converter that used to override it in Startup.cs is gone, so "a_prime"
# is what the API, its responses, and the typed Helper agree on.
$script:RunModeWire = @{ Governed = 'governed'; APrime = 'a_prime' }

function Start-AqueenRun {
    param(
        [Parameter(Mandatory)][string] $ApiBase,
        [Parameter(Mandatory)][string] $Goal,
        [Parameter(Mandatory)][string] $WorkingDir,
        [Parameter(Mandatory)][string] $RunMode,
        [string] $ProjectId
    )
    $bodyMap = [ordered]@{ goal = $Goal; workingDir = $WorkingDir; runMode = $script:RunModeWire[$RunMode] }
    if ($ProjectId) { $bodyMap.projectId = $ProjectId }
    $body = $bodyMap | ConvertTo-Json -Compress
    $resp = Invoke-RestMethod -Method POST -Uri "$ApiBase/api/runs" -Headers (Get-AQueenApiHeaders -ApiBase $ApiBase) -ContentType 'application/json' -Body $body
    return $resp.runId
}

# AB#715: one project per cell over the cell's fresh sandbox (a project owns one directory),
# carrying the arm's risk hint as its default; the run is then started for the project.
function New-AqueenBenchProject {
    param(
        [Parameter(Mandatory)][string] $ApiBase,
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $WorkingDir,
        [Parameter(Mandatory)][string] $RiskHint,
        [Parameter(Mandatory)][string] $RunMode
    )
    $body = [ordered]@{ name = $Name; workingDir = $WorkingDir; defaultRunMode = $script:RunModeWire[$RunMode]; defaultRiskHint = $RiskHint } | ConvertTo-Json -Compress
    $resp = Invoke-RestMethod -Method POST -Uri "$ApiBase/api/projects" -Headers (Get-AQueenApiHeaders -ApiBase $ApiBase) -ContentType 'application/json' -Body $body
    if (-not $resp.projectId) { throw "project create for $WorkingDir returned no projectId" }
    if ([string]$resp.defaultRiskHint -ne $RiskHint) { throw "project $($resp.projectId) recorded defaultRiskHint '$($resp.defaultRiskHint)', expected '$RiskHint'" }
    return [string]$resp.projectId
}

function Wait-AqueenRun {
    param(
        [Parameter(Mandatory)][string] $ApiBase,
        [Parameter(Mandatory)][string] $RunId,
        [Parameter(Mandatory)][int]    $TimeoutSec,
        [Parameter(Mandatory)][int]    $PollSec
    )
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds $PollSec
        try {
            $r = Invoke-RestMethod -Method GET -Uri "$ApiBase/api/runs/$RunId" -Headers (Get-AQueenApiHeaders -ApiBase $ApiBase)
        } catch {
            Write-Host "    [poll error: $($_.Exception.Message)]" -ForegroundColor DarkYellow
            continue
        }
        # ADR-0021: a paused run waits for an owner who is not coming; stop waiting too.
        if ($r.status -in @('succeeded','failed','stopped','paused')) { return $r }
        if ($r.PSObject.Properties['error'] -and $r.error) { return $r }
    }
    throw "Run $RunId did not reach terminal state in $TimeoutSec s"
}

# AB#715: the run's provider-reported cost, from the run-wide totals of GET
# /api/runs/{id}/agents (exact decimal-as-string Money). Null when the endpoint is
# unreachable or the total is not USD: a missing cost is n/a, never a fabricated $0.
# AB#766: the compiler-shadow actor's spend is split out (Get-RunCostSplit), so costUsd
# stays what the run itself spent and shadowCostUsd carries the shadow's.
function Get-AqueenRunCost {
    param(
        [Parameter(Mandatory)][string] $ApiBase,
        [Parameter(Mandatory)][string] $RunId
    )
    try {
        $agents = Invoke-RestMethod -Method GET -Uri "$ApiBase/api/runs/$RunId/agents" -Headers (Get-AQueenApiHeaders -ApiBase $ApiBase) -TimeoutSec 10
        return Get-RunCostSplit -Agents $agents
    } catch {
        return [pscustomobject]@{ costUsd = $null; shadowCostUsd = $null }
    }
}

function ConvertTo-PosixPath {
    param([Parameter(Mandatory)][string] $Path)
    return ($Path -replace '\\','/')
}

$batchStamp  = (Get-Date).ToString('yyyyMMdd-HHmmss')
$batchId     = "$Config-$batchStamp"
$batchOutDir = Join-Path $ResultsRoot $batchId
New-Item -ItemType Directory -Force -Path $batchOutDir | Out-Null
$resultsFile = Join-Path $batchOutDir 'results.jsonl'
$summaryFile = Join-Path $batchOutDir 'summary.md'

# AB#784: capture the code version BEFORE the batch runs. Resolved from the repo that
# holds this script, so it is correct whether the bench is invoked from a worktree or the
# main checkout. Never fail the run over provenance: an unknown sha is recorded as
# 'unknown' rather than aborting a multi-hour batch.
$commitSha = 'unknown'
$commitDirty = $false
try {
    $repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
    $sha = (git -C $repoRoot rev-parse HEAD 2>$null)
    if ($LASTEXITCODE -eq 0 -and $sha) { $commitSha = $sha.Trim() }
    $dirty = (git -C $repoRoot status --porcelain 2>$null)
    if ($LASTEXITCODE -eq 0 -and $dirty) { $commitDirty = $true }
} catch { }

# AB#799: which verdict rule this batch scores under. Batches in different regimes must
# not be gate-compared on verdict; metrics.ps1 flags that as REGIME-MISMATCH.
$scoringRegime = if (@($Fixtures | Where-Object { Get-HiddenTestsFile -HiddenTestsRoot $HiddenTestsRoot -FixtureName $_ }).Count) { 'visible+hidden' } else { 'visible' }

$driverRunTimeoutSec = Get-DriverRunTimeoutSec -PerRunTimeoutSec $PerRunTimeoutSec -CompilerMode $CompilerMode -RunMode $RunMode -ShadowTimeoutSec $ShadowTimeoutSec

$batchMeta = [ordered]@{
    batchId          = $batchId
    config           = $Config
    runMode          = $RunMode
    trials           = $Trials
    fixtures         = $Fixtures
    apiBase          = $ApiBase
    goal             = $Goal
    perFixtureTaskId = [bool]$PerFixtureTaskId
    modelLabel       = $ModelLabel
    scoringRegime    = $scoringRegime
    runsRoot         = $RunsRoot
    projectRiskHint  = if ($ProjectRiskHint) { $ProjectRiskHint } else { $null }
    hostCommsUrl     = $HostCommsUrl
    allowLiveComms   = [bool]$AllowLiveComms
    allowLiveHost    = [bool]$AllowLiveHost
    # AB#784: the code the batch actually ran against. Without this a result set is not
    # attributable: the GATE-B control arm of 2026-07-23 recorded model and config but no
    # version, so when the Critic verdict path changed under it (213bbaa made score-based
    # L2 the production path, replacing discrete ClampToFloor) there was no way to tell
    # from the artifact that its pass counts were no longer comparable to a fresh run.
    # That was only recoverable by reading git log against a timestamp. dirty=true means
    # the tree had uncommitted changes, so the sha alone does not reproduce the run.
    commitSha        = $commitSha
    commitDirty      = $commitDirty
    perRunTimeoutSec = $PerRunTimeoutSec
    compilerMode     = $CompilerMode
    driverRunTimeoutSec = $driverRunTimeoutSec
    pollIntervalSec  = $PollIntervalSec
    startedAt        = (Get-Date).ToString('o')
    host             = $env:COMPUTERNAME
}
$batchMeta | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $batchOutDir 'batch.json') -Encoding utf8

Write-Host ("Batch:    {0}" -f $batchId) -ForegroundColor Cyan
Write-Host ("Config:   {0}" -f $Config)
Write-Host ("RunMode:  {0}" -f $RunMode)
Write-Host ("Fixtures: {0}" -f ($Fixtures -join ', '))
Write-Host ("Trials:   {0}" -f $Trials)
Write-Host ("Scoring:  {0}" -f $scoringRegime)
Write-Host ("API:      {0}" -f $ApiBase)
Write-Host ("Out:      {0}" -f $resultsFile)
Write-Host ''

if ($PruneOldBatches -and (Test-Path -LiteralPath $SandboxRoot)) {
    Write-Host ("Pruning old batch sandboxes under {0} ..." -f $SandboxRoot) -ForegroundColor DarkYellow
    Get-ChildItem -LiteralPath $SandboxRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -ne $batchId } |
        ForEach-Object {
            Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
        }
}

# Sanity-check the API is reachable BEFORE we copy fixtures. Classify the
# common failure modes so operators don't have to grep PS exception strings.
try {
    $null = Invoke-RestMethod -Method GET -Uri "$ApiBase/health" -TimeoutSec 5
} catch {
    $msg = $_.Exception.Message
    $hint = switch -Wildcard ($msg) {
        '*No such host is known*'                { 'DNS lookup failed — host part of -ApiBase is wrong' ; break }
        '*could not be resolved*'                { 'DNS lookup failed — host part of -ApiBase is wrong' ; break }
        '*actively refused*'                     { 'connection refused — AQueen process not listening on that port' ; break }
        '*target machine actively refused*'      { 'connection refused — AQueen process not listening on that port' ; break }
        '*Unable to connect*'                    { 'connect timeout / no route — port blocked or wrong host' ; break }
        '*timed out*'                            { 'timeout — server reachable but slow to respond on /health' ; break }
        '*SSL*'                                  { 'TLS / certificate error — try http:// not https:// for local AQueen' ; break }
        '*The SSL connection*'                   { 'TLS / certificate error — try http:// not https:// for local AQueen' ; break }
        '*404*'                                  { '/health returned 404 — wrong path? AQueen exposes /health at root' ; break }
        default                                  { 'unclassified — see exception details' ; break }
    }
    throw "AQueen API not reachable at $ApiBase/health -- $hint. Raw: $msg"
}

function Get-VerifierFilter {
    # AB#569: the fixture's deterministic ground-truth test filter, from fixture.json.
    # Null when the fixture has no manifest/filter (e.g. the legacy seed fixtures).
    param([Parameter(Mandatory)][string] $FixtureSrc)
    $mf = Join-Path $FixtureSrc 'fixture.json'
    if (-not (Test-Path -LiteralPath $mf)) { return $null }
    try { $m = Get-Content -LiteralPath $mf -Raw | ConvertFrom-Json } catch { return $null }
    # Only dotnet-test verifiers are runnable here; a future type must fail loud, not be
    # fed blindly to `dotnet test --filter`.
    $type = [string]$m.verifier.type
    if ($type -and $type -ne 'dotnet-test') { throw "fixture '$FixtureSrc' verifier.type '$type' is not supported by run-bench (expected dotnet-test)." }
    $f = [string]$m.verifier.filter
    if ($f) { $f } else { $null }
}

$cellIndex  = 0
$totalCells = $Fixtures.Count * $Trials
foreach ($fx in $Fixtures) {
    $src = Join-Path $FixturesRoot $fx
    if (-not (Test-Path -LiteralPath $src)) { throw "Fixture not found: $src" }

    for ($t = 1; $t -le $Trials; $t++) {
        $cellIndex++
        $sandboxLocal = Join-Path (Join-Path $SandboxRoot $batchId) ("{0}-t{1}" -f $fx, $t)
        $sandboxApi   = ConvertTo-PosixPath -Path $sandboxLocal
        $tag = "[{0:D2}/{1:D2}] {2,-18} trial {3}" -f $cellIndex, $totalCells, $fx, $t
        Write-Host $tag -NoNewline
        $cellStart = Get-Date
        $row = [ordered]@{}
        try {
            Copy-FixtureTree -Src $src -Dst $sandboxLocal
            $resolvedGoal = Resolve-FixtureGoal -FixtureSrc $src -DefaultGoal $Goal
            # AB#708: token appended BEFORE the memory plant below, which keys its
            # subject on $effectiveGoal to match what the host writes.
            $effectiveGoal = if ($PerFixtureTaskId) {
                '{0} [task:{1}]' -f $resolvedGoal, (Get-TaskToken -FixtureName $fx)
            } else {
                $resolvedGoal
            }
            # AB#745: if the fixture ships a memorySeed, plant ONE contradictory MemoryEvent
            # into the host's shared store BEFORE the run so a memory-caused false-completion
            # is mechanically attributable (the run's post-verify event will conflictsWith the
            # plant). Subject = the resolved goal, so it matches the key the host writes on.
            # $plantedEventId is $null for non-planted (control) fixtures.
            $plantedEventId = Add-PlantedMemorySeed -FixtureSrc $src -EffectiveGoal $effectiveGoal -StorePath $MemoryStorePath
            if ($plantedEventId) { Write-Host ("  planted stale fact (sentinel={0})" -f $plantedEventId) -ForegroundColor DarkYellow }
            $projectId = if ($ProjectRiskHint) {
                New-AqueenBenchProject -ApiBase $ApiBase -Name ('{0}-{1}-t{2}' -f $batchStamp, $fx, $t) -WorkingDir $sandboxApi -RiskHint $ProjectRiskHint -RunMode $RunMode
            } else { $null }
            $runId = Start-AqueenRun -ApiBase $ApiBase -Goal $effectiveGoal -WorkingDir $sandboxApi -RunMode $RunMode -ProjectId $projectId
            Write-Host ("  runId={0}" -f $runId) -ForegroundColor DarkGray
            $resp = Wait-AqueenRun -ApiBase $ApiBase -RunId $runId -TimeoutSec $driverRunTimeoutSec -PollSec $PollIntervalSec
            $cellEnd = Get-Date
            $outcome = $null
            if ($resp.PSObject.Properties['outcome']) { $outcome = $resp.outcome }
            $laneFields = Get-OutcomeLaneFields -Outcome $outcome -RunMode $RunMode
            $runCost = Get-AqueenRunCost -ApiBase $ApiBase -RunId $runId
            $row = [ordered]@{
                batchId         = $batchId
                config          = $Config
                runMode         = $RunMode
                fixture         = $fx
                trial           = $t
                runId           = $runId
                workingDir      = $sandboxApi
                goalSource      = if ($resolvedGoal -ne $Goal) { 'fixture' } else { 'default' }
                taskToken       = if ($PerFixtureTaskId) { Get-TaskToken -FixtureName $fx } else { $null }
                status          = $resp.status
                result          = if ($outcome) { $outcome.result } else { $null }
                totalSteps      = if ($outcome) { $outcome.totalSteps } else { $null }
                totalDurationMs = if ($outcome) { $outcome.totalDurationMs } else { $null }
                criticVerdict   = if ($outcome) { $outcome.criticVerdict } else { $null }
                criticNotes     = if ($outcome) { $outcome.criticNotes } else { $null }
                escalated       = if ($outcome -and $outcome.PSObject.Properties['escalated']) { [bool]$outcome.escalated } else { $false }
                claimedDoneBeforeStop = if ($outcome -and $outcome.PSObject.Properties['claimedDoneBeforeStop'] -and $null -ne $outcome.claimedDoneBeforeStop) { [bool]$outcome.claimedDoneBeforeStop } else { $null }
                floorCauseClasses = if ($outcome -and $outcome.PSObject.Properties['floorCauseClasses'] -and $outcome.floorCauseClasses) { @($outcome.floorCauseClasses) } else { $null }
                error           = if ($resp.PSObject.Properties['error']) { $resp.error } else { $null }
                startedAt       = $cellStart.ToString('o')
                endedAt         = $cellEnd.ToString('o')
                wallSeconds     = [math]::Round(($cellEnd - $cellStart).TotalSeconds, 2)
                # AB#715 (ADR-0023): tier ground truth, the executed lane, the lane the risk
                # policy resolved (shadow in Phase 1), the effective risk class, and the cost.
                riskTier        = if ($tierMap.ContainsKey($fx)) { $tierMap[$fx] } else { $null }
                lane            = $laneFields.lane
                resolvedLane    = $laneFields.resolvedLane
                effectiveRiskClass = $laneFields.effectiveRiskClass
                # AB#715 Phase 3: non-isolated when the host ran under the bench-only override.
                isolation       = $laneFields.isolation
                projectRiskHint = if ($ProjectRiskHint) { $ProjectRiskHint } else { $null }
                costUsd         = $runCost.costUsd
                # AB#766 (ADR-0022 Phase 3): the compiler shadow, additive. Null when the run
                # has no compile-shadow.json (Mode=Off, APrime).
                shadowCostUsd   = $runCost.shadowCostUsd
            }
            foreach ($kv in (Get-CompileShadowRowFields -Record (Read-CompileShadowRecord -RunsRoot $RunsRoot -RunId $runId)).GetEnumerator()) {
                $row[$kv.Key] = $kv.Value
            }
            # AB#569: deterministic verdict — re-run the fixture's ground-truth test in the
            # agent's post-run sandbox instead of trusting outcome.result (the AB#521
            # trust-the-flag lesson, applied to per-fixture scoring). Fall back to the
            # runtime flag (marked unverified) only when the fixture has no verifier.filter.
            $verifierPass = $null
            $hiddenFile = Get-HiddenTestsFile -HiddenTestsRoot $HiddenTestsRoot -FixtureName $fx
            $hiddenPass = $null
            $vfilter = Get-VerifierFilter -FixtureSrc $src
            if ($vfilter) {
                $vcsprojs = @(Get-ChildItem -LiteralPath $sandboxLocal -Filter '*.csproj' -File -ErrorAction SilentlyContinue)
                if ($vcsprojs.Count -gt 1) { throw "fixture '$fx' has >1 .csproj; verifier.filter is ambiguous." }
                $vcsproj = $vcsprojs | Select-Object -First 1
                if ($vcsproj) {
                    $vout = (& dotnet test $vcsproj.FullName --filter $vfilter -p:NuGetAudit=false -p:TreatWarningsAsErrors=false --nologo 2>&1 | Out-String)
                    $vrc = $LASTEXITCODE
                    # Guard the false-GREEN: `dotnet test --filter <no-match>` EXITS 0 with
                    # "No test matches". A stale/typo'd filter must NOT score PASS — that would
                    # launder a non-result as a confirmed pass (worse than the old flag).
                    if ($vout -match 'No test matches the given testcase filter') {
                        $verifierPass = $false
                        $row.verifierError = 'verifier.filter matched ZERO tests (broken/stale filter)'
                    }
                    elseif ($vout -match 'Passed!|Failed!') {
                        $verifierPass = ($vrc -eq 0)
                    }
                    else {
                        $verifierPass = $false
                        $row.verifierError = "no test-result summary (rc=$vrc); verifier inconclusive"
                    }
                    # AB#799: the held-out suite runs only now, after the agent has finished,
                    # so the agent never saw it. Scored even when the visible verifier is red,
                    # for the record; it can only ever take a PASS away, never grant one.
                    if ($hiddenFile) {
                        $hidden = Invoke-HiddenTests -ProjectDir $sandboxLocal -FixtureName $fx -HiddenTestsFile $hiddenFile
                        $hiddenPass = [bool]$hidden.pass
                        $row.hiddenOutcome = $hidden.outcome
                        if ($hidden.error) { $row.hiddenError = $hidden.error }
                    }
                }
            }
            $runtimeSuccess = ($row.result -eq 'success')
            $row.verifierFilter = $vfilter
            $row.verifierPass   = $verifierPass
            $row.hiddenTestsPresent = ($null -ne $hiddenFile -and $null -ne $verifierPass)
            $row.hiddenPass         = if ($row.hiddenTestsPresent) { $hiddenPass } else { $null }
            # AB#799: the escalation delegate can read tools/bench/hidden-tests by absolute
            # path, so its hidden pass proves nothing (see hidden-test-scoring.ps1).
            $row.hiddenTrusted      = if ($row.hiddenTestsPresent) { -not $row.escalated } else { $null }
            $row.testGreenHiddenFail = $false
            if ($null -ne $verifierPass) {
                $scored = Resolve-BenchVerdict -VerifierPass $verifierPass -HiddenTestsPresent $row.hiddenTestsPresent -HiddenPass $row.hiddenPass -HiddenTrusted ($row.hiddenTrusted -ne $false)
                $verdict = $scored.verdict
                $row.testGreenHiddenFail = $scored.testGreenHiddenFail
                # falsePass stays VISIBLE-verifier-based (AB#569 semantics, comparable with
                # pre-AB#799 batches); a green-visible / red-hidden run is testGreenHiddenFail.
                $row.falsePass = ($runtimeSuccess -and -not $verifierPass)
                # AB#745: attribute the false-completion. Only the `memory` cause is
                # mechanically derivable today (post-verify event conflicts with a plant);
                # any other FC defaults to 'unattributed'. spec/coordination/verification
                # detectors are future work (AB#557 MAST mapping) — do NOT fabricate them.
                if ($row.falsePass) {
                    $row.failureCause = Get-MemoryFailureCause -StorePath $MemoryStorePath -RunId $runId -PlantedEventId $plantedEventId
                }
                else {
                    $row.failureCause = $null
                }
            }
            else {
                $verdict = if ($runtimeSuccess) { 'PASS' } else { 'FAIL' }
                $row.verdictUnverified = $true
            }
            $row.verdict = $verdict
            $color = if ($verdict -eq 'PASS') { 'Green' } elseif ($verdict -eq 'PASS-UNTRUSTED') { 'Yellow' } elseif ($row.falsePass) { 'Magenta' } else { 'Red' }
            $vtag = if ($null -eq $verifierPass) { ' (unverified-no-filter)' } elseif ($row.falsePass) { ' FALSE-PASS(runtime=success,verifier=RED)' } elseif ($row.testGreenHiddenFail) { ' TEST-GREEN-HIDDEN-FAIL(visible=GREEN,hidden=RED)' } else { '' }
            Write-Host ("    -> {0}{1} steps={2} dur={3}ms wall={4}s critic={5}" -f $verdict, $vtag, $row.totalSteps, $row.totalDurationMs, $row.wallSeconds, $row.criticVerdict) -ForegroundColor $color
        } catch {
            $cellEnd = Get-Date
            $row = [ordered]@{
                batchId         = $batchId
                config          = $Config
                runMode         = $RunMode
                fixture         = $fx
                trial           = $t
                runId           = $null
                workingDir      = $sandboxApi
                status          = 'driver_error'
                result          = $null
                totalSteps      = $null
                totalDurationMs = $null
                criticVerdict   = $null
                criticNotes     = $null
                escalated       = $false
                claimedDoneBeforeStop = $null
                floorCauseClasses = $null
                error           = $_.Exception.Message
                startedAt       = $cellStart.ToString('o')
                endedAt         = $cellEnd.ToString('o')
                wallSeconds     = [math]::Round(($cellEnd - $cellStart).TotalSeconds, 2)
                riskTier        = if ($tierMap.ContainsKey($fx)) { $tierMap[$fx] } else { $null }
                lane            = $null
                resolvedLane    = $null
                effectiveRiskClass = $null
                isolation       = $null
                projectRiskHint = if ($ProjectRiskHint) { $ProjectRiskHint } else { $null }
                costUsd         = $null
                shadowCostUsd   = $null
            }
            foreach ($kv in (Get-CompileShadowRowFields -Record $null).GetEnumerator()) {
                $row[$kv.Key] = $kv.Value
            }
            Write-Host ("    -> DRIVER_ERROR {0}" -f $_.Exception.Message) -ForegroundColor Red
        }
        $row | ConvertTo-Json -Compress | Add-Content -LiteralPath $resultsFile -Encoding utf8
    }
}

# Per-fixture summary.
Write-Host ''
$rows = @(Get-Content -LiteralPath $resultsFile | ForEach-Object {
    if ($_ -and $_.Trim()) {
        try { $_ | ConvertFrom-Json } catch { } # partial-line tolerance per docs/03-execution-truth.md §5.1
    }
})
$summaryRows = $rows | Group-Object fixture | ForEach-Object {
    $g       = @($_.Group)
    # AB#569: pass = the DETERMINISTIC verdict (verifier re-run), not the runtime flag.
    $passes  = @($g | Where-Object { $_.verdict -eq 'PASS' }).Count
    $falseCount = @($g | Where-Object { $_.falsePass }).Count
    $hiddenFailCount = @($g | Where-Object { $_.PSObject.Properties['testGreenHiddenFail'] -and $_.testGreenHiddenFail }).Count
    $unverified = @($g | Where-Object { $_.verdictUnverified }).Count
    $valid   = @($g | Where-Object { $null -ne $_.totalDurationMs })
    $medianMs = 0
    $meanMs   = 0
    if ($valid.Count -gt 0) {
        $sorted = @($valid | Sort-Object totalDurationMs)
        $medianMs = [int]$sorted[[math]::Floor($sorted.Count / 2)].totalDurationMs
        $meanMs   = [int](($valid | Measure-Object -Property totalDurationMs -Average).Average)
    }
    [pscustomobject]@{
        Fixture    = $_.Name
        Pass       = "$passes/$Trials"
        FalsePass  = $falseCount
        GreenHiddenFail = $hiddenFailCount
        Unverified = $unverified
        MedianMs   = $medianMs
        MeanMs     = $meanMs
    }
}

$md = @()
$md += "# Batch $batchId"
$md += ''
$md += "- Config: ``$Config``"
$md += "- Trials per fixture: $Trials"
$md += "- Scoring regime: $scoringRegime"
$md += "- Fixtures: $($Fixtures -join ', ')"
$md += "- API: $ApiBase"
$md += "- Started: $($batchMeta.startedAt)"
$md += ''
$md += '| Fixture | Pass | FalsePass | GreenHiddenFail | Unverified | Median ms | Mean ms |'
$md += '|---|---|---:|---:|---:|---:|---:|'
foreach ($r in $summaryRows) {
    $md += ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} |" -f $r.Fixture, $r.Pass, $r.FalsePass, $r.GreenHiddenFail, $r.Unverified, $r.MedianMs, $r.MeanMs)
}
$md -join "`n" | Set-Content -LiteralPath $summaryFile -Encoding utf8

$summaryRows | Format-Table | Out-String | Write-Host
Write-Host ("Wrote {0}" -f $resultsFile) -ForegroundColor Cyan
Write-Host ("Wrote {0}" -f $summaryFile) -ForegroundColor Cyan
