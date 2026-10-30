#Requires -Version 7.0
<#
.SYNOPSIS
    Self-checking tests for the AB#845 Phase 3 spike scripts (ADR-0024). No Pester
    dependency, matching tools/bench/*.Tests.ps1: exits non-zero on any mismatch.

.DESCRIPTION
    Covers the pure planning and parsing logic in IsolationCommon.ps1: icacls parsing and the
    Authenticated Users finding, ACE/ACL planning and idempotency, the run-user plan, the
    filesystem plan, the IMDS rule plan, the run-user environment and command lines, and the
    spike verdicts. System wrappers (Invoke-Icacls) are replaced by in-memory fakes, and the
    planners are fed synthetic state, so nothing here reads or changes the machine's ACLs,
    accounts or firewall. The only real calls are in-memory DPAPI protect/unprotect and a
    parse-only check of spike-probe.ps1 under Windows PowerShell 5.1.
#>
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'IsolationCommon.ps1')

$failures = 0
function Assert-Equal {
    param($Expected, $Actual, [string] $Name)
    if ($Expected -eq $Actual) {
        Write-Host ("  PASS  {0}" -f $Name) -ForegroundColor Green
    } else {
        Write-Host ("  FAIL  {0}: expected '{1}', got '{2}'" -f $Name, $Expected, $Actual) -ForegroundColor Red
        $script:failures++
    }
}
function Assert-True { param([bool]$Condition, [string]$Name) Assert-Equal $true $Condition $Name }
function Assert-Throws {
    param([scriptblock]$Action, [string]$Name)
    $threw = $false
    try { & $Action | Out-Null } catch { $threw = $true }
    Assert-Equal $true $threw $Name
}

$runSid = 'S-1-5-21-1-2-3-1010'
$hostSid = 'S-1-5-21-1-2-3-1002'
function New-State {
    param([string]$Path, [bool]$Exists = $true, [object[]]$Aces = @(), [bool]$Protected = $false, [bool]$IsDirectory = $true, [bool]$IsReparsePoint = $false)
    [pscustomobject]@{ Path = $Path; Exists = $Exists; IsDirectory = $IsDirectory; IsReparsePoint = $IsReparsePoint; Protected = $Protected; Owner = $null; Aces = @($Aces); Readable = $true }
}
function New-Ace {
    param([string]$Sid, [string]$Type = 'Allow', [int]$Mask, [string]$Inherit = 'Container', [bool]$IsInherited = $false)
    [pscustomobject]@{ Sid = $Sid; Type = $Type; Mask = $Mask; Inherit = $Inherit; Propagation = 'None'; IsInherited = $IsInherited }
}

Write-Host 'icacls parsing'
$gitIcacls = @(
    'D:\Git BUILTIN\Administrators:(I)(F)',
    '       BUILTIN\Administrators:(I)(OI)(CI)(IO)(F)',
    '       NT AUTHORITY\SYSTEM:(I)(F)',
    '       NT AUTHORITY\SYSTEM:(I)(OI)(CI)(IO)(F)',
    '       NT AUTHORITY\Authenticated Users:(I)(M)',
    '       NT AUTHORITY\Authenticated Users:(I)(OI)(CI)(IO)(M)',
    '       BUILTIN\Users:(I)(RX)',
    '       BUILTIN\Users:(I)(OI)(CI)(IO)(GR,GE)',
    '',
    'Successfully processed 1 files; Failed processing 0 files')
$entries = @(ConvertFrom-IcaclsOutput -Lines $gitIcacls -Path 'D:\Git')
Assert-Equal 8 $entries.Count 'D:\Git icacls -> 8 entries, trailer and blank skipped'
Assert-Equal 'BUILTIN\Administrators' $entries[0].Identity 'first line: path prefix stripped'
Assert-Equal 'NT AUTHORITY\Authenticated Users' $entries[4].Identity 'identity with a space'
Assert-Equal 'GR,GE' ($entries[7].Rights -join ',') 'comma rights split'
Assert-True ($entries[5].InheritOnly) 'IO flag read'
$finding = Get-InheritedModifyFinding -Entries $entries -PrincipalName 'NT AUTHORITY\Authenticated Users'
Assert-True $finding.HasModify 'finding: Authenticated Users has Modify'
Assert-True $finding.Inherited 'finding: Modify is inherited'
Assert-True $finding.ToChildren 'finding: Modify inherits to children'
$driveEntries = @(ConvertFrom-IcaclsOutput -Path 'D:\' -Lines @('D:\ NT AUTHORITY\Authenticated Users:(M)', '    NT AUTHORITY\Authenticated Users:(OI)(CI)(IO)(M)'))
Assert-Equal $false (Get-InheritedModifyFinding -Entries $driveEntries -PrincipalName 'NT AUTHORITY\Authenticated Users').Inherited 'drive root grant is explicit'
$deny = @(ConvertFrom-IcaclsOutput -Path 'C:\x y' -Lines @('C:\x y MYSERVER\aqueen-run:(OI)(CI)(DENY)(WD,AD,WEA,WA,D,DC,WDAC,WO)'))
Assert-Equal 'Deny' $deny[0].Type 'DENY token -> Deny'
Assert-Equal 8 $deny[0].Rights.Count 'deny rights list'
Assert-Equal 'MYSERVER\aqueen-run' $deny[0].Identity 'path with a space stripped'
$none = Get-InheritedModifyFinding -Entries @(ConvertFrom-IcaclsOutput -Path 'C:\a' -Lines @('C:\a BUILTIN\Users:(RX)')) -PrincipalName 'NT AUTHORITY\Authenticated Users'
Assert-Equal $false $none.HasModify 'no Authenticated Users entry -> no finding'

Write-Host 'rights masks match .NET FileSystemRights'
$fsr = [System.Security.AccessControl.FileSystemRights]
Assert-Equal ([int]($fsr::WriteData -bor $fsr::AppendData -bor $fsr::WriteExtendedAttributes -bor $fsr::WriteAttributes -bor $fsr::Delete -bor $fsr::DeleteSubdirectoriesAndFiles -bor $fsr::ChangePermissions -bor $fsr::TakeOwnership)) $script:AqRightSets.DenyWrite.Mask 'DenyWrite mask'
Assert-Equal 0 ($script:AqRightSets.DenyWrite.Mask -band [int]$fsr::Synchronize) 'DenyWrite does not deny SYNCHRONIZE (icacls W would)'
Assert-Equal 0 ($script:AqRightSets.DenyWrite.Mask -band [int]$fsr::ReadData) 'DenyWrite keeps read'
Assert-Equal ([int]($fsr::Modify -bor $fsr::Synchronize)) $script:AqRightSets.Modify.Mask 'Modify mask'
Assert-Equal 0 ($script:AqRightSets.Modify.Mask -band [int]$fsr::DeleteSubdirectoriesAndFiles) 'Modify has no DC, so .git cannot be deleted through the parent'
Assert-Equal ([int]($fsr::ReadAndExecute -bor $fsr::Synchronize)) $script:AqRightSets.ReadExecute.Mask 'ReadExecute mask'
Assert-Equal ([int]$fsr::FullControl) $script:AqRightSets.FullControl.Mask 'FullControl mask'

Write-Host 'ACE formatting and presence'
$denySpec = New-AceSpec -Sid $runSid -Display 'MYSERVER\aqueen-run' -Type Deny -RightSet DenyWrite
Assert-Equal "*$($runSid):(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)" (Format-IcaclsAce $denySpec) 'deny ACE token uses *SID'
$placeholder = New-AceSpec -Sid '<SID of aqueen-run>' -Display 'aqueen-run' -Type Deny -RightSet DenyWrite
Assert-Equal 'aqueen-run:(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)' (Format-IcaclsAce $placeholder) 'unresolved SID falls back to the name'
Assert-Equal 'icacls "D:\Git" /deny "x:(F)"' (Format-IcaclsCommand @('D:\Git', '/deny', 'x:(F)')) 'icacls command rendering'
$fileSpec = New-AceSpec -Sid $runSid -Display 'r' -Type Deny -RightSet FullControl -Inherit None
Assert-Equal "*$($runSid):(F)" (Format-IcaclsAce $fileSpec) 'file ACE has no inheritance flags'

Assert-True (Test-AcePresent -Spec $denySpec -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156))) 'explicit matching ACE is present'
Assert-True (Test-AcePresent -Spec $denySpec -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x001F01FF))) 'superset mask counts as present'
Assert-Equal $false (Test-AcePresent -Spec $denySpec -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156 -IsInherited $true))) 'inherited ACE does not count'
Assert-Equal $false (Test-AcePresent -Spec $denySpec -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x00000116))) 'partial mask does not count'
Assert-Equal $false (Test-AcePresent -Spec $denySpec -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156 -Inherit 'None'))) 'this-folder-only ACE does not count'
Assert-Equal $false (Test-AcePresent -Spec $denySpec -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Allow' 0x000D0156))) 'allow is not deny'
Assert-Equal $false (Test-AcePresent -Spec $denySpec -State (New-State 'D:\Git' -Exists $false)) 'missing path -> not present'

$add = New-AceAddItem -Path 'D:\Git' -Spec $denySpec -State (New-State 'D:\Git')
Assert-Equal 'Change' $add.Status 'add item: change when absent'
Assert-Equal "icacls `"D:\Git`" /deny `"*$($runSid):(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)`"" $add.Commands[0] 'add item prints the exact icacls command'
Assert-Equal 'Present' (New-AceAddItem -Path 'D:\Git' -Spec $denySpec -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156))).Status 'add item: present is idempotent'

Write-Host 'protect (host-only) ACL'
$hostSpec = New-AceSpec -Sid $hostSid -Display 'MYSERVER\sergm' -Type Allow -RightSet FullControl
$p1 = New-ProtectItem -Path 'C:\h\runs' -Specs @($hostSpec) -State (New-State 'C:\h\runs' -Exists $false)
Assert-Equal 'Change' $p1.Status 'protect: missing dir -> change'
Assert-Equal 2 $p1.Data.IcaclsCalls.Count 'protect: grant then inheritance cut'
Assert-Equal '/grant:r' $p1.Data.IcaclsCalls[0][1] 'protect: grant first (no lock-out window)'
Assert-Equal '/inheritance:r' $p1.Data.IcaclsCalls[-1][1] 'protect: inheritance removed last'
$converged = New-State 'C:\h\runs' -Protected $true -Aces @(New-Ace $hostSid 'Allow' 0x001F01FF)
Assert-Equal 'Present' (New-ProtectItem -Path 'C:\h\runs' -Specs @($hostSpec) -State $converged).Status 'protect: converged -> present'
$extra = New-State 'C:\h\runs' -Protected $true -Aces @((New-Ace $hostSid 'Allow' 0x001F01FF), (New-Ace 'S-1-5-11' 'Allow' 0x001301BF))
$p2 = New-ProtectItem -Path 'C:\h\runs' -Specs @($hostSpec) -State $extra
Assert-Equal 'Change' $p2.Status 'protect: extra explicit ACE -> change'
Assert-Equal '*S-1-5-11' $p2.Data.IcaclsCalls[1][2] 'protect: extra explicit ACE removed'
$inheritedOnly = New-State 'C:\h\runs' -Protected $false -Aces @(New-Ace $hostSid 'Allow' 0x001F01FF)
Assert-Equal 'Change' (New-ProtectItem -Path 'C:\h\runs' -Specs @($hostSpec) -State $inheritedOnly).Status 'protect: not protected -> change'

Write-Host 'remove ACEs'
$rm = New-AceRemoveItem -Path 'D:\Git' -Sid $runSid -Display 'r' -State (New-State 'D:\Git' -Aces @((New-Ace $runSid 'Deny' 0x000D0156), (New-Ace $runSid 'Allow' 0x001200A9)))
Assert-Equal 2 $rm.Data.IcaclsCalls.Count 'remove: grants and denies'
Assert-Equal '/remove:g' $rm.Data.IcaclsCalls[0][1] 'remove: grants'
Assert-Equal '/remove:d' $rm.Data.IcaclsCalls[1][1] 'remove: denies'
Assert-Equal 'Present' (New-AceRemoveItem -Path 'D:\Git' -Sid $runSid -Display 'r' -State (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156 -IsInherited $true))).Status 'remove: inherited ACEs are not ours to remove'

Write-Host 'directory items'
Assert-Equal 'Blocked' (New-DirectoryItem -Path 'D:\Git\x' -State (New-State 'D:\Git\x' -IsReparsePoint $true)).Status 'reparse point refused'
Assert-Equal 'Blocked' (New-DirectoryItem -Path 'D:\Git\x' -State (New-State 'D:\Git\x' -IsDirectory $false)).Status 'file in the way refused'
Assert-Equal 'Change' (New-DirectoryItem -Path 'D:\Git\x' -State (New-State 'D:\Git\x' -Exists $false)).Status 'missing dir -> create'

Write-Host 'filesystem boundary plan'
$fsOptions = @{
    RunUserSid = $runSid; RunUserDisplay = 'MYSERVER\aqueen-run'; RunUserExists = $true; HostSid = $hostSid; HostDisplay = 'MYSERVER\sergm'
    GitRoot = 'D:\Git'; ScratchRoot = 'D:\Git\_aqueen-run-scratch'; ScratchUnderGitRoot = $true; ScratchRootEmpty = $true; ScratchRunDirs = @()
    HostOnlyDirs = @('C:\h\runs', 'C:\h\memory'); LegacyDenyDirs = @('D:\Git\AQueenApp\AQueenApp\runs', 'D:\Git\AQueenApp\AQueenApp\memory')
    DenyReadFiles = @('D:\Git\Comms\CommsApp\appsettings.Development.json'); RunCacheRoot = 'C:\ProgramData\AQueen'; RunNuGetPackages = 'C:\ProgramData\AQueen\nuget-packages'; Revert = $false
}
$fsStates = @{
    'D:\Git'                                            = New-State 'D:\Git' -Aces @(New-Ace 'S-1-5-11' 'Allow' 0x001301BF -IsInherited $true)
    'D:\Git\AQueenApp\AQueenApp\runs'                   = New-State 'D:\Git\AQueenApp\AQueenApp\runs'
    'D:\Git\Comms\CommsApp\appsettings.Development.json' = New-State 'x' -IsDirectory $false
}
$fsPlan = @(New-FsBoundaryPlan -Options $fsOptions -States $fsStates)
$gitItem = @($fsPlan.Where({ $_.Kind -eq 'AddAce' -and $_.Target -eq 'D:\Git' }))
Assert-Equal 1 $gitItem.Count 'fs plan: one D:\Git ACE item'
Assert-True ($gitItem[0].Commands[0] -like '*/deny*(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)*') 'fs plan: D:\Git gets the inherited deny-write'
Assert-Equal 0 @($fsPlan.Where({ $_.Target -eq 'D:\Git\AQueenApp\AQueenApp\memory' })).Count 'fs plan: absent legacy dir skipped'
Assert-Equal 1 @($fsPlan.Where({ $_.Target -eq 'D:\Git\AQueenApp\AQueenApp\runs' -and $_.Commands[0] -like '*/deny*(OI)(CI)(F)*' })).Count 'fs plan: live runs/ fully denied (interim)'
Assert-Equal 1 @($fsPlan.Where({ $_.Target -eq 'D:\Git\Comms\CommsApp' -and $_.Commands[0] -like "*$($runSid):(OI)(IO)(NP)(F)*" })).Count 'fs plan: Comms secret denied on its folder, files only (replaces the file-level ACE)'
$cacheItem = @($fsPlan.Where({ $_.Kind -eq 'ProtectAcl' -and $_.Target -eq 'C:\ProgramData\AQueen' }))
Assert-True ($cacheItem[0].Commands[0] -like "*$($runSid):(OI)(CI)(RX)*") 'fs plan: run user read-only on the cache'
Assert-Equal 0 @($cacheItem[0].Commands.Where({ $_ -like "*$($runSid):*(M)*" -or $_ -like "*$($runSid):*(F)*" })).Count 'fs plan: run user never gets write on the cache'
Assert-Equal 2 @($fsPlan.Where({ $_.Kind -eq 'ProtectAcl' -and $_.Target -like 'C:\h\*' })).Count 'fs plan: runs/ and memory/ host-only'
Assert-Equal 0 @($fsPlan.Where({ $_.Status -eq 'Blocked' })).Count 'fs plan: not blocked when the user exists'
$missingUser = $fsOptions.Clone(); $missingUser.RunUserExists = $false
Assert-Equal 1 @(@(New-FsBoundaryPlan -Options $missingUser -States $fsStates).Where({ $_.Status -eq 'Blocked' })).Count 'fs plan: blocked without the run user'
$converge = @{} + $fsStates
$converge['D:\Git'] = New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156)
Assert-Equal 'Present' @(@(New-FsBoundaryPlan -Options $fsOptions -States $converge).Where({ $_.Target -eq 'D:\Git' }))[0].Status 'fs plan: idempotent on D:\Git'

