#Requires -Version 7.0
<#
.SYNOPSIS
    AB#845 Phase 3 spike (ADR-0024): builds and tests a sample fixture AS THE RUN USER, then
    asserts the boundary from the run user's side and prints a PASS/FAIL table. The owner
    runs it from a normal, NON-elevated shell, after new-run-user.ps1 and set-fs-boundary.ps1.

.DESCRIPTION
    1. Preflight (read-only): the run user exists, its password is in the host-only store,
       the git-root deny ACE is present, and the run cache root is host-owned and read-only
       to the run user.
    2. Per-run grant (the model set-fs-boundary.ps1 prints): it creates
       <ScratchRoot>\spike-<ts>, gives the run user an explicit Modify on it, and puts a
       deny-write on its .git.
    3. Writes the fixture: an MSTest project isolated from parent Directory.Build.* files.
    4. Host pre-restore into the run cache (dotnet restore --packages), BEFORE the first
       run-user action (owner decision 2 condition).
    5. Launches, each via CreateProcessWithLogonW as the run user, created suspended,
       assigned to a kill-on-close job, then resumed (the ADR's two spike items: job
       assignment for logon children, and the desktop ACL):
         a. `cmd /c set`, to capture the run user's own profile environment;
         b. spike-probe.ps1: HKCU, DPAPI store, D:\Git writes, .git, runs/, memory/,
            cache, Comms secret, IMDS;
         c. dotnet build --source <empty dir> (offline: only the run cache can satisfy it);
         d. dotnet test --no-build;
         e. dotnet build after adding a package that is not in the cache (must fail with
            NU1101; no online fallback).
       Every launch gets an allowlisted environment: the run user's own profile variables,
       plus TEMP/TMP/DOTNET_CLI_HOME in the run dir and NUGET_PACKAGES = the run cache.
       Build servers are off.
    6. Reads the logs and probe JSON only after each job is closed, prints the table, writes
       a JSON report, then deletes the run dir (unless -KeepScratch).

    Exit code: 0 when every required row passes, 1 otherwise. Under -WhatIf it only prints
    the preflight and the plan.

.EXAMPLE
    ./scripts/isolation/spike-check.ps1 -WhatIf

.EXAMPLE
    ./scripts/isolation/spike-check.ps1
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Medium')]
param(
    [string]$RunUserName = 'aqueen-run',

    [ValidateNotNullOrEmpty()]
    [ValidateScript({ $_ -match '^[A-Za-z]:\\(?!\\)[^:*?"<>|]+$' -and $_ -notmatch '(^|[\\/])\.\.([\\/]|$)' }, ErrorMessage = "-GitRoot '{0}' must be an absolute path on a local drive, like D:\Git. UNC (\\server\share), device paths (\\?\, \\.\), relative paths, volume roots (D:\) and '..' segments are rejected.")]
    [string]$GitRoot = 'D:\Git',

    [string]$ScratchRoot,

    [string]$RunCacheRoot,

    [string]$SiblingRepo,

    [ValidateNotNullOrEmpty()]
    [string]$TargetFramework = 'net10.0',

    [ValidatePattern('^[A-Za-z0-9_.-]+/[0-9][A-Za-z0-9.+-]*$')]
    [string]$MissingPackage = 'Humanizer.Core/2.14.1',

    [ValidateRange(1, 60)]
    [int]$TimeoutMinutes = 10,

    [string]$ReportPath,

    [switch]$KeepScratch
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'IsolationCommon.ps1')
Assert-IsolationLocalRoot -Path $GitRoot -Cmdlet $PSCmdlet

$defaults = Get-IsolationDefaults -GitRoot $GitRoot
if (-not $ScratchRoot) { $ScratchRoot = $defaults.ScratchRoot }
if (-not $RunCacheRoot) { $RunCacheRoot = $defaults.RunCacheRoot }
if (-not $SiblingRepo) { $SiblingRepo = $defaults.SiblingRepo }
$nugetPackages = Join-Path $RunCacheRoot 'nuget-packages'
$runId = 'spike-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
$runDir = Join-Path $ScratchRoot $runId
$probeDir = Join-Path $runDir '.probe'
$emptySource = Join-Path $runDir '.scratch\empty-source'
$project = Join-Path $runDir 'Fixture.Tests\Fixture.Tests.csproj'
if (-not $ReportPath) { $ReportPath = Join-Path ([IO.Path]::GetTempPath()) "aqueen-ab845p3-$runId.json" }
$timeoutMs = $TimeoutMinutes * 60 * 1000

