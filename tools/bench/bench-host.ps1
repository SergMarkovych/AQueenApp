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

# The owner's live AQueen host listens on :5000 (scripts/run-local.ps1). A bench must never drive
# it: runs would land in the owner's run list and page through its live Comms.
$script:DefaultLiveHostUrl = 'http://localhost:5000'

function Test-LiveHostUrl {
    param([string] $Url, [string] $LiveHostUrl = $script:DefaultLiveHostUrl)
    $e = ConvertTo-CommsEndpoint $Url
    if (-not $e) { return $false }
    foreach ($live in @($script:DefaultLiveHostUrl, $LiveHostUrl)) {
        if ($live -and $e -eq (ConvertTo-CommsEndpoint $live)) { return $true }
    }
    return $false
}

function Assert-BenchApiBaseSafe {
    [CmdletBinding()]
    param([string] $ApiBase, [string] $LiveHostUrl = $script:DefaultLiveHostUrl, [switch] $AllowLiveHost)
    if ([string]::IsNullOrWhiteSpace($ApiBase) -or -not (ConvertTo-CommsEndpoint $ApiBase)) {
        throw "-ApiBase '$ApiBase' is not an absolute URL. Pass the bench host URL start-bench-host.ps1 printed."
    }
    # AB#862: the bench sends the host's API token to -ApiBase, and a bench host only ever
    # listens on localhost (start-bench-host.ps1), so anything but a loopback http(s) URL is refused.
    $u = [Uri]$ApiBase
    if ($u.Scheme -notin @('http', 'https') -or $u.UserInfo -or $u.Host.ToLowerInvariant() -notin @('localhost', '127.0.0.1', '[::1]')) {
        throw "-ApiBase $ApiBase is not a loopback URL: only http(s)://localhost, 127.0.0.1 or [::1] (any port) may receive the AQueen API token."
    }
    if (-not (Test-LiveHostUrl -Url $ApiBase -LiveHostUrl $LiveHostUrl)) { return }
    if (-not $AllowLiveHost) {
        throw ("-ApiBase $ApiBase is the owner's LIVE host: the bench would run in the live run list and page through its live Comms. " +
            "Refusing. Start a bench host with start-bench-host.ps1 and pass the URL it prints, or pass -AllowLiveHost to drive the live host on purpose.")
    }
    Write-Warning ("!!! -AllowLiveHost: this bench drives the owner's LIVE host at $ApiBase. Its runs and owner pages are real. !!!")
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

# The full launch of one bench host (start-bench-host.ps1): its environment (bench Comms env,
# Development, provider/model, its own DB under HostDir, the fixture holdout root, extra KEY=VALUE
# pairs) and its dotnet arguments. -BenchNonIsolated turns the Light lane on and adds the
# --bench-non-isolated switch; the host itself then refuses live Comms (BenchHostCommsGuard).
# Comms/inbox settings cannot be smuggled in through -ExtraEnv.
function Get-BenchHostLaunchSpec {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][int] $Port,
        [Parameter(Mandatory)][string] $HostDir,
        [Parameter(Mandatory)][string] $RepoRoot,
        [ValidateSet('ollama', 'llamacpp')][string] $Provider = 'ollama',
        [string] $Model = 'qwen2.5-coder:14b',
        [string] $Configuration = 'Debug',
        [string[]] $ExtraEnv,
        [switch] $BenchNonIsolated,
        [string] $CommsUrl = $script:BenchDeadCommsUrl,
        [string] $LiveCommsUrl = $script:DefaultLiveCommsUrl,
        [switch] $AllowLiveComms
    )
    $binDir = Join-Path $RepoRoot "AQueenApp\bin\$Configuration\net10.0"
    $envMap = Get-BenchHostEnvironment -CommsUrl $CommsUrl -LiveCommsUrl $LiveCommsUrl -AllowLiveComms:$AllowLiveComms
    $envMap['ASPNETCORE_ENVIRONMENT'] = 'Development'
    $envMap['ModelGateway__Provider'] = $Provider
    if ($Provider -eq 'ollama') { $envMap['OllamaSettings__Model'] = $Model } else { $envMap['LlamaCppSettings__ModelLabel'] = $Model }
    $envMap['ConnectionStrings__Default'] = "Data Source=$(Join-Path $HostDir 'aqueen.db')"
    $envMap['ReferenceTests__HoldoutRoots__0'] = Join-Path $RepoRoot 'tests\Fixtures'
    $envMap['GovernanceLanes__LightLaneEnabled'] = if ($BenchNonIsolated) { 'true' } else { 'false' }
    foreach ($pair in @($ExtraEnv | ForEach-Object { $_ -split ',' } | Where-Object { $_ -and $_.Trim() })) {
        $i = $pair.IndexOf('=')
        if ($i -lt 1) { throw "-ExtraEnv entry '$pair' is not KEY=VALUE." }
        $k = $pair.Substring(0, $i).Trim()
        if ($k -match $script:BenchCommsEnvPattern) { throw "-ExtraEnv may not set ${k}: a bench host's Comms and inbox settings come from -HostCommsUrl only." }
        if ($k -match '^(DOTNET_|ASPNETCORE_)?GovernanceLanes(__|:)BenchNonIsolatedOverride$') { throw "-ExtraEnv may not set $k; use -BenchNonIsolated." }
        $envMap[$k] = $pair.Substring($i + 1)
    }
    $argList = @((Join-Path $binDir 'AQueenApp.dll'), '--urls', "http://localhost:$Port", '--contentRoot', $binDir)
    if ($BenchNonIsolated) { $argList += '--bench-non-isolated' }
    [pscustomobject]@{ Environment = $envMap; Arguments = $argList; BinDir = $binDir; ApiBase = "http://localhost:$Port" }
}