$revertOptions = $fsOptions.Clone(); $revertOptions.Revert = $true; $revertOptions.ScratchRunDirs = @('D:\Git\_aqueen-run-scratch\spike-1')
$revertStates = @{
    'D:\Git'                             = New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156)
    'D:\Git\_aqueen-run-scratch'         = New-State 'D:\Git\_aqueen-run-scratch'
    'D:\Git\_aqueen-run-scratch\spike-1' = New-State 'D:\Git\_aqueen-run-scratch\spike-1' -Aces @(New-Ace $runSid 'Allow' 0x001301BF)
}
$revertPlan = @(New-FsBoundaryPlan -Options $revertOptions -States $revertStates)
Assert-Equal '/remove:d' @($revertPlan.Where({ $_.Target -eq 'D:\Git' }))[0].Data.IcaclsCalls[0][1] 'revert: D:\Git deny removed'
Assert-Equal 'Change' @($revertPlan.Where({ $_.Target -eq 'D:\Git\_aqueen-run-scratch\spike-1' }))[0].Status 'revert: leftover per-run grant removed'
Assert-Equal 0 @($revertPlan.Where({ $_.Kind -in 'AddAce', 'ProtectAcl' })).Count 'revert: adds nothing'

Write-Host 'per-run grant model'
$grant = @(New-RunScratchGrantPlan -RunDir 'D:\Git\_aqueen-run-scratch\spike-1' -RunUserSid $runSid -RunUserDisplay 'r')
Assert-Equal 4 $grant.Count 'grant: dir, allow, .git, deny'
Assert-True ($grant[1].Commands[0] -like "*/grant*$($runSid):(OI)(CI)(M)*") 'grant: explicit Modify on the run dir'
Assert-Equal 'D:\Git\_aqueen-run-scratch\spike-1\.git' $grant[3].Target 'grant: deny targets .git'
Assert-True ($grant[3].Commands[0] -like "*/deny*$($runSid):(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)*") 'grant: .git read-only'

