#requires -Version 7.0
# Unattended real-chore runner + time measurement for the ADR-0012 promotion gate (AB#509).
#
# Runs AQueenApp against ONE real (non-fixture) chore UNATTENDED — POST the goal, poll to terminal,
# NO human intervention after submit — then computes net-time-saved vs an operator-supplied human
# baseline and emits an ACCELERATION / NO-ACCELERATION verdict. The gate (ADR-0012): a clean
# unattended run that NETS time saved, not merely completes-after-debugging.
#
# Reversibility (the bet is kill-gated — keep runs reversible): the agent edits -WorkingDir IN PLACE.
# Point it at a throwaway COPY or `git worktree` of the target repo, NEVER the live checkout. Because
# inspection cannot tell a precious checkout from a throwaway worktree, this script REFUSES any
# -WorkingDir inside a git repo (clean or dirty) unless you pass -AllowInPlaceEdits to confirm.
#
# Example:
#   # 1. Start AQueen with the model config under test (see tools/bench/README.md step 1).
#   # 2. Stage a throwaway copy/worktree of the target repo, then:
#   pwsh -NoProfile -File tools/bench/run-unattended-chore.ps1 `
#       -Goal 'Fix the failing CbpHttpSource ingest test.' `
#       -WorkingDir 'D:/git/_scratch/cross-rulings-bench-copy' `
#       -PreconditionTestCmd 'dotnet test tests/CrossRulingsBench.Tests --nologo' `
#       -HumanBaselineMinutes 25 -Label cbp-ingest -AllowInPlaceEdits
#   # 3. Fill -ReviewMinutes with the ACTUAL post-run human review/fix time and re-run the accounting
#   #    (without it the verdict is ACCELERATION-PROVISIONAL, never a final gate pass).

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Goal,
    [Parameter(Mandatory)][string] $WorkingDir,            # throwaway copy/worktree of the real repo
    [Parameter(Mandatory)][string] $PreconditionTestCmd,   # cmd that runs the TARGET failing test in WorkingDir; MUST currently FAIL (red)
    [Parameter(Mandatory)][double] $HumanBaselineMinutes,  # measured/estimated by-hand time this run must beat
    [double] $ReviewMinutes = 0,                           # post-run human review/fix time; omit on first pass
    [string] $ApiBase = 'http://localhost:5000',
    [int]    $TimeoutSec = 1800,
    [int]    $PollSec = 3,
    [string] $ResultsRoot = 'D:\git\AQueenApp\tools\bench\results\unattended',
    [string] $Label = 'chore',
    [switch] $AllowInPlaceEdits
)

$ErrorActionPreference = 'Stop'
# AB#862: every /api call sends the host's API token.
. (Join-Path $PSScriptRoot '../../scripts/AQueenApiToken.ps1')
$reviewAccounted = $PSBoundParameters.ContainsKey('ReviewMinutes')

# --- guards ---------------------------------------------------------------
if (-not (Test-Path -LiteralPath $WorkingDir)) { throw "WorkingDir not found: $WorkingDir" }
if ($HumanBaselineMinutes -le 0) { throw "HumanBaselineMinutes must be > 0 (the by-hand time this run must beat)." }

# Reversibility guard. The agent edits WorkingDir in place. Dirtiness is NOT a safety axis (a clean
# live checkout is the most likely precious target), so detect git-repo MEMBERSHIP via the repo
# toplevel and require explicit acknowledgement for any repo. Fail CLOSED if git can't be run.
if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    throw "git not found on PATH — required for the reversibility check. Install git, or stage a non-git throwaway copy and re-run."
}
$toplevel = (git -C $WorkingDir rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -eq 0 -and $toplevel) {
    if (-not $AllowInPlaceEdits) {
        throw "WorkingDir is inside git repo '$toplevel' and the agent edits IN PLACE. Use a throwaway COPY or ``git worktree`` (never the live checkout), then pass -AllowInPlaceEdits to confirm."
    }
    Write-Host ("  -AllowInPlaceEdits set; treating git repo '{0}' as a throwaway. Hope you staged a copy/worktree." -f $toplevel) -ForegroundColor DarkYellow
}
else {
    Write-Host "  WARNING: WorkingDir is not a git repo — edits are NOT git-reversible. Ensure it is a throwaway copy." -ForegroundColor Yellow
}

