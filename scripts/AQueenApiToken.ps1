#Requires -Version 7.0
<#
.SYNOPSIS
    AB#862: the AQueen API token for scripts that call the run API. Dot-source this file,
    then pass -Headers (Get-AQueenApiHeaders -ApiBase $url) to Invoke-RestMethod /
    Invoke-WebRequest.

.DESCRIPTION
    The host creates the token on its first start in the host-only secret store
    (%LOCALAPPDATA%\AQueen\secrets\AQUEEN_API_TOKEN.dpapi: DPAPI CurrentUser, the secret
    name as entropy) and requires it as "Authorization: Bearer <token>" on every /api call.
    Only the Windows user the host runs as can decrypt it. The value is never printed.
    /health needs no token.

    The token is only handed out for a loopback API: -ApiBase must be http(s)://localhost,
    127.0.0.1 or [::1] (any port), so a typo or a remote URL never receives it.
#>

function Test-AQueenLoopbackApiBase {
    [CmdletBinding()]
    [OutputType([bool])]
    param([string]$ApiBase)

    $uri = $null
    if ([string]::IsNullOrWhiteSpace($ApiBase) -or -not [Uri]::TryCreate($ApiBase, [UriKind]::Absolute, [ref]$uri)) {
        return $false
    }
    if ($uri.Scheme -notin @('http', 'https') -or -not [string]::IsNullOrEmpty($uri.UserInfo)) {
        return $false
    }
    return $uri.Host.ToLowerInvariant() -in @('localhost', '127.0.0.1', '[::1]')
}

function Get-AQueenApiHeaders {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)][string]$ApiBase,
        [string]$SecretsDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AQueen/secrets')
    )

    if (-not (Test-AQueenLoopbackApiBase -ApiBase $ApiBase)) {
        throw "Refusing to send the AQueen API token to '$ApiBase': only http(s)://localhost, 127.0.0.1 or [::1] (any port) may receive it."
    }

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
