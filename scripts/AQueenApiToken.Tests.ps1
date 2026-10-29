#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for AQueenApiToken.ps1 (AB#862): the API token is only handed out for a
    loopback -ApiBase, and is read from the host's DPAPI store format. No Pester dependency;
    exits non-zero on any mismatch. Never touches the real %LOCALAPPDATA%\AQueen.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'AQueenApiToken.ps1')

$failures = 0
function Assert-True {
    param([bool] $Cond, [string] $Name)
    if ($Cond) { Write-Host ("  PASS  {0}" -f $Name) -ForegroundColor Green }
    else { Write-Host ("  FAIL  {0}" -f $Name) -ForegroundColor Red; $script:failures++ }
}
function Assert-Throws {
    param([scriptblock] $Block, [string] $Like, [string] $Name)
    try { & $Block; Assert-True $false "$Name (did not throw)" }
    catch { Assert-True ($_.Exception.Message -like $Like) "$Name ($($_.Exception.Message))" }
}

$root = Join-Path ([IO.Path]::GetTempPath()) ("aqueen-api-token-tests-" + [guid]::NewGuid().ToString('N'))
$secrets = Join-Path $root 'secrets'
try {
    $null = New-Item -ItemType Directory -Path $secrets -Force
    $entropy = [Text.Encoding]::UTF8.GetBytes('aqueen-host-secret-v1:AQUEEN_API_TOKEN')
    $blob = [Security.Cryptography.ProtectedData]::Protect(
        [Text.Encoding]::UTF8.GetBytes('self-check-token'), $entropy, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    [IO.File]::WriteAllBytes((Join-Path $secrets 'AQUEEN_API_TOKEN.dpapi'), $blob)

    Write-Host 'loopback ApiBase gets the token' -ForegroundColor Cyan
    foreach ($u in 'http://localhost:5000', 'https://LOCALHOST:7001/', 'http://127.0.0.1:5101', 'http://[::1]:5000') {
        $h = Get-AQueenApiHeaders -ApiBase $u -SecretsDirectory $secrets
        Assert-True ($h.Authorization -eq 'Bearer self-check-token') "$u gets the token"
    }

    Write-Host 'anything else is refused before the store is read' -ForegroundColor Cyan
    foreach ($u in 'http://192.168.1.20:5000', 'https://aqueen.azurewebsites.net', 'http://localhost.evil.example:5000',
        'http://user@localhost:5000', 'ftp://localhost:5000', 'localhost:5000', '/api/runs') {
        Assert-Throws { Get-AQueenApiHeaders -ApiBase $u -SecretsDirectory $secrets } '*Refusing to send the AQueen API token*' "'$u' refuses"
    }

    Assert-Throws { Get-AQueenApiHeaders -ApiBase '' -SecretsDirectory $secrets } "*parameter 'ApiBase'*" 'an empty ApiBase refuses (mandatory)'

    Write-Host 'missing token' -ForegroundColor Cyan
    Assert-Throws { Get-AQueenApiHeaders -ApiBase 'http://localhost:5000' -SecretsDirectory (Join-Path $root 'none') } '*No AQueen API token*' 'no token file names the fix'
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures -gt 0) { Write-Host "FAILED: $failures" -ForegroundColor Red; exit 1 }
Write-Host 'OK: AQueenApiToken.ps1 verified.' -ForegroundColor Green
