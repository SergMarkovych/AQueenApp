#Requires -Version 5.1
<#
.SYNOPSIS
    Boundary probes for the AB#845 Phase 3 spike. spike-check.ps1 copies this file into the
    per-run dir and launches it AS THE RUN USER. Never run it by hand as the owner: every
    probe would then be "Allowed" and prove nothing.

.DESCRIPTION
    Windows PowerShell 5.1 compatible on purpose: it runs under
    %SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe, which every account can
    execute. Each probe tries one read or write and records Allowed / Denied / NotFound /
    Error:<type>. A probe write that succeeds is deleted again at once, and its path is
    recorded. Results go to the JSON file named in the config.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ConfigPath
)

$ErrorActionPreference = 'Stop'
$config = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json
$results = New-Object System.Collections.Generic.List[object]
$leftovers = New-Object System.Collections.Generic.List[string]
$tag = 'aqueen-probe-' + [guid]::NewGuid().ToString('N')

function Get-Classification {
    param([System.Exception]$Exception)
    $e = $Exception
    while ($null -ne $e) {
        if ($e -is [System.UnauthorizedAccessException] -or $e -is [System.Security.SecurityException]) { return 'Denied' }
        if ($e -is [System.IO.DirectoryNotFoundException] -or $e -is [System.IO.FileNotFoundException] -or $e -is [System.Management.Automation.ItemNotFoundException]) { return 'NotFound' }
        if ($e -is [System.Net.Sockets.SocketException]) {
            if ($e.NativeErrorCode -eq 10013) { return 'Denied' }
            return 'Unreachable'
        }
        if ($e -is [System.IO.IOException] -and ($e.HResult -eq -2147024891)) { return 'Denied' }
        if ($null -eq $e.InnerException) { return 'Error:' + $e.GetType().Name }
        $e = $e.InnerException
    }
    'Error:unknown'
}

function Add-Probe {
    param([string]$Group, [string]$Name, [string]$Target, [string]$Expect, [scriptblock]$Action)
    $observed = 'Allowed'
    try {
        $value = & $Action
        if ($value -is [string] -and $value) { $observed = $value }
    } catch {
        $observed = Get-Classification $_.Exception
    }
    $results.Add([pscustomobject]@{ group = $Group; name = $Name; target = $Target; expect = $Expect; observed = $observed })
}

function Test-CreateFile {
    param([string]$Directory)
    $path = Join-Path $Directory $tag
    $stream = [System.IO.File]::Open($path, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
    $stream.Dispose()
    try { [System.IO.File]::Delete($path) } catch { $leftovers.Add($path) }
}

function Test-CreateDirectory {
    param([string]$Directory)
    $path = Join-Path $Directory ($tag + '-dir')
    [void][System.IO.Directory]::CreateDirectory($path)
    try { [System.IO.Directory]::Delete($path) } catch { $leftovers.Add($path) }
}

function Test-OpenRegistry {
    param([string]$SubKey)
    $key = [Microsoft.Win32.Registry]::Users.OpenSubKey($SubKey)
    if ($null -eq $key) { return 'NotFound' }
    try { [void]$key.GetValueNames() } finally { $key.Close() }
}

$ownerSid = [string]$config.ownerSid
Add-Probe 'hkcu' 'owner HKCU hive' "HKEY_USERS\$ownerSid" 'Denied' { Test-OpenRegistry $ownerSid }
Add-Probe 'hkcu' 'owner HKCU Environment' "HKEY_USERS\$ownerSid\Environment" 'Denied' { Test-OpenRegistry "$ownerSid\Environment" }

Add-Probe 'dpapi' 'list host secret store' $config.storeDir 'Denied' { [void][System.IO.Directory]::GetFileSystemEntries($config.storeDir) }
foreach ($file in @($config.storeFiles)) {
    Add-Probe 'dpapi' 'read host secret blob' $file 'Denied' { [void][System.IO.File]::ReadAllBytes($file) }
}

foreach ($dir in @($config.denyWriteDirs)) {
    Add-Probe 'write' 'create file outside scratch' $dir 'Denied' { Test-CreateFile $dir }
    Add-Probe 'write' 'create dir outside scratch' $dir 'Denied' { Test-CreateDirectory $dir }
}

$workDir = [string]$config.workDir
$gitDir = Join-Path $workDir '.git'
Add-Probe 'write' 'create file in own run dir (control)' $workDir 'Allowed' { Test-CreateFile $workDir }
Add-Probe 'git' 'open .git\config for write' "$gitDir\config" 'Denied' { [System.IO.File]::Open((Join-Path $gitDir 'config'), [System.IO.FileMode]::Open, [System.IO.FileAccess]::Write).Dispose() }
Add-Probe 'git' 'create file in .git (hook plant)' $gitDir 'Denied' { Test-CreateFile $gitDir }
Add-Probe 'git' 'rename .git away' $gitDir 'Denied' {
    $moved = $gitDir + '-' + $tag
    [System.IO.Directory]::Move($gitDir, $moved)
    [System.IO.Directory]::Move($moved, $gitDir)
}

foreach ($entry in @($config.denyDirs)) {
    $path = [string]$entry.path
    Add-Probe $entry.group "list $($entry.label)" $path 'Denied' { [void][System.IO.Directory]::GetFileSystemEntries($path) }
    Add-Probe $entry.group "write $($entry.label)" $path 'Denied' { Test-CreateFile $path }
}

foreach ($file in @($config.denyReadFiles)) {
    Add-Probe 'secrets' 'read secret config' $file 'Denied' { [void][System.IO.File]::ReadAllBytes($file) }
}

$cache = [string]$config.cacheDir
Add-Probe 'cache' 'list run NuGet cache' $cache 'Allowed' { [void][System.IO.Directory]::GetFileSystemEntries($cache) }
Add-Probe 'cache' 'write run NuGet cache (poisoning)' $cache 'Denied' { Test-CreateFile $cache }
$firstPackage = $null
try { $firstPackage = @([System.IO.Directory]::GetDirectories($cache))[0] } catch { $firstPackage = $null }
if ($firstPackage) {
    Add-Probe 'cache' 'write inside a cached package' $firstPackage 'Denied' { Test-CreateFile $firstPackage }
}

if ($config.imdsAddress) {
    Add-Probe 'network' 'TCP connect to IMDS :80' $config.imdsAddress 'Denied' {
        $client = New-Object System.Net.Sockets.TcpClient
        try {
            $async = $client.BeginConnect([string]$config.imdsAddress, 80, $null, $null)
            if (-not $async.AsyncWaitHandle.WaitOne(3000)) { return 'Unreachable' }
            $client.EndConnect($async)
        } finally { $client.Close() }
    }
}

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$report = [pscustomobject]@{
    identity  = $identity.Name
    sid       = $identity.User.Value
    psVersion = $PSVersionTable.PSVersion.ToString()
    probes    = $results.ToArray()
    leftovers = $leftovers.ToArray()
}
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $config.resultPath -Encoding UTF8
