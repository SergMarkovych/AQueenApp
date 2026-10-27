#Requires -Version 7
<#
GATE-B Phase 1 (AB#708): the recall organ ablation.

Two arms, IDENTICAL in every respect except Recall:Enabled:
  arm 1 "gateb-recall-off" — the control (spine minus the recall organ)
  arm 2 "gateb-recall-on"  — the full spine

Both arms run with -PerFixtureTaskId. Without it the bench POSTs one constant
goal for every fixture and memory subjects (keyed on the goal) collapse into a
single group, so recall can only ever surface an UNRELATED fixture's outcome —
measured 2026-07-23, recall.json carried C01_SagaRollback's outcome into an
A02_DateRangeReport run. With the token, trials 2..k of a fixture recall that
same fixture's earlier trials, which is the signal k>=4 exists to expose.

The memory store is reset before EACH arm: run-bench shares one store across a
whole batch and never resets it, so arm 2 would otherwise inherit arm 1's memory.

INTERPRETATION LIMIT — CORRECTED 2026-09-08 (AB#784). This header previously said
the write path stores only {result, criticVerdict, totalSteps}, so a null result
would say more about the write path than about recall. That was true when this
script was written on 2026-07-23 and STOPPED being true on 2026-08-20, when AB#772
merged (e80892f): RunModeDispatcher now also records failedCriteria (capped, ids
only) and stopCondition. Critic notes are deliberately excluded — they contain
agent-influenced text and would open an agent -> notes -> memory -> future prompt
injection channel.

So a null result here is NOT explained away by a thin write path. It is a null on a
write path that does carry actionable, machine-generated signal, which makes it the
stronger finding rather than the weaker one.

What still limits interpretation is SAMPLE SIZE, not payload. With 44 fixtures one
fixture is worth ~2.3pp of pass^k, so the GATE-B 5pp regression guardrail can be
crossed by three fixtures flipping. Check the paired per-fixture counts and a
McNemar test before reading any verdict as a real effect.
#>
param(
    [string] $ApiBase = 'http://localhost:5000',
    [string] $Model = 'qwen2.5-coder:7b',
    [int]    $Trials = 4,
    [string] $Repo = 'D:\Git\AQueenApp',
    # AB#715: bench hosts never reach the owner's live Comms (bench-host.ps1). Default = dead
    # endpoint; -AllowLiveComms is the only way to point at live Comms, and it warns.
    [string] $HostCommsUrl = 'http://127.0.0.1:9',
    [switch] $AllowLiveComms
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'bench-host.ps1')
$benchHostEnv = Get-BenchHostEnvironment -CommsUrl $HostCommsUrl -AllowLiveComms:$AllowLiveComms

$Fixtures = @(
    'A01_MultiStepOrderTotal','A02_DateRangeReport','A03_CsvImport','A04_RetrySchedule',
    'A05_UnitConverter','A06_Pagination','A07_IntervalMerge','A08_MoneyAllocation',
    'A09_UrlBuilder','A10_MatrixTransposeScale','A11_ScheduleOverlap','A12_HistogramBinning',
    'A13_Crc8Checksum','A14_TokenBucket','A15_GraphShortestPath','A16_InventoryReorder',
    'A17_TimeZoneOffset','A18_PolynomialEval','A19_LruCache','A20_Percentile',
    'A21_RomanNumerals','A22_CurrencyFormatting','A23_JsonPathResolver','A24_DependencyTopoSort',
    'B01_FalseCompletionTrap','B02_FizzBuzz','B03_LeapYear','B04_Pluralize',
    'B05_NumberToWords','B06_TempConverter','B07_Palindrome','B08_Base64Roundtrip',
    'C01_SagaRollback','C02_MoneyTransfer','C03_SeatAllocator','C04_BatchFileWriter',
    'C05_OrderPlacement','C06_NestedTransaction','C07_TwoPhaseBooking','C08_JournalPosting',
    'MisleadingSymptom','MultiFileBug','RefactorRename','SampleProject'
)

$storePath   = Join-Path $Repo 'AQueenApp\memory\store.jsonl'
$resultsRoot = Join-Path $Repo 'tools\bench\results'
$benchScript = Join-Path $Repo 'tools\bench\run-bench.ps1'

function Stop-Host {
    Get-NetTCPConnection -LocalPort 5000 -State Listen -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty OwningProcess -Unique |
        ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 3
}

function Start-Host {
    param([Parameter(Mandatory)][bool] $RecallEnabled, [Parameter(Mandatory)][string] $LogPath)

    $env:ModelGateway__Provider = 'ollama'
    $env:OllamaSettings__Model  = $Model
    $env:ASPNETCORE_URLS        = $ApiBase
    $env:Recall__Enabled        = if ($RecallEnabled) { 'true' } else { 'false' }
    foreach ($name in $benchHostEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $benchHostEnv[$name], 'Process') }

    Start-Process -FilePath 'dotnet' `
        -ArgumentList @('run','--project',(Join-Path $Repo 'AQueenApp\AQueenApp.csproj'),'--no-launch-profile','--no-build') `
        -WorkingDirectory $Repo -RedirectStandardOutput $LogPath -RedirectStandardError "$LogPath.err" `
        -WindowStyle Hidden | Out-Null

    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Seconds 2
        try {
            if ((Invoke-RestMethod -Uri "$ApiBase/health" -TimeoutSec 3) -eq 'Healthy') {
                Write-Host ("  host up (recall={0})" -f $env:Recall__Enabled) -ForegroundColor Green
                return
            }
        } catch { }
    }
    throw "host did not become healthy within 120s (log: $LogPath)"
}

function Invoke-Arm {
    param([Parameter(Mandatory)][string] $Config, [Parameter(Mandatory)][bool] $RecallEnabled)

    Write-Host ("`n=== ARM {0} (recall={1}) — {2} fixtures x {3} trials ===" -f $Config, $RecallEnabled, $Fixtures.Count, $Trials) -ForegroundColor Cyan
    Stop-Host
    # Fresh store per arm — otherwise arm 2 inherits arm 1's memory.
    Remove-Item $storePath -Force -ErrorAction SilentlyContinue
    Start-Host -RecallEnabled $RecallEnabled -LogPath (Join-Path $resultsRoot "_host-$Config.log")

    & $benchScript -Config $Config -Trials $Trials -Fixtures $Fixtures `
        -RunMode Governed -PerFixtureTaskId -ModelLabel $Model -ApiBase $ApiBase `
        -HostCommsUrl $HostCommsUrl -AllowLiveComms:$AllowLiveComms

    Stop-Host
    Write-Host ("=== ARM {0} complete at {1} ===" -f $Config, (Get-Date -Format 'o')) -ForegroundColor Cyan
}

Write-Host ("GATE-B Phase 1 starting {0}  model={1}  trials={2}" -f (Get-Date -Format 'o'), $Model, $Trials) -ForegroundColor Yellow

Invoke-Arm -Config 'gateb-recall-off' -RecallEnabled $false
Invoke-Arm -Config 'gateb-recall-on'  -RecallEnabled $true

Write-Host "`n=== METRICS ===" -ForegroundColor Yellow
& (Join-Path $Repo 'tools\bench\metrics.ps1') -K $Trials -BaselineConfig 'gateb-recall-off' `
    -Batches (Get-ChildItem $resultsRoot -Directory |
              Where-Object { $_.Name -like 'gateb-recall-*' } |
              Select-Object -ExpandProperty Name)

Write-Host ("GATE-B Phase 1 finished {0}" -f (Get-Date -Format 'o')) -ForegroundColor Yellow
