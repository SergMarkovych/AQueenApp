#Requires -Version 7.0
<#
.SYNOPSIS
    AB#862: the AQueen API token for scripts that call the run API. Dot-source this file,
    then pass -Headers (Get-AQueenApiHeaders) to Invoke-RestMethod / Invoke-WebRequest.

.DESCRIPTION
    The host creates the token on its first start in the host-only secret store
    (%LOCALAPPDATA%\AQueen\secrets\AQUEEN_API_TOKEN.dpapi: DPAPI CurrentUser, the secret
    name as entropy) and requires it as "Authorization: Bearer <token>" on every /api call.
    Only the Windows user the host runs as can decrypt it. The value is never printed.
    /health needs no token.
#>

function Get-AQueenApiHeaders {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [string]$SecretsDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AQueen/secrets')
    )

    $name = 'AQUEEN_API_TOKEN'
    $path = Join-Path $SecretsDirectory "$name.dpapi"
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "No AQueen API token at $path. Start the AQueen host once (it creates the token), as the same Windows user."
    }

    $entropy = [System.Text.Encoding]::UTF8.GetBytes("aqueen-host-secret-v1:$name")
    $plain = [System.Security.Cryptography.ProtectedData]::Unprotect(
        [System.IO.File]::ReadAllBytes($path), $entropy, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    try {
        return @{ Authorization = "Bearer $([System.Text.Encoding]::UTF8.GetString($plain))" }
    }
    finally {
        [Array]::Clear($plain, 0, $plain.Length)
    }
}