Write-Host 'run-user plan'
function New-UserState {
    param([bool]$Exists = $true, [string[]]$Users = @($runSid), [hashtable]$Privileged = @{}, $Hidden = 0, $Rights = @('SeDenyRemoteInteractiveLogonRight', 'SeDenyBatchLogonRight', 'SeDenyNetworkLogonRight', 'SeDenyServiceLogonRight'),
        [bool]$StoreExists = $true, [bool]$SecretPresent = $true, $CredentialValid = $true, [bool]$Enabled = $true, [bool]$NeverExpires = $true, [bool]$MayChange = $false)
    $priv = @{}
    foreach ($g in $script:AqIsolation.PrivilegedGroupSids) { $priv[$g] = if ($Privileged.ContainsKey($g)) { $Privileged[$g] } else { @() } }
    [pscustomobject]@{
        Account             = [pscustomobject]@{ Exists = $Exists; Name = 'aqueen-run'; Sid = $(if ($Exists) { $runSid } else { $null }); Enabled = $Enabled; PasswordNeverExpires = $NeverExpires; UserMayChangePassword = $MayChange; AccountExpires = $null }
        UsersGroupMembers   = $(if ($Exists) { $Users } else { @() })
        PrivilegedMembers   = $priv
        HiddenValue         = $Hidden
        Rights              = $Rights
        StoreDirectory      = 'C:\h\secrets'
        StoreExists         = $StoreExists
        SecretPath          = 'C:\h\secrets\AQUEEN_RUN_USER_PASSWORD.dpapi'
        SecretPresent       = $SecretPresent
        CredentialValid     = $CredentialValid
        ProfilePath         = $(if ($Exists) { 'C:\Users\aqueen-run' } else { $null })
        FirewallRulePresent = $false
    }
}
$planArgs = @{ Name = 'aqueen-run'; Description = 'd' }
$fresh = @(New-RunUserPlan -State (New-UserState -Exists $false -Hidden $null -Rights @() -SecretPresent $false -CredentialValid $null) @planArgs)
Assert-Equal 'Change' @($fresh.Where({ $_.Kind -eq 'CreateUser' }))[0].Status 'user plan: create when missing'
Assert-Equal 4 @($fresh.Where({ $_.Kind -eq 'GrantRight' -and $_.Status -eq 'Change' })).Count 'user plan: four deny-logon rights'
Assert-Equal 'Change' @($fresh.Where({ $_.Kind -eq 'HideFromLogon' }))[0].Status 'user plan: hide from sign-in'
Assert-Equal 'Change' @($fresh.Where({ $_.Kind -eq 'AddToGroup' }))[0].Status 'user plan: add to Users'
Assert-Equal 0 @($fresh.Where({ $_.Kind -eq 'ResetPassword' })).Count 'user plan: no reset for a new user'
$createText = @($fresh.Where({ $_.Kind -eq 'CreateUser' }))[0].Commands -join ' '
Assert-True ($createText.Contains('-Password <random>')) 'user plan: only a password placeholder is rendered'
Assert-Equal 0 @(@(New-RunUserPlan -State (New-UserState) @planArgs).Where({ $_.Status -eq 'Change' })).Count 'user plan: converged -> no change (idempotent)'
$admin = @(New-RunUserPlan -State (New-UserState -Privileged @{ 'S-1-5-32-544' = @($runSid) }) @planArgs)
Assert-Equal 1 @($admin.Where({ $_.Kind -eq 'RemoveFromGroup' -and $_.Data.GroupSid -eq 'S-1-5-32-544' })).Count 'user plan: removed from Administrators'
Assert-Equal 'Blocked' @(@(New-RunUserPlan -State (New-UserState -StoreExists $false) @planArgs).Where({ $_.Kind -eq 'Prerequisite' }))[0].Status 'user plan: blocked without the Phase 2 store'
Assert-Equal 'Change' @(@(New-RunUserPlan -State (New-UserState -SecretPresent $false -CredentialValid $null) @planArgs).Where({ $_.Kind -eq 'ResetPassword' }))[0].Status 'user plan: reset when the store lost the password'
Assert-Equal 'Change' @(@(New-RunUserPlan -State (New-UserState -CredentialValid $false) @planArgs).Where({ $_.Kind -eq 'ResetPassword' }))[0].Status 'user plan: reset when the stored password does not log on'
Assert-Equal 1 @(@(New-RunUserPlan -State (New-UserState -CredentialValid $null) @planArgs).Where({ $_.Kind -eq 'Note' -and $_.Description -like '*not test-logged-on*' })).Count 'user plan: -WhatIf does not test-logon'
Assert-Equal 'Change' @(@(New-RunUserPlan -State (New-UserState -MayChange $true) @planArgs).Where({ $_.Kind -eq 'SetAccountFlags' }))[0].Status 'user plan: fix account flags'
Assert-Equal 4 @(@(New-RunUserPlan -State (New-UserState -Rights $null) @planArgs).Where({ $_.Kind -eq 'GrantRight' -and $_.Status -eq 'Change' })).Count 'user plan: unreadable rights -> ensure all'
Assert-Equal 1 @(@(New-RunUserPlan -State (New-UserState -Rights (@('SeDenyInteractiveLogonRight') + $script:AqIsolation.DenyLogonRights)) @planArgs).Where({ $_.Kind -eq 'RevokeRight' })).Count 'user plan: deny-interactive removed (CreateProcessWithLogonW needs it)'
$un = @(New-RunUserPlan -State (New-UserState) @planArgs -Uninstall)
Assert-Equal 'RevokeAllRights,RemoveProfile,RemoveUser,UnhideFromLogon,RemoveStoredPassword' (($un | ForEach-Object { $_.Kind }) -join ',') 'uninstall: order (rights before the SID disappears)'
Assert-Equal 0 @(@(New-RunUserPlan -State (New-UserState -Exists $false -Hidden $null -SecretPresent $false) @planArgs -Uninstall).Where({ $_.Status -eq 'Change' })).Count 'uninstall: idempotent when already gone'

Write-Host 'IMDS rule plan'
$acct = [pscustomobject]@{ Exists = $true; Name = 'aqueen-run'; Sid = $runSid }
$noRule = [pscustomobject]@{ Exists = $false; RemoteAddress = @(); LocalUser = $null; Direction = $null; Action = $null; Enabled = $false }
Assert-Equal "D:(A;;CC;;;$runSid)" (New-ImdsRuleSddl -Sid $runSid) 'SDDL for the run user'
Assert-Throws { New-ImdsRuleSddl -Sid 'aqueen-run' } 'SDDL rejects a non-SID'
$create = @(New-ImdsRulePlan -Account $acct -Rule $noRule -RuleName 'R' -RemoteAddress @('169.254.169.254'))
Assert-Equal 'CreateRule' $create[0].Kind 'imds: create when missing'
Assert-True ($create[0].Commands[0] -like "*-Direction Outbound -Action Block -RemoteAddress '169.254.169.254' -LocalUser 'D:(A;;CC;;;$runSid)'*") 'imds: outbound block scoped to the SID'
$same = [pscustomobject]@{ Exists = $true; RemoteAddress = @('169.254.169.254'); LocalUser = "D:(A;;CC;;;$runSid)"; Direction = 'Outbound'; Action = 'Block'; Enabled = $true }
Assert-Equal 'Present' @(New-ImdsRulePlan -Account $acct -Rule $same -RuleName 'R' -RemoteAddress @('169.254.169.254'))[0].Status 'imds: idempotent'
$other = [pscustomobject]@{ Exists = $true; RemoteAddress = @('10.0.0.1'); LocalUser = "D:(A;;CC;;;$runSid)"; Direction = 'Outbound'; Action = 'Block'; Enabled = $true }
Assert-Equal 'ReplaceRule' @(New-ImdsRulePlan -Account $acct -Rule $other -RuleName 'R' -RemoteAddress @('169.254.169.254'))[0].Kind 'imds: replace on drift'
Assert-Equal 'Change' @(New-ImdsRulePlan -Account $acct -Rule $same -RuleName 'R' -RemoteAddress @('x') -Revert)[0].Status 'imds: revert removes'
Assert-Equal 'Present' @(New-ImdsRulePlan -Account $acct -Rule $noRule -RuleName 'R' -RemoteAddress @('x') -Revert)[0].Status 'imds: revert idempotent'
Assert-Equal 'Blocked' @(New-ImdsRulePlan -Account ([pscustomobject]@{ Exists = $false; Name = 'aqueen-run'; Sid = $null }) -Rule $noRule -RuleName 'R' -RemoteAddress @('x'))[0].Status 'imds: blocked without the run user'

