#requires -Version 7.0
# Strong-model arm for AB#510: does a stronger model (Sonnet via the claude-cli
# provider, ADR-0013) clear the fixtures qwen2.5-coder:14b deterministically
# FAILED (0/3 in batch qwen14b-passk-20260616-224103)? If it clears most, the
# cheap-model ceiling is a capability gap -> the strong arm wins the fork.
#
# COST: $0 metered -- claude-cli runs under subscription auth (no API key). It
# DOES consume Claude subscription QUOTA (each AQueen step = one `claude -p` call;
# ~18 runs x ~15 steps ~= 270 calls). Can rate-limit your own Claude usage.
#
# Swaps the AQueen host to the claude-cli provider, runs the bench on qwen's
# walls, then you can re-point the host back to Ollama. Run from any cwd.
[CmdletBinding()]
param(
    [string] $Model    = 'claude-sonnet-4-6',
    [string] $Config   = 'sonnet-walls',
    [int]    $Trials   = 1,
    [string] $Dll      = 'D:\Git\AQueenApp\AQueenApp\bin\Debug\net10.0\AQueenApp.dll',
    [string] $ApiBase  = 'http://localhost:5000',
    [int]    $PerRunTimeoutSec = 600,
    # qwen's 18 deterministic-fail fixtures (0/3). Add the 8 partials to also
    # measure lift on stochastic items: A02 A06 A10 A11 A13 C02 C06 C07.
    [string[]] $Fixtures = @(
        'RefactorRename','A01_MultiStepOrderTotal','A03_CsvImport','A09_UrlBuilder',
        'A14_TokenBucket','A15_GraphShortestPath','A16_InventoryReorder','A18_PolynomialEval',
        'A19_LruCache','A20_Percentile','A21_RomanNumerals','A22_CurrencyFormatting',
        'A23_JsonPathResolver','B05_NumberToWords','B08_Base64Roundtrip',
        'C01_SagaRollback','C05_OrderPlacement','C08_JournalPosting'
    )
)
$ErrorActionPreference = 'Stop'
$logDir = 'D:\Git\AQueenApp\tools\bench\results'
$pidFile = Join-Path $logDir '_aqueen-host.pid'

if (-not (Get-Command claude -ErrorAction SilentlyContinue)) {
    throw "claude CLI not on PATH -- the claude-cli provider needs it."
}

Write-Host "Stopping any current AQueen host..."
Get-Content $pidFile -ErrorAction SilentlyContinue | ForEach-Object { try { Stop-Process -Id ([int]$_) -Force -ErrorAction SilentlyContinue } catch {} }
Start-Sleep -Seconds 3

Write-Host "Starting AQueen host on claude-cli provider (Model=$Model)..."
$out = Join-Path $logDir '_aqueen-strong.out.log'; $err = Join-Path $logDir '_aqueen-strong.err.log'
# Override via ENV (double-underscore) -- CreateBuilder always reads env vars,
# whereas command-line --Key:Sub=val only binds if the app passed args to the
# builder (it does not -- a silent qwen run resulted, AB#510 2026-06-17).
# Start-Process inherits this process's env, so the child host picks these up.
$env:ModelGateway__Provider     = 'claude-cli'
$env:ClaudeCliSettings__Model   = $Model
$args = @('exec', $Dll, '--urls', $ApiBase)
$p = Start-Process -FilePath 'dotnet' -ArgumentList $args -WorkingDirectory (Split-Path $Dll | Split-Path | Split-Path | Split-Path) `
        -RedirectStandardOutput $out -RedirectStandardError $err -PassThru -WindowStyle Hidden
$p.Id | Set-Content $pidFile
$up = $false
for ($i=0; $i -lt 20; $i++) { Start-Sleep -Seconds 3; try { if ((Invoke-WebRequest "$ApiBase/health" -TimeoutSec 4 -SkipHttpErrorCheck).StatusCode -eq 200) { $up=$true; break } } catch {} }
if (-not $up) { Write-Host "Host NOT up. err tail:"; Get-Content $err -Tail 20 -ErrorAction SilentlyContinue; throw "host start failed" }
Write-Host "Host up (PID $($p.Id)). Running strong arm: $($Fixtures.Count) fixtures x$Trials trials."

& 'D:\Git\AQueenApp\tools\bench\run-bench.ps1' -Config $Config -Trials $Trials -Fixtures $Fixtures -ApiBase $ApiBase -PerRunTimeoutSec $PerRunTimeoutSec

Write-Host "`nDone. Score with: pwsh -File compute-passk.ps1 -ConfigPrefix $Config"
Write-Host "Re-point host to Ollama when finished (stop PID $($p.Id), relaunch the qwen host)."
