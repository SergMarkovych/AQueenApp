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
      - <GitRoot> (D:\Git): inherited deny-write for the run user only,
        (OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO). Read stays. The owner's access is unchanged.
        The Authenticated Users ACE is never modified. -Revert removes exactly this deny ACE.
      - The boundary is <GitRoot> only (owner decision 2026-10-28). The volume root (D:\) gets
        no ACE: the audit reports when Authenticated Users:Modify is explicit there, which
        leaves the rest of the volume (D:\tools, D:\Ollama, ...) writable by the run user.
        That is an accepted risk, recorded in ADR-0024.
      - Propagation is sampled (a few branches, 4 levels deep): a child missing the inherited
        deny after apply, or still carrying it after revert, is a Change, so an interrupted
        run never reports Converged.
      - Identity guard: BLOCKED unless the SID is a user SID (S-1-5-21-...), not you, not in
        Administrators, and the account's Description is the AQueen marker.
      - Host-only runs/ and memory/ under %LOCALAPPDATA%\AQueen: created with the host
        user only and inheritance cut, like the Phase 2 store. The one-time data move is a
        separate offline step (owner decision 3) and is NOT done here.
      - Interim: the live repo-relative <GitRoot>\AQueenApp\AQueenApp\runs and \memory get
        a full deny for the run user until the move.
      - The Comms dev config (admin key): a files-only deny (OI)(IO)(NP) on its folder, so a
        file replaced on save inherits it. It covers every file directly in that folder.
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
    [ValidateScript({ $_ -match '^[A-Za-z]:\\(?!\\)[^:*?"<>|]+$' -and $_ -notmatch '(^|[\\/])\.\.([\\/]|$)' }, ErrorMessage = "-GitRoot '{0}' must be an absolute path on a local drive, like D:\Git. UNC (\\server\share), device paths (\\?\, \\.\), relative paths, volume roots (D:\) and '..' segments are rejected.")]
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
Assert-IsolationLocalRoot -Path $GitRoot -Cmdlet $PSCmdlet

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
$guardSid = if ($RunUserSid) { $RunUserSid } elseif ($account.Exists) { $account.Sid } else { $null }
$violations = @(Get-RunIdentityViolations -Name $RunUserName -Sid $guardSid -AccountExists $account.Exists -Description $account.Description `
        -CurrentUserSid $hostIdentity.Sid -CurrentUserName $hostIdentity.Name -AdministratorSids (Get-AdministratorSids) -ExpectedDescription $script:AqIsolation.RunUserDescription)
if ($RunUserSid -and $account.Exists -and $RunUserSid -ne $account.Sid) {
    $violations += "-RunUserSid $RunUserSid differs from the SID of '$RunUserName' ($($account.Sid))"
}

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
        Write-IsolationLine "  Finding (accepted risk): the grant is EXPLICIT on $drive, so every folder on the volume outside $GitRoot (tools, model dirs) is writable by the run user. Owner decision 2026-10-28: boundary is $GitRoot only; this script puts no ACE on $drive and never modifies the Authenticated Users ACE."
    }
}
$subtree = @(Get-SubtreeAclFindings -Root $GitRoot -Depth $AuditDepth)
Write-IsolationLine ("  Subtree scan for dirs a deny would not reach: {0} under {1} (depth {2})" -f $subtree.Count, $GitRoot, $AuditDepth)
@($subtree) | ForEach-Object { Write-IsolationLine ("    {0}: {1}{2}" -f $_.Path, $_.Finding, $(if ($_.Target) { " -> $($_.Target)" } else { '' })) }
$storeState = Get-PathAccessState -Path $defaults.SecretStoreDirectory
$storeNote = if (-not $storeState.Exists) { 'MISSING (run scripts/migrate-ledger-key.ps1 first)' }
elseif ($storeState.Protected -and @($storeState.Aces.Where({ $_.Sid -ne $hostIdentity.Sid })).Count -eq 0) { 'host-only, inheritance cut (Phase 2) - not modified here' }
else { 'NOT host-only: ACEs for other principals present - investigate (not modified here)' }
Write-IsolationLine "  Phase 2 store $($defaults.SecretStoreDirectory): $storeNote"
Write-IsolationLine ''

# ---------------------------------------------------------------- plan
$secretDirs = @($DenyReadFile | ForEach-Object { [IO.Path]::GetDirectoryName($_) })
$paths = @($GitRoot, $ScratchRoot, $RunCacheRoot, $runNuGetPackages) + $HostOnlyDir + $LegacyRunTree + $DenyReadFile + $secretDirs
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

function Get-PropagationSamples {
    $result = @{}
    if ($sid -notmatch $script:AqIsolation.UserSidPattern) { return $result }
    $mask = $script:AqRightSets.DenyWrite.Mask
    $result[$GitRoot] = @(Get-InheritedDenySamples -Root $GitRoot -Sid $sid -Mask $mask)
    $result
}
$samples = Get-PropagationSamples
if ($samples.Count -eq 0) { Write-IsolationLine "Propagation sampling skipped: no resolvable run-user SID yet (it runs on apply/revert and in the convergence check)." }
else { Write-IsolationLine ("Propagation sampling: {0} sample(s) under {1}" -f @($samples[$GitRoot]).Count, $GitRoot) }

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
    IdentityViolations  = $violations
    PropagationSamples  = $samples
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
    $options.PropagationSamples = Get-PropagationSamples
    $left = @(@(New-FsBoundaryPlan -Options $options -States $after).Where({ $_.Status -eq 'Change' -and $_.Kind -ne 'RemoveEmptyDirectory' }))
    Write-IsolationLine $(if ($left.Count -eq 0) { 'Converged: re-reading the ACLs finds nothing left to change.' } else { "NOT converged: $($left.Count) change(s) remain: $(($left | ForEach-Object { $_.Target }) -join '; ')" })
    Write-IsolationLine "icacls $GitRoot after:"
    Get-IcaclsLines -Path $GitRoot | ForEach-Object { Write-IsolationLine "  $_" }
}
if ($PassThru) { $plan }