Write-Host 'run-user environment and command lines'
$set = ConvertFrom-SetOutput -Lines @('USERPROFILE=C:\Users\aqueen-run', 'Path=C:\x', '=C:=C:\', '', 'A=b=c', 'noequals')
Assert-Equal 'C:\Users\aqueen-run' $set['USERPROFILE'] 'set parse: value'
Assert-Equal 'b=c' $set['A'] 'set parse: = inside value'
Assert-Equal 3 $set.Count 'set parse: drive-cwd, blank and malformed lines skipped'
$machine = @{ SystemRoot = 'C:\WINDOWS'; ComSpec = 'C:\WINDOWS\system32\cmd.exe'; AQUEEN_LEDGER_HMAC_KEY = 'leak'; ANTHROPIC_API_KEY = 'leak'; ProgramFiles = 'C:\Program Files' }
$profileEnv = [ordered]@{ USERPROFILE = 'C:\Users\aqueen-run'; APPDATA = 'C:\Users\aqueen-run\AppData\Roaming'; SECRET_FROM_PROFILE = 'x'; TEMP = 'C:\Users\aqueen-run\AppData\Local\Temp' }
$runEnv = New-RunUserEnvironment -ProfileEnvironment $profileEnv -MachineEnvironment $machine -RunDir 'D:\Git\_s\spike-1' -NuGetPackages 'C:\ProgramData\AQueen\nuget-packages' -DotnetDir 'C:\Program Files\dotnet'
Assert-Equal $false $runEnv.Contains('AQUEEN_LEDGER_HMAC_KEY') 'env: ledger key never copied'
Assert-Equal $false $runEnv.Contains('ANTHROPIC_API_KEY') 'env: model key never copied'
Assert-Equal $false $runEnv.Contains('SECRET_FROM_PROFILE') 'env: allowlist, not denylist'
Assert-Equal 'C:\Users\aqueen-run' $runEnv['USERPROFILE'] 'env: the run user''s own profile'
Assert-Equal 'D:\Git\_s\spike-1\.scratch\tmp' $runEnv['TEMP'] 'env: TEMP in the run dir'
Assert-Equal 'C:\ProgramData\AQueen\nuget-packages' $runEnv['NUGET_PACKAGES'] 'env: NUGET_PACKAGES = run cache'
Assert-Equal '1' $runEnv['MSBUILDDISABLENODEREUSE'] 'env: build servers off'
Assert-True ($runEnv['PATH'].StartsWith('C:\Program Files\dotnet;C:\WINDOWS\System32')) 'env: PATH is dotnet + system only'
$block = ConvertTo-EnvironmentBlock -Environment ([ordered]@{ b = '2'; A = '1' })
Assert-Equal "A=1`0b=2`0" $block 'env block: sorted, NUL-terminated'
Assert-Throws { ConvertTo-EnvironmentBlock -Environment @{ 'a=b' = 'x' } } 'env block: = in a name rejected'
Assert-Equal '"C:\Program Files\dotnet\dotnet.exe"' (ConvertTo-QuotedArgument 'C:\Program Files\dotnet\dotnet.exe') 'quote: spaces'
Assert-Equal 'build' (ConvertTo-QuotedArgument 'build') 'quote: plain token untouched'
Assert-Equal '"C:\a b\\"' (ConvertTo-QuotedArgument 'C:\a b\') 'quote: trailing backslash doubled'
Assert-Throws { ConvertTo-QuotedArgument 'a"b' } 'quote: embedded quote rejected'
$cmdLine = Format-CmdRedirectCommandLine -ComSpec 'C:\WINDOWS\system32\cmd.exe' -Executable 'C:\Program Files\dotnet\dotnet.exe' -ArgumentList @('build', 'D:\x\p.csproj') -LogPath 'D:\x\b.log'
Assert-Equal 'C:\WINDOWS\system32\cmd.exe /d /s /c ""C:\Program Files\dotnet\dotnet.exe" build D:\x\p.csproj > D:\x\b.log 2>&1"' $cmdLine 'cmd /s /c wrapping'

Write-Host 'fixture'
$fixture = Get-SpikeFixtureFiles
Assert-True ($fixture.Contains('Directory.Build.props') -and $fixture.Contains('Directory.Packages.props') -and $fixture.Contains('Directory.Build.targets')) 'fixture: parent MSBuild files are shadowed'
Assert-True ($fixture['nuget.config'] -like '*<clear />*') 'fixture: no inherited feed (no PAT needed)'
Assert-True ($fixture['Fixture.Tests\Fixture.Tests.csproj'] -like '*MSTest.TestFramework" Version="4.1.0"*') 'fixture: repo-pinned MSTest'
Assert-True ($fixture.Contains('.git\config')) 'fixture: .git stand-in'
Assert-True ((Get-SpikeFixtureFiles -ExtraPackage 'Humanizer.Core/2.14.1')['Fixture.Tests\Fixture.Tests.csproj'] -like '*Include="Humanizer.Core" Version="2.14.1"*') 'fixture: missing-package variant'

Write-Host 'spike verdicts'
function New-Launch { param([bool]$Started = $true, [bool]$Assigned = $true, [int]$Exit = 0, [int]$Len = 200, [long]$Logon = 50)
    [pscustomobject]@{ Started = $Started; Win32Error = 0; LogonMs = $Logon; AssignedToJob = $Assigned; AssignError = $(if ($Assigned) { 0 } else { 5 }); TimedOut = $false; ExitCode = $Exit; ElapsedMs = 1000; JobTotalProcesses = 3; JobActiveProcessesAtExit = 1; CommandLineLength = $Len } }
$goodProbe = [pscustomobject]@{ sid = $runSid; leftovers = @(); probes = @(
        [pscustomobject]@{ group = 'hkcu'; name = 'owner HKCU hive'; target = 'x'; expect = 'Denied'; observed = 'Denied' },
        [pscustomobject]@{ group = 'write'; name = 'own run dir'; target = 'x'; expect = 'Allowed'; observed = 'Allowed' },
        [pscustomobject]@{ group = 'network'; name = 'IMDS'; target = 'x'; expect = 'Denied'; observed = 'Unreachable' }) }
$goodLaunches = @{ ProfileEnv = (New-Launch -Logon 2500); Probe = (New-Launch); Build = (New-Launch); Test = (New-Launch); BuildMissingPackage = (New-Launch -Exit 1) }
$ctx = @{ RunUserSid = $runSid; OwnerProfile = 'C:\Users\sergm'; ProfileUserProfile = 'C:\Users\aqueen-run'; MissingPackageLog = 'error NU1101: Unable to find package Humanizer.Core'; RestoreBeforeFirstLaunch = $true; HostImds = 'Unreachable' }
$rows = @(Get-SpikeVerdicts -Launches $goodLaunches -Probe $goodProbe -Context $ctx)
Assert-Equal 0 @($rows.Where({ $_.Result -in 'FAIL', 'INCONCLUSIVE' })).Count 'verdicts: all good -> no FAIL'
Assert-Equal 'INFO' @($rows.Where({ $_.Group -eq 'network' }))[0].Result 'verdicts: IMDS unreachable off-Azure is INFO, not PASS'
Assert-Equal '2500 ms' @($rows.Where({ $_.Check -like '*first launch*' }))[0].Observed 'verdicts: first-logon latency reported'
$badJob = $goodLaunches.Clone(); $badJob.Build = New-Launch -Assigned $false
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $badJob -Probe $goodProbe -Context $ctx).Where({ $_.Check -like 'Build : logon child*' }))[0].Result 'verdicts: job assignment failure is a FAIL (broker fallback trigger)'
$leak = [pscustomobject]@{ sid = $runSid; leftovers = @(); probes = @([pscustomobject]@{ group = 'dpapi'; name = 'read'; target = 'x'; expect = 'Denied'; observed = 'Allowed' }) }
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $goodLaunches -Probe $leak -Context $ctx).Where({ $_.Group -eq 'dpapi' }))[0].Result 'verdicts: a readable store is a FAIL'
$nf = [pscustomobject]@{ sid = $runSid; leftovers = @(); probes = @([pscustomobject]@{ group = 'hkcu'; name = 'h'; target = 'x'; expect = 'Denied'; observed = 'NotFound' }) }
Assert-Equal 'INCONCLUSIVE' @(@(Get-SpikeVerdicts -Launches $goodLaunches -Probe $nf -Context $ctx).Where({ $_.Group -eq 'hkcu' }))[0].Result 'verdicts: NotFound is not a PASS'
$wrongId = [pscustomobject]@{ sid = $hostSid; leftovers = @(); probes = @() }
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $goodLaunches -Probe $wrongId -Context $ctx).Where({ $_.Check -eq 'probes ran as the run user' }))[0].Result 'verdicts: probes as the owner prove nothing'
$noNu = $ctx.Clone(); $noNu.MissingPackageLog = 'error CS0246'
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $goodLaunches -Probe $goodProbe -Context $noNu).Where({ $_.Check -like 'package added mid-run*' }))[0].Result 'verdicts: missing-package failure must be NU1101'
$online = $goodLaunches.Clone(); $online.BuildMissingPackage = New-Launch -Exit 0
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $online -Probe $goodProbe -Context $ctx).Where({ $_.Check -like 'package added mid-run*' }))[0].Result 'verdicts: a mid-run package that restores is a FAIL'
$desk = $goodLaunches.Clone(); $desk.Probe = New-Launch -Exit (-1073741502)
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $desk -Probe $goodProbe -Context $ctx).Where({ $_.Check -like 'desktop/window-station*' }))[0].Result 'verdicts: STATUS_DLL_INIT_FAILED flags the desktop ACL spike item'
Assert-Equal 'PASS' @($rows.Where({ $_.Check -like 'desktop/window-station*' }))[0].Result 'verdicts: desktop ACL ok when no child fails DLL init'
$long = $goodLaunches.Clone(); $long.Probe = New-Launch -Len 1100
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $long -Probe $goodProbe -Context $ctx).Where({ $_.Check -like 'longest command line*' }))[0].Result 'verdicts: 1024-char cap enforced'
Assert-Equal 'FAIL' @(@(Get-SpikeVerdicts -Launches $goodLaunches -Probe $null -Context $ctx).Where({ $_.Check -eq 'probe result file' }))[0].Result 'verdicts: missing probe output is a FAIL'
$table = @(Format-SpikeTable -Rows $rows)
Assert-True ($table[-1] -like 'Overall: PASS*') 'table: overall line'

Write-Host 'host secret format (Phase 2 compatible)'
Assert-Equal 'C:\s\AQUEEN_RUN_USER_PASSWORD.dpapi' (Get-HostSecretPath -StoreDirectory 'C:\s' -Name 'AQUEEN_RUN_USER_PASSWORD') 'secret path: <name>.dpapi'
Assert-Throws { Get-HostSecretPath -StoreDirectory 'C:\s' -Name '..\x' } 'secret path: traversal rejected'
Assert-Equal 'aqueen-host-secret-v1:AQUEEN_RUN_USER_PASSWORD' ([Text.Encoding]::UTF8.GetString((Get-HostSecretEntropy 'AQUEEN_RUN_USER_PASSWORD'))) 'entropy matches DpapiHostSecretStore'
$plain = [Text.Encoding]::UTF8.GetBytes('not-a-real-password')
$blob = Protect-HostSecretBytes -Plaintext $plain -Name 'AQUEEN_RUN_USER_PASSWORD'
Assert-Equal 'not-a-real-password' ([Text.Encoding]::UTF8.GetString((Unprotect-HostSecretBytes -Blob $blob -Name 'AQUEEN_RUN_USER_PASSWORD'))) 'DPAPI round trip (in memory)'
Assert-Throws { Unprotect-HostSecretBytes -Blob $blob -Name 'AQUEEN_LEDGER_HMAC_KEY' } 'blob renamed to another secret does not decrypt'
$pw = New-RunUserPassword
Assert-Equal 40 $pw.Length 'password: 40 chars'
Assert-True ((-join $pw) -cmatch '[A-Z]' -and (-join $pw) -cmatch '[a-z]' -and (-join $pw) -match '[0-9]' -and (-join $pw) -match '[^A-Za-z0-9]') 'password: all four classes'
Assert-True ((-join $pw) -ne (-join (New-RunUserPassword))) 'password: random'

Write-Host 'execution plumbing (system calls mocked)'
$script:icaclsCalls = [System.Collections.Generic.List[string]]::new()
$script:fakeOutput = @('processed file: x')
function Invoke-Icacls { param([string[]]$ArgumentList) $script:icaclsCalls.Add($ArgumentList -join ' '); [pscustomobject]@{ ExitCode = $script:fakeExit; Output = @($script:fakeOutput) } }
$script:fakeExit = 0
Invoke-AclPlanItem -Item $p1 6>$null
Assert-Equal 2 $script:icaclsCalls.Count 'executor: one icacls call per planned command'
Assert-Equal 'C:\h\runs /inheritance:r' $script:icaclsCalls[1] 'executor: exact arguments'
$script:fakeExit = 5
Assert-Throws { Invoke-AclPlanItem -Item $add 6>$null } 'executor: non-zero icacls exit throws'

