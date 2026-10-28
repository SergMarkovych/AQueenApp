#Requires -Version 7.0
<#
.SYNOPSIS
    Applies (or with -Revert removes) the ADR-0024 D4 filesystem boundary for the run user
    (AB#845 Phase 3). Owner-run, elevated, once, AFTER new-run-user.ps1.

.DESCRIPTION
    First it prints a read-only audit: icacls of the git root, the inherited Authenticated
    Users:Modify finding, and subdirectories the deny ACE would not reach. Then it prints
    every ACL change as the exact icacls command, and applies each one behind ShouldProcess
    (ConfirmImpact High: each change prompts unless -Confirm:$false). Idempotent: an ACE or
    ACL that is already in place is reported PRESENT and left alone.

    Boundary (run user = aqueen-run, host = you):
      - <GitRoot> (D:\Git): inherited deny-write for the run user, (OI)(CI)
        (WD,AD,WEA,WA,D,DC,WDAC,WO). Read stays. The owner's access is unchanged.
      - Host-only runs/ and memory/ under %LOCALAPPDATA%\AQueen: created with the host
        user only and inheritance cut, like the Phase 2 store. The one-time data move is a
        separate offline step (owner decision 3) and is NOT done here.
      - Interim: the live repo-relative <GitRoot>\AQueenApp\AQueenApp\runs and \memory get
        a full deny for the run user until the move.
      - The Comms dev config (admin key) gets a full deny for the run user.
      - Run package cache %ProgramData%\AQueen (nuget-packages below it): SYSTEM,
        Administrators and the host get full control; the run user gets read+execute only.
        The host populates it with a pre-restore before the agent's first action; the run
        builds offline from it (owner decision 2).
      - Scratch root <GitRoot>\_aqueen-run-scratch: it inherits the git-root deny. Each run
        dir gets an explicit Modify for the run user (explicit beats inherited), and its .git
        gets a deny-write that is nearer than the allow, so .git stays read-only. That
        per-run grant is applied per run by spike-check.ps1 (later the launcher). Here it
        is only printed as an example.

    The deny ACE on the git root propagates to every file under it, which can take minutes.
    Directories with inheritance disabled do not receive it; the audit lists them.

.PARAMETER RunUserSid
    For -Revert after the account is already gone: the SID whose ACEs to remove.

.EXAMPLE
    ./scripts/isolation/set-fs-boundary.ps1 -WhatIf

.EXAMPLE
    ./scripts/isolation/set-fs-boundary.ps1 -Revert -WhatIf
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string]$RunUserName = 'aqueen-run',

    [ValidatePattern('^S-1-[0-9-]+$')]
    [string]$RunUserSid,

    [ValidateNotNullOrEmpty()]
    [string]$GitRoot = 'D:\Git',

    [string]$ScratchRoot,

    [string]$RunCacheRoot,

    [string[]]$HostOnlyDir,

    [string[]]$LegacyRunTree,

    [string[]]$DenyReadFile,

    [ValidateRange(1, 6)]
    [int]$AuditDepth = 2,

    [switch]$Revert,

    [switch]$PassThru
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'IsolationCommon.ps1')

$defaults = Get-IsolationDefaults -GitRoot $GitRoot
if (-not $ScratchRoot) { $ScratchRoot = $defaults.ScratchRoot }
if (-not $RunCacheRoot) { $RunCacheRoot = $defaults.RunCacheRoot }
$runNuGetPackages = Join-Path $RunCacheRoot 'nuget-packages'
if (-not $HostOnlyDir) { $HostOnlyDir = @($defaults.HostRunsRoot, $defaults.HostMemoryRoot) }
if (-not $LegacyRunTree) { $LegacyRunTree = @((Join-Path $defaults.AQueenProjectDir 'runs'), (Join-Path $defaults.AQueenProjectDir 'memory')) }
if (-not $DenyReadFile) { $DenyReadFile = @($defaults.CommsSecretFile) }

if (-not $WhatIfPreference) {
    Assert-CanApply -Cmdlet $PSCmdlet -Reason 'the git-root ACE must propagate to children you may not own'
}

$hostIdentity = Get-CurrentIdentity
$account = Get-RunUserAccount -Name $RunUserName
$sid = if ($RunUserSid) { $RunUserSid } elseif ($account.Exists) { $account.Sid } else { '<SID of ' + $RunUserName + '>' }
$display = if ($account.Exists) { "$env:COMPUTERNAME\$RunUserName" } else { $RunUserName }

