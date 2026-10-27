#requires -Version 7.0
<#
.SYNOPSIS
    AB#715: a bench host never reaches the owner's live Comms. Functions only (dot-source it).

.DESCRIPTION
    The Phase 3 bench once ran hosts on the default CommsClient:BaseAddress (localhost:5113, the
    live Comms): every ask_owner paged the owner and parked the serial run queue for the 1 h
    answer timeout. A bench host therefore gets:
      * CommsClient__BaseAddress = a dead endpoint (127.0.0.1:9), so an ask_owner question is
        undelivered and the run safe-pauses at once (RunInputAwaiter, AB#518);
      * InboxConsumer__Enabled = false, so it never polls the live inbox;
      * every inherited Comms__* / CommsClient__* / InboxConsumer__* variable (Process or User
        scope, any DOTNET_/ASPNETCORE_ prefix) cleared, so nothing leaks in from the shell.
    Pointing a bench host at live Comms needs the explicit -AllowLiveComms switch, which warns.

    * Get-BenchDeadCommsUrl       the dead endpoint
    * Test-LiveCommsUrl           is a URL the live Comms (localhost:5113 or -LiveCommsUrl)?
    * Assert-BenchCommsSafe       preflight: throw unless safe or -AllowLiveComms (then warn)
    * Get-BenchHostEnvironment    the env map to apply to a bench host process; $null = unset
#>

$script:BenchDeadCommsUrl = 'http://127.0.0.1:9'
$script:DefaultLiveCommsUrl = 'http://localhost:5113'
$script:BenchCommsEnvPattern = '^(DOTNET_|ASPNETCORE_)?(Comms|CommsClient|InboxConsumer)(__|:)'

function Get-BenchDeadCommsUrl { return $script:BenchDeadCommsUrl }

function ConvertTo-CommsEndpoint {
    param([string] $Url)
    $u = $null
    if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$u)) { return $null }
    $h = $u.Host.ToLowerInvariant().Trim('[', ']')
    if ($h -in @('localhost', '127.0.0.1', '::1')) { $h = 'loopback' }
    return ('{0}:{1}' -f $h, $u.Port)
}

function Test-LiveCommsUrl {
    param([string] $Url, [string] $LiveCommsUrl = $script:DefaultLiveCommsUrl)
    $e = ConvertTo-CommsEndpoint $Url
    if (-not $e) { return $false }
    foreach ($live in @($script:DefaultLiveCommsUrl, $LiveCommsUrl)) {
        if ($live -and $e -eq (ConvertTo-CommsEndpoint $live)) { return $true }
    }
    return $false
}

function Assert-BenchCommsSafe {
    [CmdletBinding()]
    param([string] $CommsUrl, [string] $LiveCommsUrl = $script:DefaultLiveCommsUrl, [switch] $AllowLiveComms)
    if ([string]::IsNullOrWhiteSpace($CommsUrl) -or -not (ConvertTo-CommsEndpoint $CommsUrl)) {
        throw "Bench host Comms URL '$CommsUrl' is not an absolute URL; refusing (a missing value would fall back to appsettings' live localhost:5113)."
    }
    if (-not (Test-LiveCommsUrl -Url $CommsUrl -LiveCommsUrl $LiveCommsUrl)) { return }
    if (-not $AllowLiveComms) {
        throw ("Bench host Comms URL $CommsUrl is the live Comms: every ask_owner would page the owner and park the run queue. " +
            "Refusing. Use the default dead endpoint $($script:BenchDeadCommsUrl), or pass -AllowLiveComms to page the owner on purpose.")
    }
    Write-Warning ("!!! -AllowLiveComms: this bench host talks to LIVE Comms at $CommsUrl. Every ask_owner will page the owner. !!!")
}

function Get-BenchHostEnvironment {
    [CmdletBinding()]
    param([string] $CommsUrl = $script:BenchDeadCommsUrl, [string] $LiveCommsUrl = $script:DefaultLiveCommsUrl, [switch] $AllowLiveComms)
    Assert-BenchCommsSafe -CommsUrl $CommsUrl -LiveCommsUrl $LiveCommsUrl -AllowLiveComms:$AllowLiveComms
    $map = [ordered]@{}
    $inherited = @([Environment]::GetEnvironmentVariables('Process').Keys) + @([Environment]::GetEnvironmentVariables('User').Keys)
    foreach ($name in ($inherited | ForEach-Object { [string]$_ } | Sort-Object -Unique)) {
        if ($name -match $script:BenchCommsEnvPattern) { $map[$name] = $null }
    }
    $map['CommsClient__BaseAddress'] = $CommsUrl
    $map['CommsClient__ApiKey'] = 'bench-no-comms'
    $map['InboxConsumer__Enabled'] = 'false'
    return $map
}
