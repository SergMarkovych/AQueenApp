#Requires -Version 7.0
<#
.SYNOPSIS
    ADR-0021 phase 3 live Telegram smoke (owner-run): ask, let the question time out,
    restart the host, answer in the run's topic, and the run finishes in that topic.

.DESCRIPTION
    Runs against a local AQueen + Comms + a real Telegram forum chat, so it costs model
    calls and sends real Telegram messages. It is never run by CI or by an agent.

    The restart and the Telegram answer are manual; the script does the rest in two
    phases around them:

      -Phase Start   POST /api/runs with -ChannelId (so the run reports to Telegram and
                     gets a topic), then poll until the run is `paused`. Prints the run id,
                     its question and pause expiry, and saves them to -StatePath.
      (owner)        Ctrl+C the host, start it again, then reply `/answer <text>` inside
                     the run's topic.
      -Phase Verify  Poll the saved run until it ends, then check the ledger: the paused
                     step holds the pause entry, then the answer. PASS / FAIL on stdout,
                     exit code 0 / 1.

    The host must time questions out quickly: start it with a short answer timeout, e.g.
        $env:InboxConsumer__AnswerTimeoutSeconds = '60'
        ./scripts/run-local.ps1 -DefaultWorkingDir D:/Git/SomeRepo
    Steps and pass criteria: .claude/runbooks/ab807-paused-resume-smoke.md.

.EXAMPLE
    ./scripts/smoke-paused-resume.ps1 -Phase Start -WorkingDir D:/Git/SomeRepo

.EXAMPLE
    ./scripts/smoke-paused-resume.ps1 -Phase Verify
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Start', 'Verify')]
    [string]$Phase,

    [string]$AQueenUrl = 'http://localhost:5000',

    [string]$ChannelId = 'approvals',

    [string]$WorkingDir = $env:InboxConsumer__DefaultWorkingDir,

    [string]$Goal = 'Add a GetVersion() method that returns the version string. The version format is ambiguous (semver "1.2.3" or a date "2026.10.21"), and the two are not interchangeable: use ask_owner to ask me which one before you edit anything.',

    [int]$TimeoutMinutes = 20,

    [string]$StatePath = (Join-Path ([IO.Path]::GetTempPath()) 'aqueen-smoke-paused-resume.json')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# AB#862: every /api call sends the host's API token.
. (Join-Path $PSScriptRoot 'AQueenApiToken.ps1')

$terminal = @('succeeded', 'failed', 'stopped')

function Get-Run {
    param([string]$RunId)
    Invoke-RestMethod -Method Get -Uri "$AQueenUrl/api/runs/$RunId" -Headers (Get-AQueenApiHeaders -ApiBase $AQueenUrl)
}

function Wait-RunStatus {
    param([string]$RunId, [string[]]$Until)
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ((Get-Date) -lt $deadline) {
        try {
            $run = Get-Run -RunId $RunId
            if ($Until -contains $run.status) {
                return $run
            }
        }
        catch {
            Write-Host "  (AQueen not answering yet: $($_.Exception.Message))"
        }

        Start-Sleep -Seconds 5
    }

    throw "Run $RunId did not reach $($Until -join ' / ') within $TimeoutMinutes minutes."
}

function Write-Verdict {
    param([bool]$Pass, [string]$Reason)
    if ($Pass) {
        Write-Host "PASS: $Reason" -ForegroundColor Green
        exit 0
    }

    Write-Host "FAIL: $Reason" -ForegroundColor Red
    exit 1
}

if ($Phase -eq 'Start') {
    if ([string]::IsNullOrWhiteSpace($WorkingDir)) {
        throw 'WorkingDir is required: pass -WorkingDir <repo> or set InboxConsumer__DefaultWorkingDir.'
    }

    $body = @{ goal = $Goal; workingDir = $WorkingDir; channelId = $ChannelId } | ConvertTo-Json
    $accepted = Invoke-RestMethod -Method Post -Uri "$AQueenUrl/api/runs" -Headers (Get-AQueenApiHeaders -ApiBase $AQueenUrl) -ContentType 'application/json' -Body $body
    $runId = $accepted.runId
    Write-Host "Started run $runId; waiting for it to pause (the model must call ask_owner, and the question must time out)..."

    $run = Wait-RunStatus -RunId $runId -Until (@('paused') + $terminal)
    if ($run.status -ne 'paused') {
        Write-Verdict -Pass $false -Reason "run $runId ended as '$($run.status)' without pausing (the model did not ask, or answered itself). Re-run Start; a sharper goal raises the odds."
    }

    @{ runId = $runId; question = $run.pendingQuestion; pauseExpiresAt = $run.pauseExpiresAt } |
        ConvertTo-Json | Set-Content -LiteralPath $StatePath -Encoding utf8
    Write-Host ''
    Write-Host "Run $runId is paused." -ForegroundColor Green
    Write-Host "  question:        $($run.pendingQuestion)"
    Write-Host "  pause expires:   $($run.pauseExpiresAt)"
    Write-Host "  state saved to:  $StatePath"
    Write-Host ''
    Write-Host 'Now, by hand:'
    Write-Host '  1. Ctrl+C the host (run-local.ps1) and start it again the same way.'
    Write-Host "  2. In Telegram, open the topic 'Run $($runId.Substring(0, 8)): ...' and reply: /answer <your answer>"
    Write-Host '  3. Run: ./scripts/smoke-paused-resume.ps1 -Phase Verify'
    exit 0
}

if (-not (Test-Path -LiteralPath $StatePath)) {
    throw "No state at $StatePath; run -Phase Start first."
}

$state = Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
$runId = $state.runId
Write-Host "Waiting for run $runId to finish after the answer..."
$run = Wait-RunStatus -RunId $runId -Until $terminal

$ledger = @(Invoke-RestMethod -Method Get -Uri "$AQueenUrl/api/runs/$runId/ledger" -Headers (Get-AQueenApiHeaders -ApiBase $AQueenUrl))
$asks = @($ledger | Where-Object { $_.chosenAction.kind -eq 'ask_owner' })
$pauseEntry = $asks | Where-Object { $_.verificationResult.status -eq 'partial' } | Select-Object -First 1
if ($null -eq $pauseEntry) {
    Write-Verdict -Pass $false -Reason "run $runId has no paused ask_owner entry in its ledger."
}

$answerEntry = $asks |
    Where-Object { $_.stepNumber -eq $pauseEntry.stepNumber -and $_.verificationResult.status -eq 'pass' } |
    Select-Object -First 1
if ($null -eq $answerEntry) {
    Write-Verdict -Pass $false -Reason "step $($pauseEntry.stepNumber) of run $runId has the pause but no answer entry: the answer did not resume the run."
}

$laterSteps = @($ledger | Where-Object { $_.stepNumber -gt $pauseEntry.stepNumber })
Write-Host "  final status:      $($run.status)"
Write-Host "  paused step:       $($pauseEntry.stepNumber)"
Write-Host "  answer recorded:   $($answerEntry.actualResult.output.answer)"
Write-Host "  steps after pause: $($laterSteps.Count)"
Write-Host ''
Write-Host 'Confirm in Telegram, by eye: the "Resuming run ..." reply and the "Run ... finished: ..." notice are both inside the same topic, and that topic is now closed.'
Write-Verdict -Pass $true -Reason "run $runId resumed from step $($pauseEntry.stepNumber) after the restart and ended '$($run.status)'."