# Measurement-integrity guard. A chore whose target test ALREADY PASSES cannot be measured: a no-op
# (agent does nothing) scores tests-pass:pass and is credited as false ACCELERATION. Observed in
# runId 01KTYKG84AQH78QR0Q6Z3BDN2X (AB#509): the clone was green at step 0, the agent only ran
# list_files, and the harness reported +11.8 min "saved". So REQUIRE the target test to be RED here,
# before submit. Run the operator-supplied command in WorkingDir; require a NON-ZERO exit. Fail
# CLOSED — Invoke-Expression surfacing a missing-command error (via $ErrorActionPreference='Stop')
# is the correct refusal, never a silent pass.
Write-Host ("  Precondition: target test must be RED -- {0}" -f $PreconditionTestCmd) -ForegroundColor DarkGray
Push-Location -LiteralPath $WorkingDir
try { Invoke-Expression $PreconditionTestCmd 2>&1 | Out-Null; $preExit = $LASTEXITCODE }
finally { Pop-Location }
if ($null -eq $preExit) {
    throw "Precondition command produced no process exit code. Supply a process-based test invocation (e.g. 'dotnet test ...') so RED/GREEN can be detected. Cmd: $PreconditionTestCmd"
}
if ($preExit -eq 0) {
    throw "INVALID PRECONDITION: target test already PASSES (exit 0) in '$WorkingDir' BEFORE the run. The defect is absent, so a no-op would score as false ACCELERATION (see AB#509). Reset the repo to its broken state and re-run. Cmd: $PreconditionTestCmd"
}
Write-Host ("  Precondition OK: target test is RED (exit {0}) — the defect is present." -f $preExit) -ForegroundColor DarkGreen

# --- API helpers (mirror tools/bench/run-bench.ps1) -----------------------
function Start-AqueenRun {
    param([string]$ApiBase, [string]$Goal, [string]$WorkingDir)
    $body = @{ goal = $Goal; workingDir = ($WorkingDir -replace '\\', '/') } | ConvertTo-Json -Compress
    return (Invoke-RestMethod -Method POST -Uri "$ApiBase/api/runs" -Headers (Get-AQueenApiHeaders -ApiBase $ApiBase) -ContentType 'application/json' -Body $body).runId
}
function Wait-AqueenRun {
    param([string]$ApiBase, [string]$RunId, [int]$TimeoutSec, [int]$PollSec)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds $PollSec
        try { $r = Invoke-RestMethod -Method GET -Uri "$ApiBase/api/runs/$RunId" -Headers (Get-AQueenApiHeaders -ApiBase $ApiBase) }
        catch { Write-Host "    [poll error: $($_.Exception.Message)]" -ForegroundColor DarkYellow; continue }
        # ADR-0021: a paused run waits for an owner who is not coming; stop waiting too.
        if ($r.status -in @('succeeded', 'failed', 'stopped', 'paused')) { return $r }
        if ($r.PSObject.Properties['error'] -and $r.error) { return $r }
    }
    throw "Run $RunId did not reach terminal state in $TimeoutSec s"
}

# --- health probe (fail loud, like run-bench) -----------------------------
try { $null = Invoke-RestMethod -Method GET -Uri "$ApiBase/health" -TimeoutSec 5 }
catch { throw "AQueen API not reachable at $ApiBase/health -- start the app first (tools/bench/README.md step 1). Raw: $($_.Exception.Message)" }

$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss')
New-Item -ItemType Directory -Force -Path $ResultsRoot | Out-Null

Write-Host "Unattended chore run ($Label) -- UNATTENDED: no intervention after submit." -ForegroundColor Cyan
Write-Host ("  Goal:           {0}" -f $Goal)
Write-Host ("  WorkingDir:     {0}" -f $WorkingDir)
Write-Host ("  Human baseline: {0} min" -f $HumanBaselineMinutes)
Write-Host ''