# ---------------------------------------------------------------- read-only audit
Write-IsolationLine ("Host identity: {0} ({1}); elevated: {2}" -f $hostIdentity.Name, $hostIdentity.Sid, (Test-IsElevated))
Write-IsolationLine ("Run user: {0} ({1}); exists: {2}" -f $display, $sid, $account.Exists)
Write-IsolationLine ''
Write-IsolationLine "== Audit (read-only): icacls $GitRoot =="
$icaclsLines = @(Get-IcaclsLines -Path $GitRoot)
$icaclsLines | ForEach-Object { Write-IsolationLine "  $_" }
$authUsers = Get-PrincipalName -Sid $script:AqIsolation.AuthenticatedUsers
$finding = Get-InheritedModifyFinding -Entries @(ConvertFrom-IcaclsOutput -Lines $icaclsLines -Path $GitRoot) -PrincipalName $authUsers
$verdict = if ($finding.HasModify) {
    "CONFIRMED: $authUsers has Modify on $GitRoot ($(if ($finding.Inherited) { 'inherited' } else { 'explicit' }); $(if ($finding.ToChildren) { 'inherits to every child' } else { 'this folder only' })). The run user is an Authenticated User, so without the deny it could write every repo."
} else {
    "NOT FOUND: $authUsers has no Modify on $GitRoot; the deny ACE is still applied as defence in depth."
}
Write-IsolationLine "  Finding: $verdict"
$drive = [IO.Path]::GetPathRoot($GitRoot)
if ($drive -and $finding.Inherited) {
    $driveEntries = @(ConvertFrom-IcaclsOutput -Lines @(Get-IcaclsLines -Path $drive) -Path $drive)
    $driveFinding = Get-InheritedModifyFinding -Entries $driveEntries -PrincipalName $authUsers
    if ($driveFinding.HasModify) {
        Write-IsolationLine "  Note: the grant comes from $drive itself (explicit there). Folders on $drive OUTSIDE $GitRoot stay writable by the run user; this script covers $GitRoot only (ADR-0024 D4 scope)."
    }
}
$subtree = @(Get-SubtreeAclFindings -Root $GitRoot -Depth $AuditDepth)
Write-IsolationLine ("  Subtree scan (depth {0}) for dirs the deny would not reach: {1} finding(s)" -f $AuditDepth, $subtree.Count)
$subtree | ForEach-Object { Write-IsolationLine ("    {0}: {1}{2}" -f $_.Path, $_.Finding, $(if ($_.Target) { " -> $($_.Target)" } else { '' })) }
$storeState = Get-PathAccessState -Path $defaults.SecretStoreDirectory
$storeNote = if (-not $storeState.Exists) { 'MISSING (run scripts/migrate-ledger-key.ps1 first)' }
elseif ($storeState.Protected -and @($storeState.Aces.Where({ $_.Sid -ne $hostIdentity.Sid })).Count -eq 0) { 'host-only, inheritance cut (Phase 2) - not modified here' }
else { 'NOT host-only: ACEs for other principals present - investigate (not modified here)' }
Write-IsolationLine "  Phase 2 store $($defaults.SecretStoreDirectory): $storeNote"
Write-IsolationLine ''

# ---------------------------------------------------------------- plan
$paths = @($GitRoot, $ScratchRoot, $RunCacheRoot, $runNuGetPackages) + $HostOnlyDir + $LegacyRunTree + $DenyReadFile
$scratchRunDirs = @()
$scratchEmpty = $false
if (Test-Path -LiteralPath $ScratchRoot -PathType Container) {
    $children = @(Get-ChildItem -LiteralPath $ScratchRoot -Force -Directory)
    $scratchEmpty = @(Get-ChildItem -LiteralPath $ScratchRoot -Force).Count -eq 0
    $scratchRunDirs = @($children | ForEach-Object { $_.FullName })
    $paths += $scratchRunDirs
}
$states = @{}
foreach ($p in $paths | Select-Object -Unique) { $states[$p] = Get-PathAccessState -Path $p }

$fullGit = [IO.Path]::GetFullPath($GitRoot).TrimEnd('\') + '\'
$options = @{
    RunUserSid          = $sid
    RunUserDisplay      = $display
    RunUserExists       = $account.Exists -or [bool]$RunUserSid
    HostSid             = $hostIdentity.Sid
    HostDisplay         = $hostIdentity.Name
    GitRoot             = $GitRoot
    ScratchRoot         = $ScratchRoot
    ScratchUnderGitRoot = ([IO.Path]::GetFullPath($ScratchRoot) + '\').StartsWith($fullGit, [StringComparison]::OrdinalIgnoreCase)
    ScratchRootEmpty    = $scratchEmpty
    ScratchRunDirs      = $scratchRunDirs
    HostOnlyDirs        = $HostOnlyDir
    LegacyDenyDirs      = $LegacyRunTree
    DenyReadFiles       = $DenyReadFile
    RunCacheRoot        = $RunCacheRoot
    RunNuGetPackages    = $runNuGetPackages
    Revert              = [bool]$Revert
}
$plan = @(New-FsBoundaryPlan -Options $options -States $states)
Write-IsolationPlan -Title $(if ($Revert) { 'Revert filesystem boundary' } else { 'Filesystem boundary (machine-wide, once)' }) -Plan $plan

if (-not $Revert) {
    $example = @(New-RunScratchGrantPlan -RunDir (Join-Path $ScratchRoot '<run-id>') -RunUserSid $sid -RunUserDisplay $display)
    Write-IsolationPlan -Title 'Per-run grant model (EXAMPLE only; applied per run by spike-check.ps1 / the launcher, not now)' -Plan $example
}

Invoke-IsolationPlan -Plan $plan -Executor { param($item) Invoke-AclPlanItem -Item $item } -Cmdlet $PSCmdlet

if (-not $WhatIfPreference) {
    $after = @{}
    foreach ($p in $paths | Select-Object -Unique) { $after[$p] = Get-PathAccessState -Path $p }
    $left = @(@(New-FsBoundaryPlan -Options $options -States $after).Where({ $_.Status -eq 'Change' -and $_.Kind -ne 'RemoveEmptyDirectory' }))
    Write-IsolationLine $(if ($left.Count -eq 0) { 'Converged: re-reading the ACLs finds nothing left to change.' } else { "NOT converged: $($left.Count) change(s) remain: $(($left | ForEach-Object { $_.Target }) -join '; ')" })
    Write-IsolationLine "icacls $GitRoot after:"
    Get-IcaclsLines -Path $GitRoot | ForEach-Object { Write-IsolationLine "  $_" }
}
if ($PassThru) { $plan }