function Test-PlanRunner {
    [CmdletBinding(SupportsShouldProcess)]
    param($Plan)
    $script:executed = [System.Collections.Generic.List[string]]::new()
    Invoke-IsolationPlan -Plan $Plan -Executor { param($i) $script:executed.Add($i.Target) } -Cmdlet $PSCmdlet
}
$mixed = @((New-PlanItem -Kind K -Target 'a' -Description 'd'), (New-PlanItem -Kind K -Target 'b' -Description 'd' -Status Present), (New-PlanItem -Kind K -Target 'c' -Description 'd' -Status Note))
Test-PlanRunner -Plan $mixed -WhatIf 6>$null
Assert-Equal 0 $script:executed.Count 'runner: -WhatIf executes nothing'
Test-PlanRunner -Plan $mixed -Confirm:$false
Assert-Equal 'a' ($script:executed -join ',') 'runner: only Change items execute'
$blockedPlan = @((New-PlanItem -Kind P -Target 'x' -Description 'missing' -Status Blocked), (New-PlanItem -Kind K -Target 'a' -Description 'd'))
Assert-Throws { Test-PlanRunner -Plan $blockedPlan -Confirm:$false } 'runner: blocked plan refuses to apply'
Assert-Equal 0 $script:executed.Count 'runner: blocked plan applied nothing'

function Get-SafeValue { param([scriptblock]$Block) try { & $Block } catch { $null } }
function Assert-Case {
    param([string]$Name, [scriptblock]$Condition)
    $ok = $false
    $detail = ''
    try { $ok = [bool](& $Condition) } catch { $detail = " (threw: $($_.Exception.Message))" }
    if ($ok) { Write-Host ("  PASS  {0}" -f $Name) -ForegroundColor Green }
    else { Write-Host ("  FAIL  {0}{1}" -f $Name, $detail) -ForegroundColor Red; $script:failures++ }
}

Write-Host 'review fixes: ACE-order model (explicit allow on the run dir beats the inherited deny)'
$tokenSids = @($runSid, 'S-1-5-11', 'S-1-1-0', 'S-1-5-32-545', 'S-1-5-4')
$driveRoot = @(
    @{ Sid = 'S-1-5-32-544'; Type = 'Allow'; Mask = 0x001F01FF; Flags = @('OI', 'CI') },
    @{ Sid = 'S-1-5-18'; Type = 'Allow'; Mask = 0x001F01FF; Flags = @('OI', 'CI') },
    @{ Sid = 'S-1-5-11'; Type = 'Allow'; Mask = 0x001301BF; Flags = @('OI', 'CI') },
    @{ Sid = 'S-1-5-32-545'; Type = 'Allow'; Mask = 0x001200A9; Flags = @('OI', 'CI') })