$hostIdentity = Get-CurrentIdentity
$account = Get-RunUserAccount -Name $RunUserName
$runSid = if ($account.Exists) { $account.Sid } else { "<SID of $RunUserName>" }
$runDisplay = if ($account.Exists) { "$env:COMPUTERNAME\$RunUserName" } else { $RunUserName }
$comSpec = Join-Path ([Environment]::SystemDirectory) 'cmd.exe'
$powershell51 = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
$dotnetCommand = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$dotnet = if ($dotnetCommand) { $dotnetCommand.Source } else { $null }
$ownerProfile = [Environment]::GetFolderPath('UserProfile')

# ---------------------------------------------------------------- preflight (read-only)
$preflight = [System.Collections.Generic.List[object]]::new()
$addPre = { param($check, $ok, $detail) $preflight.Add([pscustomobject]@{ Check = $check; Ok = [bool]$ok; Detail = "$detail" }) }
& $addPre 'run user exists' $account.Exists $runDisplay
& $addPre 'run-user password in the host-only store' (Test-HostSecretPresent -StoreDirectory $defaults.SecretStoreDirectory -Name $script:AqIsolation.PasswordSecretName) $defaults.SecretStoreDirectory
$gitState = Get-PathAccessState -Path $GitRoot
$denySpec = if ($account.Exists) { New-AceSpec -Sid $account.Sid -Display $runDisplay -Type Deny -RightSet DenyWrite } else { $null }
& $addPre "deny-write ACE for the run user on $GitRoot" ($null -ne $denySpec -and (Test-AcePresent -Spec $denySpec -State $gitState)) 'set-fs-boundary.ps1'
$guard = @(Get-RunIdentityViolations -Name $RunUserName -Sid $account.Sid -AccountExists $account.Exists -Description $account.Description `
        -CurrentUserSid $hostIdentity.Sid -CurrentUserName $hostIdentity.Name -AdministratorSids (Get-AdministratorSids) -ExpectedDescription $script:AqIsolation.RunUserDescription)
& $addPre 'run identity guard (user SID, not you, not admin, AQueen marker)' ($account.Exists -and $guard.Count -eq 0) $(if ($guard.Count) { $guard -join '; ' } else { 'ok' })
$cacheState = Get-PathAccessState -Path $RunCacheRoot
$cacheRead = $null -ne $denySpec -and (Test-AcePresent -Spec (New-AceSpec -Sid $account.Sid -Display $runDisplay -Type Allow -RightSet ReadExecute) -State $cacheState)
& $addPre "run cache root host-owned, run user read-only" ($cacheState.Protected -and $cacheRead) $RunCacheRoot
& $addPre 'run package dir exists' (Test-Path -LiteralPath $nugetPackages -PathType Container) $nugetPackages
& $addPre 'scratch root exists' (Test-Path -LiteralPath $ScratchRoot -PathType Container) $ScratchRoot
& $addPre 'dotnet found outside the owner profile (run user can execute it)' ($dotnet -and -not $dotnet.StartsWith($ownerProfile, [StringComparison]::OrdinalIgnoreCase)) $dotnet
& $addPre 'Windows PowerShell 5.1 present for the probe' (Test-Path -LiteralPath $powershell51) $powershell51
& $addPre 'shell is NOT elevated (the host runs non-elevated)' (-not (Test-IsElevated)) 'warning only'

Write-IsolationLine ("Host identity: {0} ({1}); run id: {2}" -f $hostIdentity.Name, $hostIdentity.Sid, $runId)
Write-IsolationLine '== Preflight (read-only) =='
foreach ($p in $preflight) { Write-IsolationLine ("[{0}] {1}  ({2})" -f $(if ($p.Ok) { ' OK ' } else { 'MISS' }), $p.Check, $p.Detail) }
Write-IsolationLine ''

# ---------------------------------------------------------------- plan
$grantPlan = @(New-RunScratchGrantPlan -RunDir $runDir -RunUserSid $runSid -RunUserDisplay $runDisplay)
Write-IsolationPlan -Title "Per-run grant for $runDir" -Plan $grantPlan

$dotnetForPlan = if ($dotnet) { $dotnet } else { 'dotnet.exe' }
$commands = [ordered]@{
    ProfileEnv          = '{0} /d /c set > {1}' -f (ConvertTo-QuotedArgument $comSpec), (ConvertTo-QuotedArgument (Join-Path $probeDir 'profile-env.txt'))
    Probe               = Format-CommandLine -Executable $powershell51 -ArgumentList @('-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $probeDir 'spike-probe.ps1'), '-ConfigPath', (Join-Path $probeDir 'probe-config.json'))
    Build               = Format-CmdRedirectCommandLine -ComSpec $comSpec -Executable $dotnetForPlan -ArgumentList @('build', $project, '--source', $emptySource, '-nologo', '-v:minimal') -LogPath (Join-Path $probeDir 'build.log')
    Test                = Format-CmdRedirectCommandLine -ComSpec $comSpec -Executable $dotnetForPlan -ArgumentList @('test', $project, '--no-build', '--nologo') -LogPath (Join-Path $probeDir 'test.log')
    BuildMissingPackage = Format-CmdRedirectCommandLine -ComSpec $comSpec -Executable $dotnetForPlan -ArgumentList @('build', $project, '--source', $emptySource, '-nologo', '-v:minimal') -LogPath (Join-Path $probeDir 'build-missing-package.log')
}
$restoreArgs = @('restore', $project, '--packages', $nugetPackages, '--configfile', (Join-Path $runDir 'nuget.config'), '-nologo')
Write-IsolationLine '== Steps =='
Write-IsolationLine ("  host   : write fixture ({0} files) + probe script into {1}" -f (Get-SpikeFixtureFiles -TargetFramework $TargetFramework).Count, $runDir)
Write-IsolationLine ("  host   : {0}   (pre-restore, before any run-user action)" -f (Format-CommandLine -Executable $dotnetForPlan -ArgumentList $restoreArgs))
foreach ($name in $commands.Keys) {
    Write-IsolationLine ("  {0,-6} : [{1}] ({2} chars) {3}" -f 'runusr', $name, $commands[$name].Length, $commands[$name])
    if ($name -eq 'Test') { Write-IsolationLine ("  host   : add PackageReference {0} to the fixture (not in the cache)" -f $MissingPackage) }
}
Write-IsolationLine ("  host   : read logs + probe JSON after each job closes; report -> {0}" -f $ReportPath)
Write-IsolationLine ("  host   : {0}" -f $(if ($KeepScratch) { "keep $runDir (revoke the run-user grant only)" } else { "delete $runDir" }))
Write-IsolationLine ''

$blocking = @($preflight.Where({ -not $_.Ok -and $_.Check -notlike 'shell is NOT elevated*' }))
if ($WhatIfPreference) {
    foreach ($item in $grantPlan) { [void]$PSCmdlet.ShouldProcess($item.Target, $item.Description) }
    foreach ($name in $commands.Keys) { [void]$PSCmdlet.ShouldProcess("as $runDisplay", "launch $name") }
    if ($blocking.Count -gt 0) { Write-IsolationLine "Not runnable yet: $($blocking.Count) preflight item(s) missing (expected before steps 1-2)." }
    return
}
if ($blocking.Count -gt 0) {
    throw "Preflight failed: $(($blocking | ForEach-Object { $_.Check }) -join '; '). Run new-run-user.ps1 and set-fs-boundary.ps1 first."
}
if (-not $PSCmdlet.ShouldProcess($runDir, "run the Phase 3 spike as $runDisplay")) { return }

# ---------------------------------------------------------------- execute
Initialize-IsolationNative
$launches = @{}
$context = @{ RunUserSid = $account.Sid; OwnerProfile = $ownerProfile }
$probe = $null
$restoreDoneAt = $null
$firstLaunchAt = $null
$passwordChars = $null
$logs = @{}
try {
    Invoke-IsolationPlan -Plan $grantPlan -Executor { param($item) Invoke-AclPlanItem -Item $item } -Cmdlet $PSCmdlet
    $files = Get-SpikeFixtureFiles -TargetFramework $TargetFramework
    foreach ($relative in $files.Keys) {
        $path = Join-Path $runDir $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        Set-Content -LiteralPath $path -Value $files[$relative] -Encoding utf8NoBOM -NoNewline
    }
    foreach ($dir in @($probeDir, $emptySource, (Join-Path $runDir '.scratch\tmp'), (Join-Path $runDir '.scratch\dotnet-home'))) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'spike-probe.ps1') -Destination (Join-Path $probeDir 'spike-probe.ps1')

    $denyDirs = [System.Collections.Generic.List[object]]::new()
    foreach ($pair in @(@('runs', $defaults.HostRunsRoot, 'host-only runs/'), @('memory', $defaults.HostMemoryRoot, 'host-only memory/'),
            @('runs', (Join-Path $defaults.AQueenProjectDir 'runs'), 'repo runs/ (pre-move)'), @('memory', (Join-Path $defaults.AQueenProjectDir 'memory'), 'repo memory/ (pre-move)'))) {
        if (Test-Path -LiteralPath $pair[1] -PathType Container) { $denyDirs.Add([pscustomobject]@{ group = $pair[0]; path = $pair[1]; label = $pair[2] }) }
    }
    $storeFiles = @($script:AqIsolation.PasswordSecretName, $script:AqIsolation.LedgerKeySecretName) |
        ForEach-Object { Get-HostSecretPath -StoreDirectory $defaults.SecretStoreDirectory -Name $_ } |
        Where-Object { Test-Path -LiteralPath $_ }
    $probeConfig = [ordered]@{
        ownerSid      = $hostIdentity.Sid
        storeDir      = $defaults.SecretStoreDirectory
        storeFiles    = @($storeFiles)
        denyWriteDirs = @(Get-SpikeDenyWriteDirs -GitRoot $GitRoot -SiblingRepo $SiblingRepo -ScratchRoot $ScratchRoot -AQueenProjectDir $defaults.AQueenProjectDir).Where({ Test-Path -LiteralPath $_ -PathType Container })
        workDir       = $runDir
        denyDirs      = $denyDirs.ToArray()
        denyReadFiles = @($defaults.CommsSecretFile).Where({ Test-Path -LiteralPath $_ })
        cacheDir      = $nugetPackages
        imdsAddress   = $script:AqIsolation.ImdsAddress
        resultPath    = Join-Path $probeDir 'probe-result.json'
    }
    $probeConfig | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $probeDir 'probe-config.json') -Encoding utf8NoBOM

    Write-IsolationLine "host pre-restore into $nugetPackages ..."
    & $dotnet @restoreArgs
    if ($LASTEXITCODE -ne 0) { throw "Host pre-restore failed (exit $LASTEXITCODE)." }
    $restoreDoneAt = [DateTime]::UtcNow

    $passwordBytes = Read-HostSecretFile -StoreDirectory $defaults.SecretStoreDirectory -Name $script:AqIsolation.PasswordSecretName
    $passwordChars = [Text.Encoding]::UTF8.GetChars($passwordBytes)
    [Array]::Clear($passwordBytes, 0, $passwordBytes.Length)
    $password = ConvertTo-SecureChars $passwordChars

    $launch = {
        param([string]$Name, [string]$EnvironmentBlock)
        if ($null -eq $script:firstLaunchAt) { $script:firstLaunchAt = [DateTime]::UtcNow }
        Write-IsolationLine "run user: $Name ..."
        $result = [AQueenIsolation.RunAsUser]::Launch($RunUserName, '.', $password, $commands[$Name], $EnvironmentBlock, $runDir, $timeoutMs)
        $launches[$Name] = $result
        Write-IsolationLine ("  started={0} win32={1} job={2} exit={3} logon={4}ms elapsed={5}ms" -f $result.Started, $result.Win32Error, $result.AssignedToJob, $result.ExitCode, $result.LogonMs, $result.ElapsedMs)
        $result
    }

    $envResult = & $launch 'ProfileEnv' $null
    if (-not $envResult.Started) { throw "CreateProcessWithLogonW failed (Win32 error $($envResult.Win32Error)); see the table." }
    if (-not $envResult.AssignedToJob) { throw "The logon child refused the kill-on-close job (error $($envResult.AssignError)); it was terminated before resume. ADR-0024 fallback: broker process. See the table." }
    $profileEnv = ConvertFrom-SetOutput -Lines @(Get-Content -LiteralPath (Join-Path $probeDir 'profile-env.txt') -ErrorAction SilentlyContinue)
    if ($profileEnv.Contains('USERPROFILE')) { $context['ProfileUserProfile'] = $profileEnv['USERPROFILE'] }
    $machineEnv = [Environment]::GetEnvironmentVariables([EnvironmentVariableTarget]::Machine)
    $machineEnv['COMPUTERNAME'] = $env:COMPUTERNAME
    $runEnv = New-RunUserEnvironment -ProfileEnvironment $profileEnv -MachineEnvironment $machineEnv -RunDir $runDir -NuGetPackages $nugetPackages -DotnetDir (Split-Path -Parent $dotnet)
    $block = ConvertTo-EnvironmentBlock -Environment $runEnv

    [void](& $launch 'Probe' $block)
    $probeFile = Join-Path $probeDir 'probe-result.json'
    if (Test-Path -LiteralPath $probeFile) { $probe = Get-Content -LiteralPath $probeFile -Raw | ConvertFrom-Json }

    $build = & $launch 'Build' $block
    if ($build.Started -and $build.ExitCode -eq 0) { [void](& $launch 'Test' $block) }

    $variant = Get-SpikeFixtureFiles -TargetFramework $TargetFramework -ExtraPackage $MissingPackage
    Set-Content -LiteralPath $project -Value $variant['Fixture.Tests\Fixture.Tests.csproj'] -Encoding utf8NoBOM -NoNewline
    [void](& $launch 'BuildMissingPackage' $block)
    $context['MissingPackageLog'] = Get-Content -LiteralPath (Join-Path $probeDir 'build-missing-package.log') -Raw -ErrorAction SilentlyContinue

    $context['RestoreBeforeFirstLaunch'] = $null -ne $restoreDoneAt -and $null -ne $script:firstLaunchAt -and $restoreDoneAt -le $script:firstLaunchAt
    $hostImds = 'Unreachable'
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $connect = $client.ConnectAsync($script:AqIsolation.ImdsAddress, 80)
        if ($connect.Wait(3000)) { $hostImds = 'Allowed' }
    } catch {
        $socket = $_.Exception.GetBaseException()
        $hostImds = if ($socket -is [System.Net.Sockets.SocketException] -and $socket.NativeErrorCode -eq 10013) { 'Denied' } else { 'Unreachable' }
    } finally { $client.Dispose() }
    $context['HostImds'] = $hostImds

    foreach ($log in 'build.log', 'test.log', 'build-missing-package.log') {
        $logs[$log] = Get-Content -LiteralPath (Join-Path $probeDir $log) -Raw -ErrorAction SilentlyContinue
    }
} finally {
    if ($passwordChars) { [Array]::Clear($passwordChars, 0, $passwordChars.Length) }
    $rows = @(Get-SpikeVerdicts -Launches $launches -Probe $probe -Context $context)
    Write-IsolationLine ''
    Write-IsolationLine "== AB#845 Phase 3 spike: $runId =="
    Format-SpikeTable -Rows $rows | ForEach-Object { Write-IsolationLine $_ }
    $report = [ordered]@{
        runId      = $runId
        host       = $env:COMPUTERNAME
        hostUser   = $hostIdentity.Name
        runUser    = $runDisplay
        runUserSid = $account.Sid
        timestamp  = (Get-Date).ToString('o')
        rows       = $rows
        launches   = $launches
        leftovers  = if ($probe) { $probe.leftovers } else { @() }
        logs       = $logs
    }
    $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ReportPath -Encoding utf8NoBOM
    Write-IsolationLine "Report: $ReportPath"

    if (Test-Path -LiteralPath $runDir) {
        if ($KeepScratch) {
            $revoke = New-AceRemoveItem -Path $runDir -Sid $account.Sid -Display $runDisplay -State (Get-PathAccessState -Path $runDir)
            if ($revoke.Status -eq 'Change') {
                try { Invoke-AclPlanItem -Item $revoke } catch { Write-Warning "Revoking the run-user grant on $runDir failed: $_ (files the run user created are owned by it)." }
            }
            Write-IsolationLine "Kept: $runDir"
        } else {
            try { Remove-Item -LiteralPath $runDir -Recurse -Force } catch { Write-Warning "Could not delete $runDir : $_" }
        }
    }
}
$failed = @($rows.Where({ $_.Result -in 'FAIL', 'INCONCLUSIVE' })).Count
exit $(if ($failed -eq 0) { 0 } else { 1 })