# Run + measure inside try/catch so a timeout/abort still PRESERVES the timing evidence (a slow-but-
# succeeding chore is exactly the case worth measuring — losing its record defeats the experiment).
$start = Get-Date
$runId = $null
$record = $null
try {
    $runId = Start-AqueenRun -ApiBase $ApiBase -Goal $Goal -WorkingDir $WorkingDir
    if (-not $runId) { throw "POST /api/runs returned no runId — cannot track the run." }
    Write-Host ("  runId={0} -- polling to terminal..." -f $runId) -ForegroundColor DarkGray
    $resp = Wait-AqueenRun -ApiBase $ApiBase -RunId $runId -TimeoutSec $TimeoutSec -PollSec $PollSec
    $end = Get-Date

    $outcome = if ($resp.PSObject.Properties['outcome']) { $resp.outcome } else { $null }
    $agentWallMin = [math]::Round(($end - $start).TotalMinutes, 2)
    $runtimeSuccess = [bool]($outcome -and $outcome.result -eq 'success')

    # Independent goal verification (AB#521): do NOT trust outcome.result. Re-run the SAME target test
    # in WorkingDir AFTER the run; the goal is met only if it now PASSES (exit 0). The precondition
    # proved it was RED before, so a GREEN here means the run actually fixed it — not a no-op credited
    # against an already-green tree (the AB#509 run-1 failure mode).
    Push-Location -LiteralPath $WorkingDir
    try { Invoke-Expression $PreconditionTestCmd 2>&1 | Out-Null; $postExit = $LASTEXITCODE }
    finally { Pop-Location }
    $goalVerified = ($postExit -eq 0)
    $success = $runtimeSuccess -and $goalVerified
    $netSavedMin = [math]::Round($HumanBaselineMinutes - ($agentWallMin + $ReviewMinutes), 2)

    # Gate: ACCELERATION only if the goal was INDEPENDENTLY verified (target test green) *and*
    # net-saved time *and* review time was actually accounted. A runtime "success" whose target test
    # is still RED is SUSPECT-NOOP — never ACCELERATION — so no downstream reader (AB#510) can mistake
    # a no-op/false success for acceleration.
    $verdict =
    if ($runtimeSuccess -and -not $goalVerified) { 'SUSPECT-NOOP' }
    elseif (-not $success) { 'NO-ACCELERATION' }
    elseif ($netSavedMin -le 0) { 'NO-ACCELERATION' }
    elseif (-not $reviewAccounted) { 'ACCELERATION-PROVISIONAL' }
    else { 'ACCELERATION' }

    $record = [ordered]@{
        label            = $Label
        runId            = $runId
        goal             = $Goal
        workingDir       = $WorkingDir
        status           = $resp.status
        result           = if ($outcome) { $outcome.result } else { $null }
        totalSteps       = if ($outcome) { $outcome.totalSteps } else { $null }
        criticVerdict    = if ($outcome) { $outcome.criticVerdict } else { $null }
        goalVerified     = $goalVerified
        verifyExitCode   = $postExit
        agentWallMinutes = $agentWallMin
        humanBaselineMin = $HumanBaselineMinutes
        reviewMinutes    = $ReviewMinutes
        reviewAccounted  = $reviewAccounted
        netTimeSavedMin  = $netSavedMin
        verdict          = $verdict
        startedAt        = $start.ToString('o')
        endedAt          = $end.ToString('o')
        host             = $env:COMPUTERNAME
    }
}
catch {
    # Preserve timing + the failure so a slow/aborted run still produces evidence.
    $end = Get-Date
    $agentWallMin = [math]::Round(($end - $start).TotalMinutes, 2)
    $record = [ordered]@{
        label            = $Label
        runId            = $runId
        goal             = $Goal
        workingDir       = $WorkingDir
        status           = 'aborted'
        result           = $null
        totalSteps       = $null
        criticVerdict    = $null
        agentWallMinutes = $agentWallMin
        humanBaselineMin = $HumanBaselineMinutes
        reviewMinutes    = $ReviewMinutes
        reviewAccounted  = $reviewAccounted
        netTimeSavedMin  = $null
        verdict          = 'NO-ACCELERATION'
        error            = $_.Exception.Message
        startedAt        = $start.ToString('o')
        endedAt          = $end.ToString('o')
        host             = $env:COMPUTERNAME
    }
    Write-Host ("  ABORTED after {0} min: {1}" -f $agentWallMin, $_.Exception.Message) -ForegroundColor Red
}

# --- persist (always) -----------------------------------------------------
$jsonl = Join-Path $ResultsRoot "unattended-$stamp.jsonl"
$record | ConvertTo-Json -Depth 6 -Compress | Add-Content -LiteralPath $jsonl -Encoding utf8

$md = @(
    "# Unattended chore run -- $stamp ($Label)"
    ""
    "**Verdict: $($record.verdict)**   (gate = goal independently verified [target test green post-run] AND net time saved > 0 AND review accounted; SUSPECT-NOOP = runtime success but target test still red)"
    ""
    "| field | value |"
    "|---|---|"
    "| result / status | $($record.result) / $($record.status) |"
    "| critic verdict | $($record.criticVerdict) |"
    "| goal verified (target test green post-run) | $($record.goalVerified) (exit $($record.verifyExitCode)) |"
    "| steps | $($record.totalSteps) |"
    "| agent wall (min) | $($record.agentWallMinutes) |"
    "| human baseline (min) | $HumanBaselineMinutes |"
    "| post-run review (min) | $ReviewMinutes |"
    "| review accounted? | $reviewAccounted |"
    "| **net time saved (min)** | **$($record.netTimeSavedMin)** |"
    "| runId | $($record.runId) |"
    ""
    "Goal: $Goal"
    ""
    "WorkingDir: $WorkingDir"
    ""
    "ACCELERATION-PROVISIONAL means review time was NOT accounted (-ReviewMinutes omitted). Re-run the"
    "accounting with the ACTUAL post-run human review/fix time before recording the ADR-0012 decision"
    "(AB#510). An unattended *success* that needed heavy human review afterwards is not yet a force-multiplier."
)
$mdFile = Join-Path $ResultsRoot "unattended-$stamp.md"
$md -join "`n" | Set-Content -LiteralPath $mdFile -Encoding utf8

$color = switch ($record.verdict) { 'ACCELERATION' { 'Green' } 'ACCELERATION-PROVISIONAL' { 'Yellow' } default { 'Red' } }
Write-Host ''
Write-Host ("VERDICT: {0}  (result={1}, agentWall={2}min, baseline={3}min, review={4}min{5}, netSaved={6}min)" -f `
        $record.verdict, $record.result, $record.agentWallMinutes, $HumanBaselineMinutes, $ReviewMinutes, `
    $(if (-not $reviewAccounted) { ' [unaccounted]' } else { '' }), $record.netTimeSavedMin) -ForegroundColor $color
Write-Host ("Wrote {0}" -f $jsonl) -ForegroundColor Cyan
Write-Host ("Wrote {0}" -f $mdFile) -ForegroundColor Cyan