$writeData = 0x2
$readData = 0x1
Assert-Case 'model: accepted risk (owner decision 2026-10-28): outside D:\Git the run user can still write (D:\tools binaries)' {
    Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain @(@{ Explicit = $driveRoot; IsContainer = $true }, @{ Explicit = @(); IsContainer = $true }, @{ Explicit = @(); IsContainer = $false })) -Sids $tokenSids -Mask $writeData
}
$fsPlanV = @(New-FsBoundaryPlan -Options $fsOptions -States $fsStates)
Assert-Case 'fs plan: boundary is D:\Git only - no item targets the volume root' { @($fsPlanV.Where({ $_.Target -eq 'D:\' })).Count -eq 0 }
Assert-Case 'fs plan: no volume-root item for another GitRoot either (E:\src -> nothing on E:\)' {
    $e = $fsOptions.Clone(); $e.GitRoot = 'E:\src'; $e.LegacyDenyDirs = @(); $e.DenyReadFiles = @()
    $ep = @(New-FsBoundaryPlan -Options $e -States @{ 'E:\src' = (New-State 'E:\src') })
    @($ep.Where({ $_.Target -eq 'E:\' })).Count -eq 0 -and @($ep.Where({ $_.Kind -eq 'AddAce' -and $_.Target -eq 'E:\src' })).Count -eq 1
}
$gitSpec = Get-SafeValue { @($fsPlanV.Where({ $_.Kind -eq 'AddAce' -and $_.Target -eq 'D:\Git' }))[0].Data.Spec }
$runDirSpec = Get-SafeValue { @(New-RunScratchGrantPlan -RunDir 'D:\Git\_s\r' -RunUserSid $runSid -RunUserDisplay 'r')[1].Data.Spec }
$gitDirSpec = Get-SafeValue { @(New-RunScratchGrantPlan -RunDir 'D:\Git\_s\r' -RunUserSid $runSid -RunUserDisplay 'r')[3].Data.Spec }
$rootAces = $driveRoot
$chainTo = { param([object[]]$levels, [bool]$leafIsFile = $true) @(@{ Explicit = $rootAces; IsContainer = $true }) + $levels + @(@{ Explicit = @(); IsContainer = -not $leafIsFile }) }
Assert-Case 'model: D:\tools file still readable' { Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain (& $chainTo @(@{ Explicit = @(); IsContainer = $true }))) -Sids $tokenSids -Mask $readData }
$runDirChain = @(@{ Explicit = @(Get-SafeValue { ConvertTo-ModelAce $gitSpec }); IsContainer = $true }, @{ Explicit = @(); IsContainer = $true }, @{ Explicit = @(Get-SafeValue { ConvertTo-ModelAce $runDirSpec }); IsContainer = $true }, @{ Explicit = @(); IsContainer = $true })
Assert-Case 'model: file deep in a run dir is writable (explicit allow is nearer than the inherited D:\Git deny)' { Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain (& $chainTo $runDirChain)) -Sids $tokenSids -Mask $writeData }
Assert-Case 'model: the run dir itself accepts new files, the scratch root does not' {
    $runDirAces = Get-ModelEffectiveAces -Chain (@(@{ Explicit = $rootAces; IsContainer = $true }) + $runDirChain[0..2])
    $scratchAces = Get-ModelEffectiveAces -Chain (@(@{ Explicit = $rootAces; IsContainer = $true }) + $runDirChain[0..1])
    (Test-ModelAccess -Aces $runDirAces -Sids $tokenSids -Mask $writeData) -and -not (Test-ModelAccess -Aces $scratchAces -Sids $tokenSids -Mask $writeData)
}
Assert-Case 'model: run dir .git\config write denied (nearer deny wins)' { -not (Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain (& $chainTo ($runDirChain[0..2] + @(@{ Explicit = @(ConvertTo-ModelAce $gitDirSpec); IsContainer = $true })))) -Sids $tokenSids -Mask $writeData) }
Assert-Case 'model: sibling repo file write denied' { -not (Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain (& $chainTo @(@{ Explicit = @(ConvertTo-ModelAce $gitSpec); IsContainer = $true }, @{ Explicit = @(); IsContainer = $true }))) -Sids $tokenSids -Mask $writeData) }
Assert-Case 'model: the owner keeps Modify everywhere' { Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain (& $chainTo @(@{ Explicit = @(ConvertTo-ModelAce $gitSpec); IsContainer = $true }))) -Sids @($hostSid, 'S-1-5-11', 'S-1-1-0', 'S-1-5-32-545') -Mask 0x001301BF }

Write-Host 'review fixes: never touch Authenticated Users; revert leaves the volume root alone'
$revV = $fsOptions.Clone(); $revV.Revert = $true
$revStatesV = @{ 'D:\' = (New-State 'D:\' -Aces @((New-Ace $runSid 'Deny' 0x000D0156), (New-Ace $runSid 'Allow' 0x001200A9), (New-Ace 'S-1-5-11' 'Allow' 0x001301BF))); 'D:\Git' = (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156)) }
$revPlanV = @(Get-SafeValue { New-FsBoundaryPlan -Options $revV -States $revStatesV })
Assert-Case 'revert: no item targets the volume root, even with run-user ACEs on it' { $revPlanV.Count -gt 0 -and @($revPlanV.Where({ $_.Target -eq 'D:\' })).Count -eq 0 }
Assert-Case 'revert: GitRoot removes only the run-user deny (single /remove:d)' {
    $g = @($revPlanV.Where({ $_.Kind -eq 'RemoveAce' -and $_.Target -eq 'D:\Git' }))
    $g.Count -eq 1 -and $g[0].Data.IcaclsCalls.Count -eq 1 -and ($g[0].Data.IcaclsCalls[0] -join ' ') -eq "D:\Git /remove:d *$runSid"
}
Assert-Case 'apply + revert plans never reference Authenticated Users on the volume root or GitRoot' {
    $all = @($fsPlanV) + @($revPlanV)
    @($all.Where({ $_.Target -in 'D:\', 'D:\Git' -and (($_.Commands -join ' ') -match 'S-1-5-11|Authenticated Users') })).Count -eq 0
}

Write-Host 'review fixes: spike-check deny-write probes stay inside GitRoot'
Assert-Case 'spike: deny-write probe dirs are GitRoot, a deep AQueen path and scratch; no volume root, no D:\tools' {
    $d = @(Get-SpikeDenyWriteDirs -GitRoot 'D:\Git' -SiblingRepo 'D:\Git\AQueenApp' -ScratchRoot 'D:\Git\_s' -AQueenProjectDir 'D:\Git\AQueenApp\AQueenApp')
    ($d -notcontains 'D:\') -and ($d -notcontains 'D:\tools') -and ($d -notcontains 'D:\Ollama') -and ($d -contains 'D:\Git\AQueenApp\AQueenApp') -and ($d -contains 'D:\Git')
}

Write-Host 'review fixes: partial propagation is detected'
$script:fakeTree = @{
    'D:\Git'     = @('D:\Git\a', 'D:\Git\b', 'D:\Git\c')
    'D:\Git\a'   = @('D:\Git\a\x'); 'D:\Git\b' = @('D:\Git\b\y'); 'D:\Git\c' = @()
    'D:\Git\a\x' = @('D:\Git\a\x\deep'); 'D:\Git\b\y' = @(); 'D:\Git\a\x\deep' = @()
}
$script:fakeAces = @{}
$savedState = ${function:Get-PathAccessState}
$savedChildren = Get-SafeValue { ${function:Get-SampleChildDirectories} }
$savedFile = Get-SafeValue { ${function:Get-SampleChildFile} }
function Get-SampleChildDirectories { param([string]$Path) @($script:fakeTree[$Path]) }
function Get-SampleChildFile { param([string]$Path) "$Path\f.txt" }
function Get-PathAccessState { param([string]$Path) $a = if ($script:fakeAces.ContainsKey($Path)) { , @($script:fakeAces[$Path]) } else { , @(New-Ace $runSid 'Deny' 0x000D0156 -IsInherited $true) }; New-State $Path -Aces $a }
Assert-Case 'sampler: reaches depth 3 and samples files' {
    $s = @(Get-InheritedDenySamples -Root 'D:\Git' -Sid $runSid -Mask 0x000D0156)
    (@($s.Path) -contains 'D:\Git\a\x\deep') -and (@($s.Path) -contains 'D:\Git\a\x\deep\f.txt') -and @($s.Where({ -not $_.HasInheritedDeny })).Count -eq 0
}
$script:fakeAces['D:\Git\a\x\deep'] = @()
$gapSamples = @(Get-SafeValue { Get-InheritedDenySamples -Root 'D:\Git' -Sid $runSid -Mask 0x000D0156 })
Assert-Case 'sampler: flags a deep child without the inherited deny' { @(@($gapSamples.Where({ -not $_.HasInheritedDeny })).Path) -contains 'D:\Git\a\x\deep' }
Assert-Case 'sampler: honours the exclusion list' { @(@(Get-InheritedDenySamples -Root 'D:\Git' -Sid $runSid -Mask 0x000D0156 -Exclude @('D:\Git\a')).Path).Where({ $_ -like 'D:\Git\a*' }).Count -eq 0 }
${function:Get-PathAccessState} = $savedState
if ($savedChildren) { ${function:Get-SampleChildDirectories} = $savedChildren }
if ($savedFile) { ${function:Get-SampleChildFile} = $savedFile }
Assert-Case 'apply: root ACE present but a child missing it -> Change that re-issues the deny' {
    $i = New-PropagationItem -Path 'D:\Git' -Spec $gitSpec -RootState (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156)) -Samples $gapSamples
    $i.Status -eq 'Change' -and ($i.Commands -join ' ') -like '*/deny*(OI)(CI)(WD,AD,WEA,WA,D,DC,WDAC,WO)*'
}
Assert-Case 'apply: fully propagated -> Present' {
    (New-PropagationItem -Path 'D:\Git' -Spec $gitSpec -RootState (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156)) -Samples @([pscustomobject]@{ Path = 'x'; HasInheritedDeny = $true })).Status -eq 'Present'
}
Assert-Case 'revert: root ACE gone but a child still carries the inherited deny -> Change' {
    $i = New-PropagationItem -Path 'D:\Git' -Spec $gitSpec -RootState (New-State 'D:\Git') -Samples @([pscustomobject]@{ Path = 'D:\Git\a'; HasInheritedDeny = $true }) -Revert
    $i.Status -eq 'Change' -and @($i.Data.IcaclsCalls).Count -ge 1 -and (($i.Commands -join ' ') -notmatch 'S-1-5-11')
}
Assert-Case 'revert: no stale inherited deny -> Present' {
    (New-PropagationItem -Path 'D:\Git' -Spec $gitSpec -RootState (New-State 'D:\Git') -Samples @([pscustomobject]@{ Path = 'x'; HasInheritedDeny = $false }) -Revert).Status -eq 'Present'
}
Assert-Case 'fs plan: carries a propagation repair item for a sampled root' {
    $o = $fsOptions.Clone(); $o.PropagationSamples = @{ 'D:\Git' = $gapSamples }
    $st = @{} + $fsStates; $st['D:\Git'] = New-State 'D:\Git' -Aces @(New-Ace $runSid 'Deny' 0x000D0156)
    @(@(New-FsBoundaryPlan -Options $o -States $st).Where({ $_.Kind -eq 'RepairPropagation' -and $_.Target -eq 'D:\Git' -and $_.Status -eq 'Change' })).Count -eq 1
}

Write-Host 'review fixes: identity guard'
$guardBase = @{ CurrentUserSid = $hostSid; CurrentUserName = 'MYSERVER\sergm'; AdministratorSids = @('S-1-5-21-1-2-3-500', $hostSid); ExpectedDescription = (Get-SafeValue { $script:AqIsolation.RunUserDescription }) }
Assert-Case 'guard: -Name sergm (existing owner account) is blocked' { @(Get-RunIdentityViolations @guardBase -Name 'sergm' -Sid $hostSid -AccountExists $true -Description '').Count -gt 0 }
Assert-Case 'guard: -Name <current user> is blocked even before SID lookup' { @(Get-RunIdentityViolations @guardBase -Name 'SERGM' -Sid $null -AccountExists $false -Description $null).Count -gt 0 }
Assert-Case 'guard: -RunUserSid S-1-5-11 is blocked' { @(Get-RunIdentityViolations @guardBase -Name '' -Sid 'S-1-5-11' -AccountExists $false -Description $null).Count -gt 0 }
Assert-Case 'guard: an Administrators member SID is blocked' { @(Get-RunIdentityViolations @guardBase -Name 'Administrator' -Sid 'S-1-5-21-1-2-3-500' -AccountExists $true -Description (Get-SafeValue { $script:AqIsolation.RunUserDescription })).Count -gt 0 }
Assert-Case 'guard: existing account without the AQueen marker is blocked' { @(Get-RunIdentityViolations @guardBase -Name 'aqueen-run' -Sid $runSid -AccountExists $true -Description 'someone else').Count -gt 0 }
Assert-Case 'guard: the real run user passes' { @(Get-RunIdentityViolations @guardBase -Name 'aqueen-run' -Sid $runSid -AccountExists $true -Description (Get-SafeValue { $script:AqIsolation.RunUserDescription })).Count -eq 0 }
Assert-Case 'guard: a not-yet-created run user passes' { @(Get-RunIdentityViolations @guardBase -Name 'aqueen-run' -Sid $null -AccountExists $false -Description $null).Count -eq 0 }
Assert-Case 'guard: run-user plan Blocked on violation (apply and -Uninstall)' {
    $s = New-UserState; $s | Add-Member -NotePropertyName IdentityViolations -NotePropertyValue @('is the current user') -Force
    (@(@(New-RunUserPlan -State $s @planArgs).Where({ $_.Status -eq 'Blocked' })).Count -gt 0) -and (@(@(New-RunUserPlan -State $s @planArgs -Uninstall).Where({ $_.Status -eq 'Blocked' })).Count -gt 0)
}
Assert-Case 'guard: fs plan Blocked on violation (apply and -Revert)' {
    $o = $fsOptions.Clone(); $o.IdentityViolations = @('not S-1-5-21'); $r = $o.Clone(); $r.Revert = $true
    (@(@(New-FsBoundaryPlan -Options $o -States $fsStates).Where({ $_.Status -eq 'Blocked' })).Count -gt 0) -and (@(@(New-FsBoundaryPlan -Options $r -States $fsStates).Where({ $_.Status -eq 'Blocked' })).Count -gt 0)
}
Assert-Case 'guard: blocked uninstall applies nothing' {
    $s = New-UserState; $s | Add-Member -NotePropertyName IdentityViolations -NotePropertyValue @('x') -Force
    $threw = $false; try { Test-PlanRunner -Plan @(New-RunUserPlan -State $s @planArgs -Uninstall) -Confirm:$false } catch { $threw = $true }
    $threw -and $script:executed.Count -eq 0
}

Assert-Case 'guard: a blocked plan lists no changes at all (no RemoveUser shown for a foreign account)' {
    $s = New-UserState; $s | Add-Member -NotePropertyName IdentityViolations -NotePropertyValue @('x') -Force
    $o = $fsOptions.Clone(); $o.IdentityViolations = @('x')
    (@(@(New-RunUserPlan -State $s @planArgs -Uninstall).Where({ $_.Status -ne 'Blocked' })).Count -eq 0) -and
    (@(@(New-FsBoundaryPlan -Options $o -States $fsStates).Where({ $_.Status -ne 'Blocked' })).Count -eq 0) -and
    (@(@(New-ImdsRulePlan -Account $acct -Rule $noRule -RuleName 'R' -RemoteAddress @('x') -IdentityViolations @('x') -Revert).Where({ $_.Status -ne 'Blocked' })).Count -eq 0)
}

Write-Host 'review fixes: uninstall ordering'
Assert-Case 'uninstall: Blocked while GitRoot keeps an explicit ACE for the SID' {
    $s = New-UserState; $s | Add-Member -NotePropertyName ExplicitAcePaths -NotePropertyValue @('D:\Git') -Force
    @(@(New-RunUserPlan -State $s @planArgs -Uninstall).Where({ $_.Status -eq 'Blocked' -and $_.Description -like '*set-fs-boundary.ps1 -Revert*' })).Count -eq 1
}
Assert-Case 'uninstall: Blocked while the IMDS firewall rule exists' {
    $s = New-UserState; $s.FirewallRulePresent = $true
    @(@(New-RunUserPlan -State $s @planArgs -Uninstall).Where({ $_.Status -eq 'Blocked' -and $_.Description -like '*block-imds.ps1 -Revert*' })).Count -eq 1
}

Write-Host 'review fixes: Comms secret deny survives replace-on-save'
$commsItem = @($fsPlanV.Where({ $_.Kind -eq 'AddAce' -and $_.Target -eq 'D:\Git\Comms\CommsApp' }))
Assert-Case 'fs plan: deny moves to the parent dir as (OI)(IO)(NP), files only' { $commsItem.Count -eq 1 -and $commsItem[0].Commands[0] -like "*/deny*$($runSid):(OI)(IO)(NP)(F)*" }
Assert-Case 'fs plan: no explicit ACE on the secret file itself' { @($fsPlanV.Where({ $_.Target -like '*appsettings.Development.json' -and $_.Status -eq 'Change' })).Count -eq 0 }
$commsChain = @(@{ Explicit = $rootAces; IsContainer = $true }, @{ Explicit = @(Get-SafeValue { ConvertTo-ModelAce $gitSpec }); IsContainer = $true }, @{ Explicit = @(); IsContainer = $true }, @{ Explicit = @(Get-SafeValue { ConvertTo-ModelAce $commsItem[0].Data.Spec }); IsContainer = $true })
Assert-Case 'model: a replaced appsettings.Development.json (new file, no explicit ACE) still denies read' { -not (Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain ($commsChain + @(@{ Explicit = @(); IsContainer = $false }))) -Sids $tokenSids -Mask $readData) }
Assert-Case 'model: CommsApp dir itself stays listable (IO)' { Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain $commsChain) -Sids $tokenSids -Mask $readData }
Assert-Case 'model: files in CommsApp subfolders are not denied (NP)' { Test-ModelAccess -Aces (Get-ModelEffectiveAces -Chain ($commsChain + @(@{ Explicit = @(); IsContainer = $true }, @{ Explicit = @(); IsContainer = $false }))) -Sids $tokenSids -Mask $readData }
Assert-Case 'ACE state: an (OI)(IO)(NP) ACE read back from disk counts as present' {
    Test-AcePresent -Spec $commsItem[0].Data.Spec -State (New-State 'D:\Git\Comms\CommsApp' -Aces @([pscustomobject]@{ Sid = $runSid; Type = 'Deny'; Mask = 0x001F01FF; Inherit = 'FilesOnly'; Propagation = 'NoPropagateInherit, InheritOnly'; IsInherited = $false }))
}

Write-Host 'review fixes: job assignment and secret hygiene (static)'
$nativeText = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'IsolationNative.ps1') -Raw
Assert-Case 'native: failed AssignProcessToJobObject terminates the suspended process' { $nativeText -match '(?s)if \(!AssignProcessToJobObject\(job, process\.hProcess\)\)\s*\{[^}]*TerminateProcess\(process\.hProcess[^}]*return result;' }
Assert-Case 'native: ResumeThread only after a successful assignment' {
    $assigned = $nativeText.IndexOf('result.AssignedToJob = true;'); $resume = $nativeText.IndexOf('ResumeThread(process.hThread)')
    $assigned -gt 0 -and $resume -gt $assigned -and ([regex]::Matches($nativeText, 'ResumeThread\(process').Count -eq 1)
}
Assert-Case 'verdicts: a job-assignment failure reports the process was not resumed' {
    $l = $goodLaunches.Clone(); $l.Build = New-Launch -Assigned $false; $l.Build | Add-Member -NotePropertyName TerminatedUnassigned -NotePropertyValue $true -Force
    @(@(Get-SpikeVerdicts -Launches $l -Probe $goodProbe -Context $ctx).Where({ $_.Check -like 'Build : logon child*' -and $_.Result -eq 'FAIL' -and $_.Observed -like '*terminated before resume*' })).Count -eq 1
}
$nruText = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'new-run-user.ps1') -Raw
Assert-Case 'new-run-user: decrypted password bytes are cleared' { $nruText -match '\$(\w+) = Read-HostSecretFile' -and $nruText -match ('\[Array\]::Clear\(\$' + $Matches[1]) }

Write-Host 'review round 2: stranded RX grant from an interrupted revert repair'
$strandOpts = $fsOptions.Clone(); $strandOpts.Revert = $true
$strandStates = @{
    'D:\'    = (New-State 'D:\' -Aces @((New-Ace $runSid 'Allow' 0x001200A9), (New-Ace 'S-1-5-11' 'Allow' 0x001301BF)))
    'D:\Git' = (New-State 'D:\Git' -Aces @(New-Ace $runSid 'Allow' 0x001200A9))
}
$strandPlan = @(Get-SafeValue { New-FsBoundaryPlan -Options $strandOpts -States $strandStates })
$strandGit = @($strandPlan.Where({ $_.Kind -eq 'RemoveStrandedGrant' -and $_.Target -eq 'D:\Git' }))
Assert-Case 'revert: stranded-grant handling never targets the volume root (boundary is D:\Git only)' { $strandPlan.Count -gt 0 -and @($strandPlan.Where({ $_.Target -eq 'D:\' })).Count -eq 0 }
Assert-Case 'revert: explicit run-user Allow left on GitRoot -> /remove:g Change' { $strandGit.Count -eq 1 -and $strandGit[0].Status -eq 'Change' -and ($strandGit[0].Data.IcaclsCalls[0] -join ' ') -eq "D:\Git /remove:g *$runSid" }
Assert-Case 'revert: stranded-grant removal never names another principal' { @($strandGit).Where({ ($_.Commands -join ' ') -match 'S-1-5-11|Authenticated Users' }).Count -eq 0 }
Assert-Case 'revert: no explicit run-user Allow -> stranded-grant item Present (converges)' {
    $clean = @{ 'D:\Git' = (New-State 'D:\Git') }
    @(@(New-FsBoundaryPlan -Options $strandOpts -States $clean).Where({ $_.Kind -eq 'RemoveStrandedGrant' -and $_.Status -eq 'Change' })).Count -eq 0
}
Assert-Case 'revert: after the stranded grant is removed, uninstall is no longer held by it' {
    $after = New-State 'D:\Git'
    @(@($after.Aces).Where({ -not $_.IsInherited -and $_.Sid -eq $runSid })).Count -eq 0 -and $strandGit.Count -eq 1
}

Write-Host 'review round 2: sampler skips protected-DACL children'
$savedEntries = Get-SafeValue { ${function:Get-ChildDirectoryEntries} }
$savedState2 = ${function:Get-PathAccessState}
$savedFile2 = ${function:Get-SampleChildFile}
$script:fakeEntries = @{
    'Q:\fake'   = @([pscustomobject]@{ FullName = 'Q:\fake\open'; IsReparsePoint = $false }, [pscustomobject]@{ FullName = 'Q:\fake\locked'; IsReparsePoint = $false }, [pscustomobject]@{ FullName = 'Q:\fake\link'; IsReparsePoint = $true })
    'Q:\fake\open' = @(); 'Q:\fake\locked' = @()
}
function Get-ChildDirectoryEntries { param([string]$Path) @($script:fakeEntries[$Path]) }
function Get-SampleChildFile { param([string]$Path) if ($Path -eq 'Q:\fake\open') { 'Q:\fake\open\locked.txt' } else { $null } }
function Get-PathAccessState {
    param([string]$Path)
    $protected = $Path -in 'Q:\fake\locked', 'Q:\fake\open\locked.txt'
    $aces = if ($protected) { , @() } else { , @(New-Ace $runSid 'Deny' 0x000D0156 -IsInherited $true) }
    New-State $Path -Aces $aces -Protected $protected
}
Assert-Case 'sampler: Get-SampleChildDirectories skips protected-DACL and reparse children' { (@(Get-SampleChildDirectories -Path 'Q:\fake') -join ',') -eq 'Q:\fake\open' }
$protSamples = @(Get-SafeValue { Get-InheritedDenySamples -Root 'Q:\fake' -Sid $runSid -Mask 0x000D0156 })
Assert-Case 'sampler: protected dir and protected file are not sampled' { $protSamples.Count -ge 1 -and @(@($protSamples).Where({ $null -eq $_ -or $_.Path -like '*locked*' })).Count -eq 0 }
Assert-Case 'sampler: a protected child causes no RepairPropagation (run converges)' {
    $spec = New-AceSpec -Sid $runSid -Display 'r' -Type Deny -RightSet DenyWrite
    (New-PropagationItem -Path 'Q:\fake' -Spec $spec -RootState (New-State 'Q:\fake' -Aces @(New-Ace $runSid 'Deny' 0x000D0156)) -Samples $protSamples).Status -eq 'Present'
}
if ($savedEntries) { ${function:Get-ChildDirectoryEntries} = $savedEntries } else { Remove-Item Function:\Get-ChildDirectoryEntries -ErrorAction SilentlyContinue }
${function:Get-PathAccessState} = $savedState2
${function:Get-SampleChildFile} = $savedFile2

Write-Host 'review round 2: GitRoot must be fully qualified'
function Test-ParamAccepts {
    param([string]$ScriptPath, [string]$ParamName, [string]$Value)
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$null, [ref]$null)
    $param = @($ast.ParamBlock.Parameters.Where({ $_.Name.VariablePath.UserPath -eq $ParamName }))[0]
    $validate = @($param.Attributes.Where({ $_.TypeName.Name -eq 'ValidateScript' }))
    if ($validate.Count -eq 0) { return $true }
    $block = $validate[0].PositionalArguments[0].ScriptBlock.GetScriptBlock()
    try { [bool]@($block.InvokeWithContext($null, [System.Collections.Generic.List[psvariable]]@([psvariable]::new('_', $Value))))[0] } catch { $false }
}
foreach ($scriptName in 'new-run-user.ps1', 'set-fs-boundary.ps1', 'spike-check.ps1') {
    $path = Join-Path $PSScriptRoot $scriptName
    foreach ($bad in '\Git', 'D:Git', 'Git') {
        Assert-Case "$scriptName : -GitRoot '$bad' rejected" { -not (Test-ParamAccepts -ScriptPath $path -ParamName 'GitRoot' -Value $bad) }
    }
    Assert-Case "$scriptName : -GitRoot 'D:\Git' accepted" { Test-ParamAccepts -ScriptPath $path -ParamName 'GitRoot' -Value 'D:\Git' }
}
foreach ($bad in '\Git', 'D:Git', 'Git') {
    Assert-Case "Get-IsolationDefaults -GitRoot '$bad' rejected" { $threw = $false; try { Get-IsolationDefaults -GitRoot $bad | Out-Null } catch { $threw = $true }; $threw }
}
Assert-Case "Get-IsolationDefaults -GitRoot 'D:\Git' accepted" { (Get-IsolationDefaults -GitRoot 'D:\Git').ScratchRoot -eq 'D:\Git\_aqueen-run-scratch' }

Write-Host 'AB#871: GitRoot must be a local fixed-drive path'
$notLocal = [ordered]@{
    '\\server\share\Git' = 'UNC'
    '\\?\D:\Git'         = 'device path'
    '\\.\D:\Git'         = 'device path'
    'Git\sub'            = 'relative'
    'D:\Git\..\Windows'  = "'..'"
    'D:\'                = 'is a volume root; the boundary is a folder such as D:\Git (owner decision 2026-10-28)'
    'C:\'                = 'is a volume root; the boundary is a folder such as D:\Git (owner decision 2026-10-28)'
}
foreach ($scriptName in 'new-run-user.ps1', 'set-fs-boundary.ps1', 'spike-check.ps1') {
    $path = Join-Path $PSScriptRoot $scriptName
    foreach ($bad in $notLocal.Keys) {
        Assert-Case "$scriptName : -GitRoot '$bad' rejected at binding" { -not (Test-ParamAccepts -ScriptPath $path -ParamName 'GitRoot' -Value $bad) }
    }
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$null)
    $topLevel = @($ast.EndBlock.Statements | ForEach-Object { $_.Extent.Text })
    $dotIndex = [array]::FindIndex([string[]]$topLevel, [Predicate[string]] { param($s) $s -like "*IsolationCommon.ps1*" })
    $assertIndex = [array]::FindIndex([string[]]$topLevel, [Predicate[string]] { param($s) $s -match '^Assert-IsolationLocalRoot -Path \$GitRoot -Cmdlet \$PSCmdlet$' })
    Assert-Case "$scriptName : calls Assert-IsolationLocalRoot on -GitRoot right after loading IsolationCommon" { $dotIndex -ge 0 -and $assertIndex -eq $dotIndex + 1 }
}
foreach ($bad in $notLocal.Keys) {
    Assert-Case "Get-IsolationDefaults -GitRoot '$bad' rejected" { $threw = $false; try { Get-IsolationDefaults -GitRoot $bad | Out-Null } catch { $threw = $true }; $threw }
    Assert-Case "violations for '$bad' name the reason ($($notLocal[$bad]))" {
        $r = @(Get-IsolationLocalRootViolations -Path $bad -SyntaxOnly)
        $r.Count -ge 1 -and ($r -join ' ').Contains($notLocal[$bad])
    }
}

$savedDrive = ${function:Get-IsolationDriveType}
$savedSubst = ${function:Get-SubstDriveMap}
$savedReparse = ${function:Get-IsolationReparseInfo}
$script:fakeDriveType = 'Fixed'; $script:fakeSubst = @{}; $script:fakeReparse = @{}
function Get-IsolationDriveType { param([string]$Root) $script:fakeDriveType }
function Get-SubstDriveMap { $script:fakeSubst }
function Get-IsolationReparseInfo { param([string]$Path) $script:fakeReparse[$Path] }
function Invoke-LocalRootAssert { [CmdletBinding()] param([string]$Path) Assert-IsolationLocalRoot -Path $Path -Cmdlet $PSCmdlet }

Assert-Case "violations: 'D:\Git' on a fixed, non-subst drive with no links -> none" { @(Get-IsolationLocalRootViolations -Path 'D:\Git').Count -eq 0 }
Assert-Case "violations: 'D:\Git\' (trailing backslash) -> none" { @(Get-IsolationLocalRootViolations -Path 'D:\Git\').Count -eq 0 }
Assert-Case "Assert-IsolationLocalRoot: 'D:\Git' passes" { Invoke-LocalRootAssert -Path 'D:\Git'; $true }
Assert-Case "violations: 'D:\Git\.\x' is not canonical" { (@(Get-IsolationLocalRootViolations -Path 'D:\Git\.\x') -join ' ').Contains('canonical') }
Assert-Case "violations: trailing dot or space ('D:\Git.', 'D:\Git ') is not canonical" { @('D:\Git.', 'D:\Git ').Where({ -not (@(Get-IsolationLocalRootViolations -Path $_) -join ' ').Contains('canonical') }).Count -eq 0 }
Assert-Case "violations: 'D:/' and 'e:\\' are volume roots" { @('D:/', 'e:\\').Where({ -not (@(Get-IsolationLocalRootViolations -Path $_ -SyntaxOnly) -join ' ').Contains('is a volume root') }).Count -eq 0 }
Assert-Case "violations: 'D:/Git' (forward slash) rejected" { @(Get-IsolationLocalRootViolations -Path 'D:/Git').Count -ge 1 }
Assert-Case "violations: 'D:Git' is drive-relative" { (@(Get-IsolationLocalRootViolations -Path 'D:Git') -join ' ').Contains('drive-relative') }
Assert-Case "violations: '\Git' has no drive letter" { (@(Get-IsolationLocalRootViolations -Path '\Git') -join ' ').Contains('no drive letter') }
Assert-Case "violations: 'D:\Git:ads' rejected" { @(Get-IsolationLocalRootViolations -Path 'D:\Git:ads').Count -ge 1 }
$script:fakeDriveType = 'Network'
Assert-Case 'violations: a mapped network drive is rejected' { (@(Get-IsolationLocalRootViolations -Path 'Z:\Git') -join ' ').Contains('network drive') }
Assert-Case 'Assert-IsolationLocalRoot: a mapped network drive throws with the reason' {
    $msg = ''; try { Invoke-LocalRootAssert -Path 'Z:\Git' } catch { $msg = $_.Exception.Message }
    $msg.Contains("Z:\Git") -and $msg.Contains('network drive')
}
$script:fakeDriveType = 'NoRootDirectory'
Assert-Case 'violations: a drive that does not exist is rejected' { (@(Get-IsolationLocalRootViolations -Path 'Q:\Git') -join ' ').Contains('NoRootDirectory') }
$script:fakeDriveType = 'Removable'
Assert-Case 'violations: a removable drive is rejected' { (@(Get-IsolationLocalRootViolations -Path 'E:\Git') -join ' ').Contains('not a fixed local volume') }
$script:fakeDriveType = 'Fixed'; $script:fakeSubst = @{ 'S' = 'C:\elsewhere' }
Assert-Case 'violations: a subst drive is rejected and names its target' { $t = @(Get-IsolationLocalRootViolations -Path 's:\Git') -join ' '; $t.Contains('subst') -and $t.Contains('C:\elsewhere') }
Assert-Case 'violations: another drive is not affected by a subst on S:' { @(Get-IsolationLocalRootViolations -Path 'D:\Git').Count -eq 0 }
$script:fakeSubst = @{}; $script:fakeReparse = @{ 'D:\Git' = [pscustomobject]@{ Target = 'C:\real' } }
Assert-Case 'violations: GitRoot that is a junction/symlink is rejected and names the target' { $t = @(Get-IsolationLocalRootViolations -Path 'D:\Git') -join ' '; $t.Contains('junction') -and $t.Contains('C:\real') }
Assert-Case 'violations: a junction on an ancestor of GitRoot is rejected' { (@(Get-IsolationLocalRootViolations -Path 'D:\Git\sub') -join ' ').Contains("'D:\Git'") }
$script:fakeReparse = @{}
Assert-Case 'violations: syntax failures skip the system checks (no drive/subst read on a UNC path)' {
    $script:systemRead = $false
    ${function:Get-IsolationDriveType} = { param([string]$Root) $script:systemRead = $true; 'Fixed' }
    $null = Get-IsolationLocalRootViolations -Path '\\server\share\Git'
    -not $script:systemRead
}
${function:Get-IsolationDriveType} = $savedDrive
${function:Get-SubstDriveMap} = $savedSubst
${function:Get-IsolationReparseInfo} = $savedReparse
Assert-Case 'ConvertFrom-SubstOutput parses subst listing lines' {
    $m = ConvertFrom-SubstOutput -Lines @('S:\: => C:\elsewhere', '', 'T:\: => D:\Some Dir')
    $m.Count -eq 2 -and $m['S'] -eq 'C:\elsewhere' -and $m['T'] -eq 'D:\Some Dir'
}

Write-Host 'static guards'
$mutating = @('New-LocalUser', 'Set-LocalUser', 'Enable-LocalUser', 'Remove-LocalUser', 'Add-LocalGroupMember', 'Remove-LocalGroupMember', 'New-ItemProperty', 'Remove-ItemProperty',
    'New-NetFirewallRule', 'Remove-NetFirewallRule', 'Remove-CimInstance', 'Write-HostSecretFile', 'Invoke-AclPlanItem', 'icacls', 'icacls.exe')
foreach ($script in 'new-run-user.ps1', 'set-fs-boundary.ps1', 'block-imds.ps1') {
    $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $script), [ref]$null, [ref]$null)
    $attr = $ast.ParamBlock.Attributes.Where({ $_.TypeName.Name -eq 'CmdletBinding' })[0]
    Assert-True ($attr.Extent.Text -match 'SupportsShouldProcess' -and $attr.Extent.Text -match "ConfirmImpact = 'High'") "$script : SupportsShouldProcess + ConfirmImpact High"
    $calls = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] -and $mutating -contains $n.GetCommandName() }, $true)
    $unguarded = @($calls.Where({
                $node = $_.Parent
                $inside = $false
                while ($null -ne $node) {
                    if ($node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in 'Set-NewPassword', 'New-ImdsRule') { $inside = $true; break }
                    if ($node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq '$executor') { $inside = $true; break }
                    if ($node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Invoke-IsolationPlan') { $inside = $true; break }
                    $node = $node.Parent
                }
                -not $inside
            }))
    Assert-True ($calls.Count -gt 0) "$script : guard sees its mutating calls ($($calls.Count))"
    Assert-Equal 0 $unguarded.Count "$script : every system mutation sits behind the ShouldProcess executor"
}
Initialize-IsolationNative
Assert-True ($null -ne ('AQueenIsolation.RunAsUser' -as [type]) -and $null -ne ('AQueenIsolation.AccountRights' -as [type])) 'native interop compiles (in memory)'

$ps51 = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
if (Test-Path -LiteralPath $ps51) {
    $probePath = Join-Path $PSScriptRoot 'spike-probe.ps1'
    $parse = & $ps51 -NoLogo -NoProfile -NonInteractive -Command "`$e = `$null; [void][System.Management.Automation.Language.Parser]::ParseFile('$probePath', [ref]`$null, [ref]`$e); `$e.Count"
    Assert-Equal '0' "$parse".Trim() 'spike-probe.ps1 parses under Windows PowerShell 5.1'
}

if ($failures -gt 0) {
    Write-Host ("{0} check(s) failed." -f $failures) -ForegroundColor Red
    exit 1
}
Write-Host 'All isolation checks passed.' -ForegroundColor Green
