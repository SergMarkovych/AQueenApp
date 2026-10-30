#Requires -Version 7.0
<#
.SYNOPSIS
    Shared constants, pure planners, parsers and thin system wrappers for the AB#845 Phase 3
    spike scripts (ADR-0024 Option A). Dot-sourced by scripts/isolation/*.ps1.

.DESCRIPTION
    Planners (New-*Plan, New-*Item, Get-SpikeVerdicts, ConvertFrom-*) take state objects and
    return plan items or rows; they never touch the system. Every system read or write sits in
    a small wrapper (Get-PathAccessState, Get-RunUserAccount, Invoke-Icacls, ...) so
    isolation.Tests.ps1 can replace it. Windows-only.
#>

$script:AqIsolation = [ordered]@{
    RunUserName         = 'aqueen-run'
    PasswordSecretName  = 'AQUEEN_RUN_USER_PASSWORD'
    LedgerKeySecretName = 'AQUEEN_LEDGER_HMAC_KEY'
    EntropyPrefix       = 'aqueen-host-secret-v1:'
    SecretFileExtension = '.dpapi'
    GitRoot             = 'D:\Git'
    FirewallRuleName    = 'AQueen-RunUser-Block-IMDS'
    FirewallGroup       = 'AQueen run isolation (ADR-0024)'
    ImdsAddress         = '169.254.169.254'
    UserListKey         = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList'
    DenyLogonRights     = @('SeDenyRemoteInteractiveLogonRight', 'SeDenyBatchLogonRight', 'SeDenyNetworkLogonRight', 'SeDenyServiceLogonRight')
    ForbiddenRights     = @('SeDenyInteractiveLogonRight')
    UsersGroupSid       = 'S-1-5-32-545'
    PrivilegedGroupSids = @(
        'S-1-5-32-544', 'S-1-5-32-547', 'S-1-5-32-551', 'S-1-5-32-555', 'S-1-5-32-556',
        'S-1-5-32-559', 'S-1-5-32-562', 'S-1-5-32-573', 'S-1-5-32-578', 'S-1-5-32-580')
    SystemSid           = 'S-1-5-18'
    AdministratorsSid   = 'S-1-5-32-544'
    AuthenticatedUsers  = 'S-1-5-11'
    CommandLineCap      = 1024
    RunUserDescription  = 'AQueen run identity (ADR-0024). Runs agent code only. Do not use.'
    UserSidPattern      = '^S-1-5-21-\d+-\d+-\d+-\d+$'
}

$script:AqRightSets = @{
    DenyWrite   = [pscustomobject]@{ Mask = 0x000D0156; Icacls = '(WD,AD,WEA,WA,D,DC,WDAC,WO)' }
    FullControl = [pscustomobject]@{ Mask = 0x001F01FF; Icacls = '(F)' }
    Modify      = [pscustomobject]@{ Mask = 0x001301BF; Icacls = '(M)' }
    ReadExecute = [pscustomobject]@{ Mask = 0x001200A9; Icacls = '(RX)' }
}

function Get-IsolationDefaults {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [ValidateNotNullOrEmpty()]
        [ValidateScript({ Assert-IsolationRootSyntax -Path $_ })]
        [string]$GitRoot = $script:AqIsolation.GitRoot
    )

    $local = [Environment]::GetFolderPath('LocalApplicationData')
    $programData = [Environment]::GetFolderPath('CommonApplicationData')
    @{
        GitRoot              = $GitRoot
        SecretStoreDirectory = Join-Path $local 'AQueen\secrets'
        HostRunsRoot         = Join-Path $local 'AQueen\runs'
        HostMemoryRoot       = Join-Path $local 'AQueen\memory'
        RunCacheRoot         = Join-Path $programData 'AQueen'
        RunNuGetPackages     = Join-Path $programData 'AQueen\nuget-packages'
        ScratchRoot          = Join-Path $GitRoot '_aqueen-run-scratch'
        AQueenProjectDir     = Join-Path $GitRoot 'AQueenApp\AQueenApp'
        SiblingRepo          = Join-Path $GitRoot 'AQueenApp'
        CommsSecretFile      = Join-Path $GitRoot 'Comms\CommsApp\appsettings.Development.json'
    }
}

function Write-IsolationLine {
    [CmdletBinding()]
    param([AllowEmptyString()][string]$Text = '')
    Write-Information -MessageData $Text -InformationAction Continue
}

function Get-OptionalValue {
    [CmdletBinding()]
    param(
        [AllowNull()]$Object,
        [Parameter(Mandatory)][string]$Name,
        [AllowNull()]$Default = $null
    )
    if ($null -eq $Object) { return $Default }
    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $Default
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -ne $property) { $property.Value } else { $Default }
}

function Test-IsElevated {
    [CmdletBinding()]
    [OutputType([bool])]
    param()
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-CurrentIdentity {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param()
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        [pscustomobject]@{ Name = $identity.Name; Sid = $identity.User.Value }
    } finally {
        $identity.Dispose()
    }
}

function Assert-CanApply {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][System.Management.Automation.PSCmdlet]$Cmdlet,
        [Parameter(Mandatory)][string]$Reason
    )
    if (-not (Test-IsElevated)) {
        $exception = [System.UnauthorizedAccessException]::new("This step needs an elevated shell ($Reason). Re-run as administrator, or add -WhatIf to only print the plan.")
        $Cmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new($exception, 'AqIsolationNotElevated', 'PermissionDenied', $null))
    }
}

# ---------------------------------------------------------------------------- GitRoot: local fixed drive only (AB#871)

function Get-IsolationDriveType {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][string]$Root)
    [IO.DriveInfo]::new($Root).DriveType.ToString()
}

function ConvertFrom-SubstOutput {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([Parameter(Mandatory)][AllowEmptyString()][AllowEmptyCollection()][string[]]$Lines)
    $map = @{}
    foreach ($line in $Lines) {
        if ("$line" -match '^(?<letter>[A-Za-z]):\\: => (?<target>.+)$') { $map[$Matches.letter.ToUpperInvariant()] = $Matches.target.Trim() }
    }
    $map
}

function Get-SubstDriveMap {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param()
    $output = @(& subst.exe 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -ne 0) {
        throw "subst.exe failed (exit $LASTEXITCODE), so a subst drive cannot be ruled out: $($output -join ' ')"
    }
    ConvertFrom-SubstOutput -Lines $output
}

function Get-IsolationReparseInfo {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param([Parameter(Mandatory)][string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $item -or -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return $null }
    [pscustomobject]@{ Target = "$($item.LinkTarget)" }
}

function Get-IsolationLocalRootViolations {
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$Path,
        [switch]$SyntaxOnly
    )
    if ([string]::IsNullOrWhiteSpace($Path)) { return 'is empty' }
    $syntax = [System.Collections.Generic.List[string]]::new()
    if ($Path -match '^[A-Za-z]:[\\/]+$') {
        return 'is a volume root; the boundary is a folder such as D:\Git (owner decision 2026-10-28)'
    }
    if ($Path -match '^[\\/]{2}[?.][\\/]' -or $Path -match '^[\\/]\?\?[\\/]') {
        $syntax.Add('is a Win32 device path (\\?\, \\.\ or \??\ prefix); pass the plain drive path, e.g. D:\Git')
    } elseif ($Path -match '^[\\/]{2}') {
        $syntax.Add('is a UNC network path (\\server\share); the boundary must be on a local fixed drive')
    } elseif ($Path -match '^[A-Za-z]:(?![\\/])') {
        $syntax.Add("is drive-relative (no '\' after the drive letter); pass an absolute path like D:\Git")
    } elseif ($Path -match '^[\\/]') {
        $syntax.Add('has no drive letter (root-relative); pass an absolute path like D:\Git')
    } elseif ($Path -notmatch '^[A-Za-z]:') {
        $syntax.Add('is a relative path; pass an absolute path like D:\Git')
    }
    if ($Path -match '(^|[\\/])\.\.([\\/]|$)') {
        $syntax.Add("contains a '..' segment; pass the resolved path")
    }
    if ($Path.Length -gt 2 -and $Path.Substring(2) -match '[:*?"<>|]') {
        $syntax.Add("contains ':', '*', '?', '`"', '<', '>' or '|' after the drive letter (alternate data stream or wildcard)")
    }
    if ($syntax.Count -eq 0) {
        $full = [IO.Path]::GetFullPath($Path)
        if (-not [string]::Equals($full.TrimEnd('\'), $Path.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
            $syntax.Add("is not in canonical form (Windows resolves it to '$full'); pass that path with '\' separators")
        }
    }
    if ($syntax.Count -gt 0 -or $SyntaxOnly) { return $syntax.ToArray() }

    $root = $Path.Substring(0, 3)
    $driveType = Get-IsolationDriveType -Root $root
    if ($driveType -eq 'Network') {
        return "is on a mapped network drive ($root); the boundary must be on a local fixed drive"
    }
    if ($driveType -ne 'Fixed') {
        return "is on drive $root of type $driveType, not a fixed local volume"
    }
    $substTarget = (Get-SubstDriveMap)[$root.Substring(0, 1).ToUpperInvariant()]
    if ($substTarget) {
        return "is on a subst drive ($root => $substTarget); pass the real path under $substTarget"
    }
    $segments = $Path.TrimEnd('\').Substring(3).Split('\')
    $current = $root.TrimEnd('\')
    foreach ($segment in $segments) {
        $current = $current + '\' + $segment
        $link = Get-IsolationReparseInfo -Path $current
        if ($null -ne $link) {
            $target = if ($link.Target) { $link.Target } else { 'an unknown target' }
            return "goes through '$current', a junction/symlink/mount point to $target; ACLs would land on the link target, pass the real path"
        }
    }
}

function Assert-IsolationRootSyntax {
    [CmdletBinding()]
    [OutputType([bool])]
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Path)
    $violations = @(Get-IsolationLocalRootViolations -Path $Path -SyntaxOnly)
    if ($violations.Count -gt 0) {
        throw [System.ArgumentException]::new("-GitRoot '$Path' $($violations -join '; ').")
    }
    $true
}

function Assert-IsolationLocalRoot {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$Path,
        [Parameter(Mandatory)][System.Management.Automation.PSCmdlet]$Cmdlet
    )
    $violations = @(Get-IsolationLocalRootViolations -Path $Path)
    if ($violations.Count -gt 0) {
        $exception = [System.ArgumentException]::new("-GitRoot '$Path' $($violations -join '; '). The ACL boundary must be a real directory on a local fixed drive.")
        $Cmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new($exception, 'AqIsolationGitRootNotLocal', 'InvalidArgument', $Path))
    }
}

# ---------------------------------------------------------------------------- plan items

function New-PlanItem {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Kind,
        [Parameter(Mandatory)][string]$Target,
        [Parameter(Mandatory)][string]$Description,
        [string]$Reason = '',
        [ValidateSet('Change', 'Present', 'Note', 'Blocked')][string]$Status = 'Change',
        [string[]]$Commands = @(),
        [hashtable]$Data = @{}
    )
    [pscustomobject]@{
        Kind        = $Kind
        Target      = $Target
        Description = $Description
        Reason      = $Reason
        Status      = $Status
        Commands    = @($Commands)
        Data        = $Data
    }
}

function Write-IsolationPlan {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Title,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Plan
    )
    Write-IsolationLine "== $Title =="
    foreach ($item in $Plan) {
        $label = switch ($item.Status) { 'Change' { 'CHANGE ' } 'Present' { 'PRESENT' } 'Note' { 'NOTE   ' } 'Blocked' { 'BLOCKED' } }
        Write-IsolationLine ("[{0}] {1}" -f $label, $item.Target)
        $why = if ($item.Reason) { "  ($($item.Reason))" } else { '' }
        Write-IsolationLine ("          {0}{1}" -f $item.Description, $why)
        if ($item.Status -eq 'Change') {
            foreach ($command in $item.Commands) {
                Write-IsolationLine ("          > {0}" -f $command)
            }
        }
    }
    $count = { param($s) @($Plan.Where({ $_.Status -eq $s })).Count }
    Write-IsolationLine ("Summary: {0} change(s), {1} already in place, {2} note(s), {3} blocked." -f (& $count 'Change'), (& $count 'Present'), (& $count 'Note'), (& $count 'Blocked'))
    Write-IsolationLine ''
}

function Invoke-IsolationPlan {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Plan,
        [Parameter(Mandatory)][scriptblock]$Executor,
        [Parameter(Mandatory)][System.Management.Automation.PSCmdlet]$Cmdlet
    )
    $blocked = @($Plan.Where({ $_.Status -eq 'Blocked' }))
    if ($blocked.Count -gt 0 -and -not $WhatIfPreference) {
        $exception = [System.InvalidOperationException]::new("Plan is blocked: $($blocked[0].Description)")
        $Cmdlet.ThrowTerminatingError([System.Management.Automation.ErrorRecord]::new($exception, 'AqIsolationPlanBlocked', 'InvalidOperation', $blocked[0].Target))
    }
    foreach ($item in $Plan.Where({ $_.Status -eq 'Change' })) {
        if ($Cmdlet.ShouldProcess($item.Target, $item.Description)) {
            & $Executor $item
        }
    }
}

# ---------------------------------------------------------------------------- ACL model

function New-AceSpec {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Sid,
        [Parameter(Mandatory)][string]$Display,
        [Parameter(Mandatory)][ValidateSet('Allow', 'Deny')][string]$Type,
        [Parameter(Mandatory)][ValidateSet('DenyWrite', 'FullControl', 'Modify', 'ReadExecute')][string]$RightSet,
        [ValidateSet('Container', 'None', 'FilesOnly')][string]$Inherit = 'Container'
    )
    [pscustomobject]@{
        Sid      = $Sid
        Display  = $Display
        Type     = $Type
        RightSet = $RightSet
        Mask     = $script:AqRightSets[$RightSet].Mask
        Inherit  = $Inherit
    }
}

function Get-IcaclsPrincipal {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][pscustomobject]$Spec)
    if ($Spec.Sid -match '^S-1-[0-9-]+$') { "*$($Spec.Sid)" } else { $Spec.Display }
}

function Format-IcaclsAce {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][pscustomobject]$Spec)
    $inherit = switch ($Spec.Inherit) { 'Container' { '(OI)(CI)' } 'FilesOnly' { '(OI)(IO)(NP)' } default { '' } }
    '{0}:{1}{2}' -f (Get-IcaclsPrincipal $Spec), $inherit, $script:AqRightSets[$Spec.RightSet].Icacls
}

function Format-IcaclsCommand {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][string[]]$ArgumentList)
    $rendered = foreach ($argument in $ArgumentList) {
        if ($argument.StartsWith('/')) { $argument } else { '"{0}"' -f $argument }
    }
    'icacls ' + ($rendered -join ' ')
}

function ConvertTo-InheritName {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][int]$InheritanceFlags,
        [Parameter(Mandatory)][int]$PropagationFlags
    )
    if ($InheritanceFlags -eq 3 -and $PropagationFlags -eq 0) { return 'Container' }
    if ($InheritanceFlags -eq 0 -and $PropagationFlags -eq 0) { return 'None' }
    if ($InheritanceFlags -eq 1 -and $PropagationFlags -eq 3) { return 'FilesOnly' }
    'Other'
}

function Get-PathAccessState {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param([Parameter(Mandatory)][string]$Path)

    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $item) {
        return [pscustomobject]@{ Path = $Path; Exists = $false; IsDirectory = $false; IsReparsePoint = $false; Protected = $false; Owner = $null; Aces = @(); Readable = $true }
    }

    $isReparse = [bool]($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
    try {
        $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    } catch {
        return [pscustomobject]@{ Path = $Path; Exists = $true; IsDirectory = $item.PSIsContainer; IsReparsePoint = $isReparse; Protected = $false; Owner = $null; Aces = @(); Readable = $false }
    }

    $aces = foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        $inherit = ConvertTo-InheritName -InheritanceFlags ([int]$rule.InheritanceFlags) -PropagationFlags ([int]$rule.PropagationFlags)
        [pscustomobject]@{
            Sid         = $rule.IdentityReference.Value
            Type        = $rule.AccessControlType.ToString()
            Mask        = [int]$rule.FileSystemRights
            Inherit     = $inherit
            Propagation = $rule.PropagationFlags.ToString()
            IsInherited = $rule.IsInherited
        }
    }
    [pscustomobject]@{
        Path           = $Path
        Exists         = $true
        IsDirectory    = $item.PSIsContainer
        IsReparsePoint = $isReparse
        Protected      = $acl.AreAccessRulesProtected
        Owner          = $acl.Owner
        Aces           = @($aces)
        Readable       = $true
    }
}

function Test-AcePresent {
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][pscustomobject]$Spec,
        [Parameter(Mandatory)][pscustomobject]$State
    )
    if (-not $State.Exists) { return $false }
    $match = @($State.Aces).Where({
            -not $_.IsInherited -and $_.Sid -eq $Spec.Sid -and $_.Type -eq $Spec.Type -and
            (($_.Mask -band $Spec.Mask) -eq $Spec.Mask) -and $_.Inherit -eq $Spec.Inherit
        })
    $match.Count -gt 0
}

function New-AceAddItem {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][pscustomobject]$Spec,
        [Parameter(Mandatory)][pscustomobject]$State,
        [string]$Reason = ''
    )
    $verb = if ($Spec.Type -eq 'Allow') { '/grant' } else { '/deny' }
    $arguments = @($Path, $verb, (Format-IcaclsAce $Spec))
    $scope = switch ($Spec.Inherit) { 'Container' { ' inherited to children (OI)(CI)' } 'FilesOnly' { ' on the files directly inside, not the folder (OI)(IO)(NP)' } default { '' } }
    $description = '{0} {1} {2}{3}' -f $Spec.Type.ToLowerInvariant(), $Spec.Display, $script:AqRightSets[$Spec.RightSet].Icacls, $scope
    $status = if (Test-AcePresent -Spec $Spec -State $State) { 'Present' } else { 'Change' }
    New-PlanItem -Kind 'AddAce' -Target $Path -Description $description -Reason $Reason -Status $status `
        -Commands @(Format-IcaclsCommand $arguments) -Data @{ IcaclsCalls = @(, $arguments); Spec = $Spec }
}

function New-ProtectItem {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][pscustomobject[]]$Specs,
        [Parameter(Mandatory)][pscustomobject]$State,
        [string]$Reason = ''
    )
    $explicit = @(@($State.Aces).Where({ -not $_.IsInherited }))
    $wanted = @($Specs | ForEach-Object { $_.Sid })
    $extras = @($explicit.Where({ $wanted -notcontains $_.Sid }) | ForEach-Object { $_.Sid } | Select-Object -Unique)
    $allPresent = @($Specs.Where({ -not (Test-AcePresent -Spec $_ -State $State) })).Count -eq 0
    $converged = $State.Exists -and $State.Protected -and $allPresent -and $extras.Count -eq 0

    $grant = @($Path, '/grant:r') + @($Specs | ForEach-Object { Format-IcaclsAce $_ })
    $calls = [System.Collections.Generic.List[object]]::new()
    $calls.Add($grant)
    foreach ($sid in $extras) { $calls.Add(@($Path, '/remove', "*$sid")) }
    $calls.Add(@($Path, '/inheritance:r'))

    $who = ($Specs | ForEach-Object { '{0} {1}' -f $_.Display, $script:AqRightSets[$_.RightSet].Icacls }) -join ', '
    New-PlanItem -Kind 'ProtectAcl' -Target $Path -Description "host-only ACL, inheritance cut: $who" -Reason $Reason `
        -Status $(if ($converged) { 'Present' } else { 'Change' }) `
        -Commands @($calls | ForEach-Object { Format-IcaclsCommand $_ }) -Data @{ IcaclsCalls = $calls.ToArray() }
}

function New-AceRemoveItem {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Sid,
        [Parameter(Mandatory)][string]$Display,
        [Parameter(Mandatory)][pscustomobject]$State,
        [string]$Reason = '',
        [switch]$DenyOnly
    )
    $own = @(@($State.Aces).Where({ -not $_.IsInherited -and $_.Sid -eq $Sid }))
    $calls = [System.Collections.Generic.List[object]]::new()
    if (-not $DenyOnly -and @($own.Where({ $_.Type -eq 'Allow' })).Count -gt 0) { $calls.Add(@($Path, '/remove:g', "*$Sid")) }
    if (@($own.Where({ $_.Type -eq 'Deny' })).Count -gt 0) { $calls.Add(@($Path, '/remove:d', "*$Sid")) }
    $status = if ($calls.Count -eq 0) { 'Present' } else { 'Change' }
    $what = if ($DenyOnly) { 'deny ACEs' } else { 'ACEs' }
    $description = if ($status -eq 'Present') { "no explicit $what for $Display" } else { "remove the explicit $what for $Display (no other principal is touched)" }
    New-PlanItem -Kind 'RemoveAce' -Target $Path -Description $description -Reason $Reason -Status $status `
        -Commands @($calls | ForEach-Object { Format-IcaclsCommand $_ }) -Data @{ IcaclsCalls = $calls.ToArray() }
}

function New-StrandedGrantItem {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Sid,
        [Parameter(Mandatory)][string]$Display,
        [Parameter(Mandatory)][pscustomobject]$State
    )
    $allows = @(@($State.Aces).Where({ $null -ne $_ -and -not $_.IsInherited -and $_.Sid -eq $Sid -and $_.Type -eq 'Allow' }))
    if ($allows.Count -eq 0) {
        return New-PlanItem -Kind 'RemoveStrandedGrant' -Target $Path -Status 'Present' -Description "no explicit Allow for $Display (no grant stranded by an interrupted repair)"
    }
    $call = @($Path, '/remove:g', "*$Sid")
    New-PlanItem -Kind 'RemoveStrandedGrant' -Target $Path -Reason 'an interrupted revert repair can leave its temporary RX grant behind; it would hold -Uninstall Blocked forever' `
        -Description "remove the explicit Allow ACE(s) for $Display (no other principal is touched)" `
        -Commands @(Format-IcaclsCommand $call) -Data @{ IcaclsCalls = @(, $call) }
}

function New-DirectoryItem {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][pscustomobject]$State,
        [string]$Reason = ''
    )
    if ($State.Exists -and -not $State.IsDirectory) {
        return New-PlanItem -Kind 'CreateDirectory' -Target $Path -Description 'a FILE exists where a directory is expected' -Reason $Reason -Status 'Blocked'
    }
    if ($State.Exists -and $State.IsReparsePoint) {
        return New-PlanItem -Kind 'CreateDirectory' -Target $Path -Description 'is a junction/symlink; refusing to put a boundary ACL on a reparse point' -Reason $Reason -Status 'Blocked'
    }
    New-PlanItem -Kind 'CreateDirectory' -Target $Path -Description 'create directory' -Reason $Reason `
        -Status $(if ($State.Exists) { 'Present' } else { 'Change' }) -Commands @("New-Item -ItemType Directory -Path `"$Path`"")
}

function Invoke-Icacls {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string[]]$ArgumentList)
    $output = & icacls.exe @ArgumentList 2>&1
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = @($output | ForEach-Object { "$_" }) }
}

function Invoke-AclPlanItem {
    [CmdletBinding()]
    param([Parameter(Mandatory)][pscustomobject]$Item)
    switch ($Item.Kind) {
        'CreateDirectory' {
            New-Item -ItemType Directory -Path $Item.Target -Force -ErrorAction Stop | Out-Null
        }
        'RemoveEmptyDirectory' {
            Remove-Item -LiteralPath $Item.Target -ErrorAction Stop
        }
        { $_ -in 'AddAce', 'ProtectAcl', 'RemoveAce', 'RepairPropagation', 'RemoveStrandedGrant' } {
            foreach ($call in $Item.Data.IcaclsCalls) {
                $result = Invoke-Icacls -ArgumentList $call
                foreach ($line in $result.Output) { if ($line) { Write-IsolationLine "          | $line" } }
                if ($result.ExitCode -ne 0) {
                    throw "icacls failed (exit $($result.ExitCode)): $(Format-IcaclsCommand $call)"
                }
            }
        }
        default { throw "Invoke-AclPlanItem: unknown kind '$($Item.Kind)'." }
    }
}

# ---------------------------------------------------------------------------- ACE-order model (mirrors the Windows access check)

function ConvertTo-ModelAce {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([Parameter(Mandatory)][pscustomobject]$Spec)
    $flags = switch ($Spec.Inherit) { 'Container' { @('OI', 'CI') } 'FilesOnly' { @('OI', 'IO', 'NP') } default { @() } }
    @{ Sid = $Spec.Sid; Type = $Spec.Type; Mask = $Spec.Mask; Flags = $flags }
}

function Get-ModelEffectiveAces {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object[]]$Chain)
    $incoming = @()
    for ($i = 0; $i -lt $Chain.Count; $i++) {
        $explicit = @($Chain[$i].Explicit)
        $current = @($explicit.Where({ $_.Type -eq 'Deny' })) + @($explicit.Where({ $_.Type -ne 'Deny' })) + @($incoming)
        if ($i -eq $Chain.Count - 1) {
            return @($current.Where({ @($_.Flags) -notcontains 'IO' }))
        }
        $childIsContainer = [bool]$Chain[$i + 1].IsContainer
        $next = [System.Collections.Generic.List[object]]::new()
        foreach ($ace in $current) {
            $f = @($ace.Flags)
            $oi = $f -contains 'OI'; $ci = $f -contains 'CI'; $np = $f -contains 'NP'
            $flags = $null
            if ($childIsContainer) {
                if ($ci) { $flags = if ($np) { @() } else { @($f.Where({ $_ -in 'OI', 'CI' })) } }
                elseif ($oi -and -not $np) { $flags = @('OI', 'IO') }
            } elseif ($oi) {
                $flags = @()
            }
            if ($null -ne $flags) { $next.Add(@{ Sid = $ace.Sid; Type = $ace.Type; Mask = $ace.Mask; Flags = $flags }) }
        }
        $incoming = $next.ToArray()
    }
}

function Test-ModelAccess {
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Aces,
        [Parameter(Mandatory)][string[]]$Sids,
        [Parameter(Mandatory)][int]$Mask
    )
    $granted = 0
    foreach ($ace in $Aces) {
        if ($Sids -notcontains $ace.Sid) { continue }
        $relevant = $ace.Mask -band $Mask -band (-bnot $granted)
        if ($relevant -eq 0) { continue }
        if ($ace.Type -eq 'Deny') { return $false }
        $granted = $granted -bor $relevant
        if (($granted -band $Mask) -eq $Mask) { return $true }
    }
    $false
}

# ---------------------------------------------------------------------------- propagation sampling

function Get-ChildDirectoryEntries {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param([Parameter(Mandatory)][string]$Path)
    Get-ChildItem -LiteralPath $Path -Directory -Force -ErrorAction SilentlyContinue | Sort-Object Name | ForEach-Object {
        [pscustomobject]@{ FullName = $_.FullName; IsReparsePoint = [bool]($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }
    }
}

function Get-SampleChildDirectories {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([Parameter(Mandatory)][string]$Path)
    foreach ($entry in @(Get-ChildDirectoryEntries -Path $Path)) {
        if ($null -eq $entry -or $entry.IsReparsePoint) { continue }
        $state = Get-PathAccessState -Path $entry.FullName
        if ($state.Protected -or -not $state.Readable) { continue }
        $entry.FullName
    }
}

function Get-SampleChildFile {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Path)
    $file = Get-ChildItem -LiteralPath $Path -File -Force -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -First 1
    if ($file) { $file.FullName } else { $null }
}

function Get-InheritedDenySamples {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$Sid,
        [Parameter(Mandatory)][int]$Mask,
        [ValidateRange(1, 8)][int]$MaxDepth = 4,
        [ValidateRange(1, 10)][int]$PerLevel = 3,
        [string[]]$Exclude = @()
    )
    $isExcluded = {
        param($candidate)
        foreach ($e in $Exclude) {
            $x = $e.TrimEnd('\')
            if ($candidate.Equals($x, [StringComparison]::OrdinalIgnoreCase) -or $candidate.StartsWith($x + '\', [StringComparison]::OrdinalIgnoreCase)) { return $true }
        }
        $false
    }
    $probe = {
        param($path)
        $state = Get-PathAccessState -Path $path
        if (-not $state.Exists -or -not $state.Readable -or $state.Protected) { return }
        $has = @(@($state.Aces).Where({ $null -ne $_ -and $_.IsInherited -and $_.Sid -eq $Sid -and $_.Type -eq 'Deny' -and (($_.Mask -band $Mask) -eq $Mask) })).Count -gt 0
        [pscustomobject]@{ Path = $path; HasInheritedDeny = $has }
    }
    $level = @($Root)
    for ($depth = 1; $depth -le $MaxDepth; $depth++) {
        $children = @(foreach ($dir in $level) { Get-SampleChildDirectories -Path $dir })
        $children = @($children.Where({ $_ -and -not (& $isExcluded $_) }))
        if ($children.Count -eq 0) { break }
        $picked = if ($children.Count -le $PerLevel) { $children } else {
            $idx = @(0..($PerLevel - 1) | ForEach-Object { [int][math]::Round($_ * ($children.Count - 1) / ($PerLevel - 1)) }) | Select-Object -Unique
            @($idx | ForEach-Object { $children[$_] })
        }
        foreach ($dir in $picked) {
            & $probe $dir
            $file = Get-SampleChildFile -Path $dir
            if ($file) { & $probe $file }
        }
        $level = $picked
    }
}

function New-PropagationItem {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][pscustomobject]$Spec,
        [Parameter(Mandatory)][pscustomobject]$RootState,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Samples,
        [switch]$Revert
    )
    $rootHas = Test-AcePresent -Spec $Spec -State $RootState
    $count = $Samples.Count
    if ($Revert) {
        if ($rootHas) {
            return New-PlanItem -Kind 'RepairPropagation' -Target $Path -Status 'Note' -Description "stale inherited denies are re-checked after the root ACE is removed ($count samples)"
        }
        $stale = @($Samples.Where({ $_.HasInheritedDeny }))
        if ($stale.Count -eq 0) {
            return New-PlanItem -Kind 'RepairPropagation' -Target $Path -Status 'Present' -Description "no stale inherited deny for $($Spec.Display) in $count sampled children"
        }
        $calls = @(
            @($Path, '/grant', ('{0}:(OI)(CI)(RX)' -f (Get-IcaclsPrincipal $Spec)), '/C'),
            @($Path, '/remove:g', (Get-IcaclsPrincipal $Spec), '/C'))
        return New-PlanItem -Kind 'RepairPropagation' -Target $Path -Reason 'interrupted revert: children still carry the inherited deny; two DACL writes on the root force re-propagation (the run user already reads via Users)' `
            -Description "$($stale.Count) of $count sampled children still carry an inherited deny, e.g. $($stale[0].Path)" `
            -Commands @($calls | ForEach-Object { Format-IcaclsCommand $_ }) -Data @{ IcaclsCalls = $calls }
    }
    if (-not $rootHas) {
        return New-PlanItem -Kind 'RepairPropagation' -Target $Path -Status 'Note' -Description "propagation is sampled after the root ACE is applied ($count samples now)"
    }
    $missing = @($Samples.Where({ -not $_.HasInheritedDeny }))
    if ($missing.Count -eq 0) {
        return New-PlanItem -Kind 'RepairPropagation' -Target $Path -Status 'Present' -Description "inherited deny found on all $count sampled children"
    }
    $call = @($Path, '/deny', (Format-IcaclsAce $Spec), '/C')
    New-PlanItem -Kind 'RepairPropagation' -Target $Path -Reason 'interrupted apply: the root ACE exists but did not reach every child; re-issuing the deny re-propagates it' `
        -Description "$($missing.Count) of $count sampled children lack the inherited deny, e.g. $($missing[0].Path)" `
        -Commands @(Format-IcaclsCommand $call) -Data @{ IcaclsCalls = @(, $call) }
}

# ---------------------------------------------------------------------------- identity guard

function Get-RunIdentityViolations {
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [AllowEmptyString()][string]$Name = '',
        [AllowNull()][AllowEmptyString()][string]$Sid,
        [bool]$AccountExists,
        [AllowNull()][AllowEmptyString()][string]$Description,
        [Parameter(Mandatory)][string]$CurrentUserSid,
        [Parameter(Mandatory)][string]$CurrentUserName,
        [AllowEmptyCollection()][string[]]$AdministratorSids = @(),
        [Parameter(Mandatory)][string]$ExpectedDescription
    )
    $currentShort = ($CurrentUserName -split '\\')[-1]
    if ($Name -and [string]::Equals($Name, $currentShort, [StringComparison]::OrdinalIgnoreCase)) {
        "'$Name' is the current user"
    }
    if ($Sid) {
        if ($Sid -notmatch $script:AqIsolation.UserSidPattern) { "SID $Sid is not a user-account SID (S-1-5-21-a-b-c-rid)" }
        if ([string]::Equals($Sid, $CurrentUserSid, [StringComparison]::OrdinalIgnoreCase)) { "SID $Sid is the current user" }
        if (@($AdministratorSids) -contains $Sid) { "SID $Sid is a member of Administrators (S-1-5-32-544)" }
    }
    if ($AccountExists -and $Description -ne $ExpectedDescription) {
        "account '$Name' exists but its Description is not the AQueen marker; refusing to treat it as the run user"
    }
}

function Get-AdministratorSids {
    [CmdletBinding()]
    [OutputType([string[]])]
    param()
    @(Get-LocalGroupMemberSids -GroupSid $script:AqIsolation.AdministratorsSid)
}

# ---------------------------------------------------------------------------- icacls parsing

function ConvertFrom-IcaclsOutput {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string[]]$Lines,
        [Parameter(Mandatory)][string]$Path
    )
    $tokenNames = @('I', 'OI', 'CI', 'IO', 'NP', 'DENY')
    foreach ($raw in $Lines) {
        $line = $raw.TrimEnd()
        if ([string]::IsNullOrWhiteSpace($line) -or $line -match '^(Successfully|Failed) processed') { continue }
        if ($line.StartsWith($Path, [StringComparison]::OrdinalIgnoreCase)) {
            $line = $line.Substring($Path.Length)
        }
        $line = $line.Trim()
        if ($line -notmatch '^(?<id>.+?):(?<perm>(\([^)]*\))+)$') { continue }
        $groups = [regex]::Matches($Matches.perm, '\(([^)]*)\)') | ForEach-Object { $_.Groups[1].Value }
        $flags = @($groups.Where({ $tokenNames -contains $_ }))
        $rights = @($groups.Where({ $tokenNames -notcontains $_ }) | ForEach-Object { $_ -split ',' })
        [pscustomobject]@{
            Identity  = $Matches.id
            Type      = if ($flags -contains 'DENY') { 'Deny' } else { 'Allow' }
            Inherited = $flags -contains 'I'
            InheritOnly = $flags -contains 'IO'
            Flags     = @($flags.Where({ $_ -notin 'I', 'DENY' }))
            Rights    = $rights
        }
    }
}

function Get-InheritedModifyFinding {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Entries,
        [Parameter(Mandatory)][string]$PrincipalName
    )
    $hits = @($Entries.Where({
                $_.Identity -eq $PrincipalName -and $_.Type -eq 'Allow' -and
                (@($_.Rights).Where({ $_ -in 'M', 'F' }).Count -gt 0)
            }))
    [pscustomobject]@{
        Principal   = $PrincipalName
        HasModify   = $hits.Count -gt 0
        Inherited   = $hits.Count -gt 0 -and @($hits.Where({ -not $_.Inherited })).Count -eq 0
        ToChildren  = @($hits.Where({ $_.Flags -contains 'OI' -and $_.Flags -contains 'CI' })).Count -gt 0
        Entries     = $hits
    }
}

function Get-PrincipalName {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][string]$Sid)
    try {
        ([Security.Principal.SecurityIdentifier]::new($Sid)).Translate([Security.Principal.NTAccount]).Value
    } catch {
        $Sid
    }
}

function Get-IcaclsLines {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([Parameter(Mandatory)][string]$Path)
    (Invoke-Icacls -ArgumentList @($Path)).Output
}

function Get-SubtreeAclFindings {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)][string]$Root,
        [ValidateRange(1, 6)][int]$Depth = 2,
        [string[]]$Exclude = @()
    )
    $dirs = Get-ChildItem -LiteralPath $Root -Directory -Force -Depth ($Depth - 1) -ErrorAction SilentlyContinue
    foreach ($dir in $dirs) {
        if (@($Exclude.Where({ $dir.FullName.StartsWith($_.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) })).Count -gt 0) { continue }
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            [pscustomobject]@{ Path = $dir.FullName; Finding = 'reparse point (junction/symlink): the D:\Git deny ACE does not follow it'; Target = "$($dir.LinkTarget)" }
            continue
        }
        try {
            $acl = Get-Acl -LiteralPath $dir.FullName -ErrorAction Stop
            if ($acl.AreAccessRulesProtected) {
                [pscustomobject]@{ Path = $dir.FullName; Finding = 'inheritance disabled: the D:\Git deny ACE will NOT reach it'; Target = '' }
            }
        } catch {
            [pscustomobject]@{ Path = $dir.FullName; Finding = "ACL unreadable: $($_.Exception.Message)"; Target = '' }
        }
    }
}

# ---------------------------------------------------------------------------- host secret store (Phase 2 format)

function Test-HostSecretName {
    [CmdletBinding()]
    [OutputType([bool])]
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Name)
    $Name -match '^[A-Za-z0-9_]+$'
}

function Get-HostSecretPath {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$StoreDirectory,
        [Parameter(Mandatory)][string]$Name
    )
    if (-not (Test-HostSecretName $Name)) {
        throw [System.ArgumentException]::new("A host secret name may contain only ASCII letters, digits and '_'; got '$Name'.")
    }
    Join-Path $StoreDirectory ($Name + $script:AqIsolation.SecretFileExtension)
}

function Get-HostSecretEntropy {
    [CmdletBinding()]
    [OutputType([byte[]])]
    param([Parameter(Mandatory)][string]$Name)
    , [Text.Encoding]::UTF8.GetBytes($script:AqIsolation.EntropyPrefix + $Name)
}

function Protect-HostSecretBytes {
    [CmdletBinding()]
    [OutputType([byte[]])]
    param(
        [Parameter(Mandatory)][byte[]]$Plaintext,
        [Parameter(Mandatory)][string]$Name
    )
    , [System.Security.Cryptography.ProtectedData]::Protect($Plaintext, (Get-HostSecretEntropy $Name), [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
}

function Unprotect-HostSecretBytes {
    [CmdletBinding()]
    [OutputType([byte[]])]
    param(
        [Parameter(Mandatory)][byte[]]$Blob,
        [Parameter(Mandatory)][string]$Name
    )
    , [System.Security.Cryptography.ProtectedData]::Unprotect($Blob, (Get-HostSecretEntropy $Name), [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
}

function Write-HostSecretFile {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$StoreDirectory,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][byte[]]$Plaintext
    )
    if (-not (Test-Path -LiteralPath $StoreDirectory -PathType Container)) {
        throw "The Phase 2 host secret store '$StoreDirectory' does not exist. Run scripts/migrate-ledger-key.ps1 first (ADR-0024: Phase 3 depends on Phase 2)."
    }
    $path = Get-HostSecretPath -StoreDirectory $StoreDirectory -Name $Name
    $blob = Protect-HostSecretBytes -Plaintext $Plaintext -Name $Name

    $security = [System.Security.AccessControl.FileSecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    $hostSid = [Security.Principal.SecurityIdentifier]::new((Get-CurrentIdentity).Sid)
    $security.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new($hostSid, 'FullControl', 'Allow'))

    $temp = '{0}.{1}.tmp' -f $path, [guid]::NewGuid().ToString('N')
    try {
        $stream = [System.IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($temp), [IO.FileMode]::CreateNew,
            [System.Security.AccessControl.FileSystemRights]'Write, ReadPermissions', [IO.FileShare]::None, 4096, [IO.FileOptions]::None, $security)
        try { $stream.Write($blob, 0, $blob.Length) } finally { $stream.Dispose() }
        Move-Item -LiteralPath $temp -Destination $path -Force
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}

function Read-HostSecretFile {
    [CmdletBinding()]
    [OutputType([byte[]])]
    param(
        [Parameter(Mandatory)][string]$StoreDirectory,
        [Parameter(Mandatory)][string]$Name
    )
    $path = Get-HostSecretPath -StoreDirectory $StoreDirectory -Name $Name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
    , (Unprotect-HostSecretBytes -Blob ([IO.File]::ReadAllBytes($path)) -Name $Name)
}

function Test-HostSecretPresent {
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][string]$StoreDirectory,
        [Parameter(Mandatory)][string]$Name
    )
    Test-Path -LiteralPath (Get-HostSecretPath -StoreDirectory $StoreDirectory -Name $Name) -PathType Leaf
}

function New-RunUserPassword {
    [CmdletBinding()]
    [OutputType([char[]])]
    param([ValidateRange(20, 127)][int]$Length = 40)
    $classes = @('ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnopqrstuvwxyz', '23456789', '!#%+-.:=?@_~')
    $alphabet = -join $classes
    while ($true) {
        $chars = [char[]]::new($Length)
        for ($i = 0; $i -lt $Length; $i++) {
            $chars[$i] = $alphabet[[System.Security.Cryptography.RandomNumberGenerator]::GetInt32($alphabet.Length)]
        }
        $hasAll = @($classes.Where({ $class = $_; @($chars.Where({ $class.Contains($_) })).Count -gt 0 })).Count -eq $classes.Count
        if ($hasAll) { return , $chars }
    }
}

function ConvertTo-SecureChars {
    [CmdletBinding()]
    [OutputType([securestring])]
    param([Parameter(Mandatory)][char[]]$Chars)
    $secure = [securestring]::new()
    foreach ($c in $Chars) { $secure.AppendChar($c) }
    $secure.MakeReadOnly()
    $secure
}

# ---------------------------------------------------------------------------- run user state + plan

function Get-RunUserAccount {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param([Parameter(Mandatory)][string]$Name)
    $user = Get-LocalUser -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $user) {
        return [pscustomobject]@{ Exists = $false; Name = $Name; Sid = $null; Enabled = $false; PasswordNeverExpires = $false; UserMayChangePassword = $true; AccountExpires = $null; Description = $null }
    }
    [pscustomobject]@{
        Exists                = $true
        Name                  = $user.Name
        Sid                   = $user.SID.Value
        Enabled               = [bool]$user.Enabled
        PasswordNeverExpires  = $null -eq $user.PasswordExpires
        UserMayChangePassword = [bool]$user.UserMayChangePassword
        AccountExpires        = $user.AccountExpires
        Description           = [string]$user.Description
    }
}

function Get-LocalGroupMemberSids {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([Parameter(Mandatory)][string]$GroupSid)
    try {
        @(Get-LocalGroupMember -SID $GroupSid -ErrorAction Stop | ForEach-Object { $_.SID.Value })
    } catch {
        try {
            $group = [Security.Principal.SecurityIdentifier]::new($GroupSid).Translate([Security.Principal.NTAccount]).Value.Split('\')[-1]
        } catch [System.Security.Principal.IdentityNotMappedException] {
            return @()
        }
        $adsi = [ADSI]"WinNT://./$group,group"
        @($adsi.Invoke('Members') | ForEach-Object {
                $bytes = $_.GetType().InvokeMember('objectSid', 'GetProperty', $null, $_, $null)
                [Security.Principal.SecurityIdentifier]::new([byte[]]$bytes, 0).Value
            })
    }
}

function Get-HiddenFromLogonValue {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Name)
    $key = Get-Item -LiteralPath $script:AqIsolation.UserListKey -ErrorAction SilentlyContinue
    if ($null -eq $key) { return $null }
    $key.GetValue($Name, $null)
}

function Get-AccountRightsSafe {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Sid)
    try {
        Initialize-IsolationNative
        $bytes = [byte[]]::new([Security.Principal.SecurityIdentifier]::new($Sid).BinaryLength)
        [Security.Principal.SecurityIdentifier]::new($Sid).GetBinaryForm($bytes, 0)
        , @([AQueenIsolation.AccountRights]::Enumerate($bytes))
    } catch {
        $null
    }
}

function Get-UserProfilePath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Sid)
    $profileRow = Get-CimInstance -ClassName Win32_UserProfile -Filter "SID='$Sid'" -ErrorAction SilentlyContinue
    if ($profileRow) { $profileRow.LocalPath } else { $null }
}

function New-RunUserPlan {
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)][pscustomobject]$State,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Description,
        [string[]]$DenyRights = $script:AqIsolation.DenyLogonRights,
        [switch]$Uninstall
    )
    $plan = [System.Collections.Generic.List[object]]::new()
    $account = $State.Account
    $who = if ($account.Exists) { "$Name ($($account.Sid))" } else { $Name }
    foreach ($violation in @(Get-OptionalValue $State 'IdentityViolations' @())) {
        $plan.Add((New-PlanItem -Kind 'IdentityGuard' -Target $who -Status 'Blocked' -Description "identity guard: $violation"))
    }
    if ($plan.Count -gt 0) { return $plan.ToArray() }

    if ($Uninstall) {
        if ($State.FirewallRulePresent) {
            $plan.Add((New-PlanItem -Kind 'Prerequisite' -Target $Name -Status 'Blocked' -Description 'the IMDS firewall rule still exists; run block-imds.ps1 -Revert first'))
        }
        $aclLeft = @(Get-OptionalValue $State 'ExplicitAcePaths' @())
        if ($aclLeft.Count -gt 0) {
            $plan.Add((New-PlanItem -Kind 'Prerequisite' -Target $Name -Status 'Blocked' -Description "explicit ACEs for the SID remain on $($aclLeft -join ', '); run set-fs-boundary.ps1 -Revert first (they become orphaned SIDs otherwise)"))
        }
        if ($account.Exists) {
            $plan.Add((New-PlanItem -Kind 'RevokeAllRights' -Target $who -Description 'remove every LSA user right assigned to the account (so no orphaned SID stays in local policy)' -Commands @('LsaRemoveAccountRights(<sid>, AllRights=TRUE)')))
        }
        if ($State.ProfilePath) {
            $plan.Add((New-PlanItem -Kind 'RemoveProfile' -Target $State.ProfilePath -Description 'delete the run user''s profile (Win32_UserProfile), including its own NuGet http cache' -Commands @("Get-CimInstance Win32_UserProfile -Filter `"SID='$($account.Sid)'`" | Remove-CimInstance")))
        }
        $plan.Add((New-PlanItem -Kind 'RemoveUser' -Target $who -Description 'delete the local account' -Status $(if ($account.Exists) { 'Change' } else { 'Present' }) -Commands @("Remove-LocalUser -Name '$Name'")))
        $plan.Add((New-PlanItem -Kind 'UnhideFromLogon' -Target "$($script:AqIsolation.UserListKey)\$Name" -Description 'remove the SpecialAccounts\UserList value' -Status $(if ($null -ne $State.HiddenValue) { 'Change' } else { 'Present' }) -Commands @("Remove-ItemProperty -Path '$($script:AqIsolation.UserListKey)' -Name '$Name'")))
        $plan.Add((New-PlanItem -Kind 'RemoveStoredPassword' -Target $State.SecretPath -Description 'delete the stored run-user password from the host-only store' -Status $(if ($State.SecretPresent) { 'Change' } else { 'Present' }) -Commands @("Remove-Item -LiteralPath '$($State.SecretPath)'")))
        return $plan.ToArray()
    }

    if (-not $State.StoreExists) {
        $plan.Add((New-PlanItem -Kind 'Prerequisite' -Target $State.StoreDirectory -Status 'Blocked' -Description 'the Phase 2 host-only store does not exist; run scripts/migrate-ledger-key.ps1 first (the password goes into that store)'))
    }

    if (-not $account.Exists) {
        $plan.Add((New-PlanItem -Kind 'CreateUser' -Target $Name -Reason 'ADR-0024 Option A' `
                    -Description 'create the local account with a random 40-char password; password never expires, user cannot change it; store the password DPAPI-encrypted in the host-only store' `
                    -Commands @("New-LocalUser -Name '$Name' -Password <random> -PasswordNeverExpires -UserMayNotChangePassword -AccountNeverExpires -Description '$Description'", "write $($State.SecretPath) (DPAPI CurrentUser, entropy '$($script:AqIsolation.EntropyPrefix)$($script:AqIsolation.PasswordSecretName)', ACL host only)")))
    } else {
        $plan.Add((New-PlanItem -Kind 'CreateUser' -Target $who -Status 'Present' -Description 'account exists'))
        $reset = -not $State.SecretPresent -or $State.CredentialValid -eq $false
        $why = if (-not $State.SecretPresent) { 'no stored password' } elseif ($State.CredentialValid -eq $false) { 'stored password does not log on' } else { '' }
        if ($reset) {
            $plan.Add((New-PlanItem -Kind 'ResetPassword' -Target $who -Reason $why -Description 'set a new random password and store it in the host-only store' -Commands @("Set-LocalUser -Name '$Name' -Password <random>", "write $($State.SecretPath)")))
        } elseif ($null -eq $State.CredentialValid) {
            $plan.Add((New-PlanItem -Kind 'Note' -Target $who -Status 'Note' -Description 'stored password present; not test-logged-on under -WhatIf'))
        } else {
            $plan.Add((New-PlanItem -Kind 'ResetPassword' -Target $who -Status 'Present' -Description 'stored password logs on'))
        }
        $flagsOk = $account.Enabled -and $account.PasswordNeverExpires -and -not $account.UserMayChangePassword
        $plan.Add((New-PlanItem -Kind 'SetAccountFlags' -Target $who -Status $(if ($flagsOk) { 'Present' } else { 'Change' }) `
                    -Description 'enabled; password never expires; user may not change password' `
                    -Commands @("Set-LocalUser -Name '$Name' -PasswordNeverExpires `$true -UserMayChangePassword `$false; Enable-LocalUser -Name '$Name'")))
    }

    $isUser = $account.Exists -and @($State.UsersGroupMembers) -contains $account.Sid
    $plan.Add((New-PlanItem -Kind 'AddToGroup' -Target "$who -> BUILTIN\Users" -Reason 'standard user; Users holds "Allow log on locally", which CreateProcessWithLogonW needs' `
                -Description 'member of Users only' -Status $(if ($isUser) { 'Present' } else { 'Change' }) `
                -Commands @("Add-LocalGroupMember -SID '$($script:AqIsolation.UsersGroupSid)' -Member '$Name'") -Data @{ GroupSid = $script:AqIsolation.UsersGroupSid }))

    foreach ($groupSid in $script:AqIsolation.PrivilegedGroupSids) {
        $members = @($State.PrivilegedMembers[$groupSid])
        if ($account.Exists -and $members -contains $account.Sid) {
            $plan.Add((New-PlanItem -Kind 'RemoveFromGroup' -Target "$who -> $groupSid" -Reason 'no admin or remote-logon rights' `
                        -Description "remove from privileged group $groupSid" -Commands @("Remove-LocalGroupMember -SID '$groupSid' -Member '$Name'") -Data @{ GroupSid = $groupSid }))
        }
    }
    $plan.Add((New-PlanItem -Kind 'Note' -Target $who -Status 'Note' -Description 'not a member of Administrators or any other privileged local group (checked: 544,547,551,555,556,559,562,573,578,580)'))

    $plan.Add((New-PlanItem -Kind 'HideFromLogon' -Target "$($script:AqIsolation.UserListKey)\$Name" -Reason 'hidden from the sign-in screen' `
                -Description 'DWORD 0' -Status $(if ($State.HiddenValue -eq 0) { 'Present' } else { 'Change' }) `
                -Commands @("New-ItemProperty -Path '$($script:AqIsolation.UserListKey)' -Name '$Name' -PropertyType DWord -Value 0 -Force")))

    foreach ($right in $DenyRights) {
        $known = $null -ne $State.Rights
        $has = $known -and @($State.Rights) -contains $right
        $note = if ($account.Exists -and -not $known) { ' (current rights unreadable without elevation; LsaAddAccountRights is idempotent)' } else { '' }
        $rightReason = switch ($right) {
            'SeDenyRemoteInteractiveLogonRight' { 'ADR-0024: no RDP' }
            'SeDenyBatchLogonRight' { 'ADR-0024: no batch logon, so no scheduled-task escape from the job' }
            'SeDenyNetworkLogonRight' { 'hardening beyond the ADR: no SMB/WinRM logon with this account' }
            'SeDenyServiceLogonRight' { 'hardening beyond the ADR: cannot run as a service' }
            default { 'requested deny right' }
        }
        $plan.Add((New-PlanItem -Kind 'GrantRight' -Target "$who : $right" -Reason $rightReason `
                    -Description "assign $right$note" -Status $(if ($has) { 'Present' } else { 'Change' }) `
                    -Commands @("LsaAddAccountRights(<sid>, '$right')") -Data @{ Right = $right }))
    }
    foreach ($right in $script:AqIsolation.ForbiddenRights) {
        if ($null -ne $State.Rights -and @($State.Rights) -contains $right) {
            $plan.Add((New-PlanItem -Kind 'RevokeRight' -Target "$who : $right" -Reason 'CreateProcessWithLogonW needs interactive logon' `
                        -Description "remove $right" -Commands @("LsaRemoveAccountRights(<sid>, '$right')") -Data @{ Right = $right }))
        }
    }
    $plan.ToArray()
}

# ---------------------------------------------------------------------------- filesystem boundary plan

function New-FsBoundaryPlan {
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)][hashtable]$Options,
        [Parameter(Mandatory)][hashtable]$States
    )
    $o = $Options
    $plan = [System.Collections.Generic.List[object]]::new()
    $run = { param($rightSet, $type, $inherit = 'Container') New-AceSpec -Sid $o.RunUserSid -Display $o.RunUserDisplay -Type $type -RightSet $rightSet -Inherit $inherit }
    $state = { param($p) if ($States.ContainsKey($p)) { $States[$p] } else { [pscustomobject]@{ Path = $p; Exists = $false; IsDirectory = $false; IsReparsePoint = $false; Protected = $false; Owner = $null; Aces = @(); Readable = $true } } }
    $samples = Get-OptionalValue $o 'PropagationSamples' @{}
    $secretDirs = @(@($o.DenyReadFiles) | Where-Object { $_ } | ForEach-Object { [IO.Path]::GetDirectoryName($_) } | Select-Object -Unique)
    $denyWrite = & $run 'DenyWrite' 'Deny'
    $addPropagation = {
        param($root, [bool]$revert)
        if ($samples.ContainsKey($root)) {
            $plan.Add((New-PropagationItem -Path $root -Spec $denyWrite -RootState (& $state $root) -Samples @($samples[$root]) -Revert:$revert))
        }
    }

    foreach ($violation in @(Get-OptionalValue $o 'IdentityViolations' @())) {
        $plan.Add((New-PlanItem -Kind 'IdentityGuard' -Target $o.RunUserDisplay -Status 'Blocked' -Description "identity guard: $violation"))
    }
    if ($plan.Count -gt 0) { return $plan.ToArray() }

    if ($o.Revert) {
        $plan.Add((New-AceRemoveItem -Path $o.GitRoot -Sid $o.RunUserSid -Display $o.RunUserDisplay -State (& $state $o.GitRoot) -DenyOnly -Reason 'undo the D:\Git deny-write'))
        $plan.Add((New-StrandedGrantItem -Path $o.GitRoot -Sid $o.RunUserSid -Display $o.RunUserDisplay -State (& $state $o.GitRoot)))
        & $addPropagation $o.GitRoot $true
        foreach ($p in @($o.LegacyDenyDirs) + $secretDirs + @($o.DenyReadFiles)) {
            $plan.Add((New-AceRemoveItem -Path $p -Sid $o.RunUserSid -Display $o.RunUserDisplay -State (& $state $p) -Reason 'undo interim deny'))
        }
        foreach ($p in @($o.ScratchRunDirs)) {
            $plan.Add((New-AceRemoveItem -Path $p -Sid $o.RunUserSid -Display $o.RunUserDisplay -State (& $state $p) -Reason 'leftover per-run grant'))
        }
        $plan.Add((New-AceRemoveItem -Path $o.RunCacheRoot -Sid $o.RunUserSid -Display $o.RunUserDisplay -State (& $state $o.RunCacheRoot) -Reason 'run user loses read on the run package cache'))
        $scratch = & $state $o.ScratchRoot
        if ($scratch.Exists) {
            if ($o.ScratchRootEmpty) {
                $plan.Add((New-PlanItem -Kind 'RemoveEmptyDirectory' -Target $o.ScratchRoot -Description 'remove the empty scratch root' -Commands @("Remove-Item -LiteralPath `"$($o.ScratchRoot)`"")))
            } else {
                $plan.Add((New-PlanItem -Kind 'Note' -Target $o.ScratchRoot -Status 'Note' -Description 'scratch root not empty; left in place (delete leftover run dirs by hand)'))
            }
        }
        foreach ($p in @($o.HostOnlyDirs) + @($o.RunCacheRoot)) {
            $plan.Add((New-PlanItem -Kind 'Note' -Target $p -Status 'Note' -Description 'left in place: host-only data/cache dir; it grants the run user nothing after revert'))
        }
        return $plan.ToArray()
    }

    if (-not $o.RunUserExists) {
        $plan.Add((New-PlanItem -Kind 'Prerequisite' -Target $o.RunUserDisplay -Status 'Blocked' -Description 'run user does not exist; run new-run-user.ps1 first (ACEs need its SID)'))
    }

    $gitState = & $state $o.GitRoot
    if (-not $gitState.Exists -or -not $gitState.IsDirectory) {
        $plan.Add((New-PlanItem -Kind 'Prerequisite' -Target $o.GitRoot -Status 'Blocked' -Description 'git root does not exist'))
    } else {
        $plan.Add((New-AceAddItem -Path $o.GitRoot -Spec $denyWrite -State $gitState `
                    -Reason 'ADR-0024 D4 / owner decision 1: the FS boundary is D:\Git only (owner decision 2026-10-28; the rest of the volume is an accepted risk); run-user-only deny, the Authenticated Users ACE is never modified; propagates to every child (can take minutes)'))
        & $addPropagation $o.GitRoot $false
    }

    foreach ($p in $o.HostOnlyDirs) {
        $s = & $state $p
        $plan.Add((New-DirectoryItem -Path $p -State $s -Reason 'host-only run tree / memory (owner decision 3; the data move itself is a separate offline step)'))
        $plan.Add((New-ProtectItem -Path $p -Specs @(New-AceSpec -Sid $o.HostSid -Display $o.HostDisplay -Type Allow -RightSet FullControl) -State $s -Reason 'ADR-0024 D4: run identity gets none'))
    }

    foreach ($p in $o.LegacyDenyDirs) {
        $s = & $state $p
        if (-not $s.Exists) { continue }
        $plan.Add((New-AceAddItem -Path $p -Spec (& $run 'FullControl' 'Deny') -State $s -Reason 'interim: the live repo-relative runs/ or memory/ stays unreachable until the offline move'))
    }

    foreach ($dir in $secretDirs) {
        $present = @(@($o.DenyReadFiles).Where({ $_ -and [IO.Path]::GetDirectoryName($_) -eq $dir -and (& $state $_).Exists }))
        if ($present.Count -eq 0) { continue }
        $plan.Add((New-AceAddItem -Path $dir -Spec (& $run 'FullControl' 'Deny' 'FilesOnly') -State (& $state $dir) `
                    -Reason "ADR-0024 D4: no read on secrets ($((($present | ForEach-Object { [IO.Path]::GetFileName($_) }) -join ', '))). On the parent, files only, so a file replaced on save still inherits it; denies every file directly in this folder"))
    }

    $cacheState = & $state $o.RunCacheRoot
    $plan.Add((New-DirectoryItem -Path $o.RunCacheRoot -State $cacheState -Reason 'host-owned root for the run package cache'))
    $cacheSpecs = @(
        (New-AceSpec -Sid $script:AqIsolation.SystemSid -Display 'NT AUTHORITY\SYSTEM' -Type Allow -RightSet FullControl),
        (New-AceSpec -Sid $script:AqIsolation.AdministratorsSid -Display 'BUILTIN\Administrators' -Type Allow -RightSet FullControl),
        (New-AceSpec -Sid $o.HostSid -Display $o.HostDisplay -Type Allow -RightSet FullControl),
        (& $run 'ReadExecute' 'Allow')
    )
    $plan.Add((New-ProtectItem -Path $o.RunCacheRoot -Specs $cacheSpecs -State $cacheState -Reason 'owner decision 2: host populates by pre-restore; run user reads only, so cross-run cache poisoning is closed'))
    $plan.Add((New-DirectoryItem -Path $o.RunNuGetPackages -State (& $state $o.RunNuGetPackages) -Reason 'NUGET_PACKAGES for run commands; inherits the cache root ACL'))

    $scratchState = & $state $o.ScratchRoot
    $plan.Add((New-DirectoryItem -Path $o.ScratchRoot -State $scratchState -Reason 'per-run working dirs live here; it inherits the D:\Git deny, each run dir gets its own explicit allow'))
    if (-not $o.ScratchUnderGitRoot) {
        $plan.Add((New-PlanItem -Kind 'Note' -Target $o.ScratchRoot -Status 'Note' -Description 'scratch root is outside the git root, so the spike will not exercise explicit-allow-beats-inherited-deny'))
    }
    $plan.ToArray()
}

function New-RunScratchGrantPlan {
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)][string]$RunDir,
        [Parameter(Mandatory)][string]$RunUserSid,
        [Parameter(Mandatory)][string]$RunUserDisplay,
        [hashtable]$States = @{}
    )
    $missing = { param($p) if ($States.ContainsKey($p)) { $States[$p] } else { [pscustomobject]@{ Path = $p; Exists = $false; IsDirectory = $false; IsReparsePoint = $false; Protected = $false; Owner = $null; Aces = @(); Readable = $true } } }
    $gitDir = Join-Path $RunDir '.git'
    @(
        (New-DirectoryItem -Path $RunDir -State (& $missing $RunDir) -Reason 'per-run working dir, created by the host'),
        (New-AceAddItem -Path $RunDir -Spec (New-AceSpec -Sid $RunUserSid -Display $RunUserDisplay -Type Allow -RightSet Modify) -State (& $missing $RunDir) -Reason 'explicit allow on the run dir beats the inherited D:\Git deny; Modify has no DC/WDAC/WO'),
        (New-DirectoryItem -Path $gitDir -State (& $missing $gitDir) -Reason 'stand-in for the clone''s .git'),
        (New-AceAddItem -Path $gitDir -Spec (New-AceSpec -Sid $RunUserSid -Display $RunUserDisplay -Type Deny -RightSet DenyWrite) -State (& $missing $gitDir) -Reason 'ADR-0024 D4: .git read-only to the run user (no planted hooks, fsmonitor, filters); nearer than the run-dir allow, so it wins')
    )
}

# ---------------------------------------------------------------------------- firewall plan

function New-ImdsRuleSddl {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][string]$Sid)
    if ($Sid -notmatch '^S-1-[0-9-]+$') { throw [System.ArgumentException]::new("Not a SID: '$Sid'.") }
    "D:(A;;CC;;;$Sid)"
}

function Get-ImdsRuleState {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param([Parameter(Mandatory)][string]$RuleName)
    $rule = Get-NetFirewallRule -Name $RuleName -ErrorAction SilentlyContinue
    if ($null -eq $rule) { return [pscustomobject]@{ Exists = $false; RemoteAddress = @(); LocalUser = $null; Direction = $null; Action = $null; Enabled = $false } }
    [pscustomobject]@{
        Exists        = $true
        RemoteAddress = @(($rule | Get-NetFirewallAddressFilter).RemoteAddress)
        LocalUser     = ($rule | Get-NetFirewallSecurityFilter).LocalUser
        Direction     = "$($rule.Direction)"
        Action        = "$($rule.Action)"
        Enabled       = "$($rule.Enabled)" -eq 'True'
    }
}

function New-ImdsRulePlan {
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)][pscustomobject]$Account,
        [Parameter(Mandatory)][pscustomobject]$Rule,
        [Parameter(Mandatory)][string]$RuleName,
        [Parameter(Mandatory)][string[]]$RemoteAddress,
        [AllowEmptyCollection()][string[]]$IdentityViolations = @(),
        [switch]$Revert
    )
    if ($IdentityViolations.Count -gt 0) {
        return @($IdentityViolations | ForEach-Object { New-PlanItem -Kind 'IdentityGuard' -Target $Account.Name -Status 'Blocked' -Description "identity guard: $_" })
    }
    if ($Revert) {
        return New-PlanItem -Kind 'RemoveRule' -Target $RuleName -Description 'remove the firewall rule' -Status $(if ($Rule.Exists) { 'Change' } else { 'Present' }) -Commands @("Remove-NetFirewallRule -Name '$RuleName'")
    }
    if (-not $Account.Exists) {
        $sddl = 'D:(A;;CC;;;<SID of run user>)'
        $blocked = New-PlanItem -Kind 'Prerequisite' -Target $Account.Name -Status 'Blocked' -Description 'run user does not exist; run new-run-user.ps1 first (the rule is scoped to its SID)'
    } else {
        $sddl = New-ImdsRuleSddl -Sid $Account.Sid
        $blocked = $null
    }
    $addresses = ($RemoteAddress | ForEach-Object { "'$_'" }) -join ','
    $command = "New-NetFirewallRule -Name '$RuleName' -DisplayName 'AQueen run user: block Azure IMDS' -Group '$($script:AqIsolation.FirewallGroup)' -Direction Outbound -Action Block -RemoteAddress $addresses -LocalUser '$sddl' -Profile Any -Enabled True"
    $matches_ = $Rule.Exists -and $Rule.Direction -eq 'Outbound' -and $Rule.Action -eq 'Block' -and $Rule.Enabled -and $Rule.LocalUser -eq $sddl -and
        (@(Compare-Object @($Rule.RemoteAddress) @($RemoteAddress)).Count -eq 0)
    $kind = if ($Rule.Exists -and -not $matches_) { 'ReplaceRule' } else { 'CreateRule' }
    $description = if ($kind -eq 'ReplaceRule') { 'rule exists but differs; remove and recreate' } else { "outbound block to $($RemoteAddress -join ', ') for the run user's SID only" }
    $commands = if ($kind -eq 'ReplaceRule') { @("Remove-NetFirewallRule -Name '$RuleName'", $command) } else { @($command) }
    $item = New-PlanItem -Kind $kind -Target $RuleName -Description $description -Reason 'ADR-0024: no managed-identity token for run code if this ever runs on an Azure VM' `
        -Status $(if ($matches_) { 'Present' } else { 'Change' }) -Commands $commands `
        -Data @{ Sddl = $sddl; RemoteAddress = $RemoteAddress }
    @($blocked, $item).Where({ $null -ne $_ })
}

# ---------------------------------------------------------------------------- spike: env, command lines, fixture, verdicts

function Get-SpikeDenyWriteDirs {
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)][ValidateScript({ Assert-IsolationRootSyntax -Path $_ })][string]$GitRoot,
        [Parameter(Mandatory)][string]$SiblingRepo,
        [Parameter(Mandatory)][string]$ScratchRoot,
        [Parameter(Mandatory)][string]$AQueenProjectDir
    )
    @($GitRoot, $SiblingRepo, $AQueenProjectDir, $ScratchRoot) |
        Where-Object { $_ } | Select-Object -Unique
}

function ConvertFrom-SetOutput {
    [CmdletBinding()]
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param([Parameter(Mandatory)][AllowEmptyString()][AllowEmptyCollection()][string[]]$Lines)
    $result = [ordered]@{}
    foreach ($line in $Lines) {
        if ([string]::IsNullOrEmpty($line) -or $line.StartsWith('=')) { continue }
        $at = $line.IndexOf('=')
        if ($at -lt 1) { continue }
        $result[$line.Substring(0, $at)] = $line.Substring($at + 1)
    }
    $result
}

function New-RunUserEnvironment {
    [CmdletBinding()]
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary]$ProfileEnvironment,
        [Parameter(Mandatory)][System.Collections.IDictionary]$MachineEnvironment,
        [Parameter(Mandatory)][string]$RunDir,
        [Parameter(Mandatory)][string]$NuGetPackages,
        [Parameter(Mandatory)][string]$DotnetDir
    )
    $userKeys = @('APPDATA', 'HOMEDRIVE', 'HOMEPATH', 'LOCALAPPDATA', 'USERDOMAIN', 'USERNAME', 'USERPROFILE')
    $machineKeys = @('ALLUSERSPROFILE', 'CommonProgramFiles', 'CommonProgramFiles(x86)', 'CommonProgramW6432', 'COMPUTERNAME', 'ComSpec',
        'NUMBER_OF_PROCESSORS', 'OS', 'PATHEXT', 'PROCESSOR_ARCHITECTURE', 'PROCESSOR_IDENTIFIER', 'PROCESSOR_LEVEL', 'PROCESSOR_REVISION',
        'ProgramData', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432', 'PUBLIC', 'SystemDrive', 'SystemRoot', 'windir')
    $find = { param($dict, $key) foreach ($k in $dict.Keys) { if ([string]::Equals($k, $key, [StringComparison]::OrdinalIgnoreCase)) { return $dict[$k] } } $null }

    $env = [ordered]@{}
    foreach ($key in $userKeys) {
        $value = & $find $ProfileEnvironment $key
        if ($null -ne $value) { $env[$key] = $value }
    }
    foreach ($key in $machineKeys) {
        $value = & $find $ProfileEnvironment $key
        if ($null -eq $value) { $value = & $find $MachineEnvironment $key }
        if ($null -ne $value) { $env[$key] = $value }
    }
    $systemRoot = if ($env.Contains('SystemRoot')) { $env['SystemRoot'] } else { 'C:\Windows' }
    $scratch = Join-Path $RunDir '.scratch'
    $env['PATH'] = @($DotnetDir, "$systemRoot\System32", $systemRoot, "$systemRoot\System32\Wbem", "$systemRoot\System32\WindowsPowerShell\v1.0") -join ';'
    $env['TEMP'] = Join-Path $scratch 'tmp'
    $env['TMP'] = Join-Path $scratch 'tmp'
    $env['DOTNET_CLI_HOME'] = Join-Path $scratch 'dotnet-home'
    $env['NUGET_PACKAGES'] = $NuGetPackages
    $env['DOTNET_NOLOGO'] = '1'
    $env['DOTNET_SKIP_FIRST_TIME_EXPERIENCE'] = '1'
    $env['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $env['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $env['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = 'false'
    $env['MSBUILDDISABLENODEREUSE'] = '1'
    $env['DOTNET_CLI_USE_MSBUILD_SERVER'] = '0'
    $env['UseSharedCompilation'] = 'false'
    $env
}

function ConvertTo-EnvironmentBlock {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][System.Collections.IDictionary]$Environment)
    $keys = [string[]]@($Environment.Keys)
    [Array]::Sort($keys, [StringComparer]::OrdinalIgnoreCase)
    $builder = [System.Text.StringBuilder]::new()
    foreach ($key in $keys) {
        $value = [string]$Environment[$key]
        if ($key.Contains('=') -or $key.Contains("`0") -or $value.Contains("`0")) { throw [System.ArgumentException]::new("Invalid environment entry '$key'.") }
        [void]$builder.Append($key).Append('=').Append($value).Append("`0")
    }
    $builder.ToString()
}

function ConvertTo-QuotedArgument {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Value)
    if ($Value.Contains('"')) { throw [System.ArgumentException]::new("Arguments with a double quote are not supported: $Value") }
    if ($Value -eq '' -or $Value -match '[\s&|<>^]') {
        $trailing = if ($Value.EndsWith('\')) { '\' } else { '' }
        return '"' + $Value + $trailing + '"'
    }
    $Value
}

function Format-CmdRedirectCommandLine {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$ComSpec,
        [Parameter(Mandatory)][string]$Executable,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$ArgumentList,
        [Parameter(Mandatory)][string]$LogPath
    )
    $inner = (@((ConvertTo-QuotedArgument $Executable) ) + @($ArgumentList | ForEach-Object { ConvertTo-QuotedArgument $_ })) -join ' '
    '{0} /d /s /c "{1} > {2} 2>&1"' -f (ConvertTo-QuotedArgument $ComSpec), $inner, (ConvertTo-QuotedArgument $LogPath)
}

function Format-CommandLine {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$Executable,
        [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$ArgumentList
    )
    (@((ConvertTo-QuotedArgument $Executable)) + @($ArgumentList | ForEach-Object { ConvertTo-QuotedArgument $_ })) -join ' '
}

function Get-SpikeFixtureFiles {
    [CmdletBinding()]
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param(
        [ValidateNotNullOrEmpty()][string]$TargetFramework = 'net10.0',
        [string]$ExtraPackage = ''
    )
    $extra = if ($ExtraPackage) {
        $id, $version = $ExtraPackage -split '/', 2
        "`n    <PackageReference Include=`"$id`" Version=`"$version`" />"
    } else { '' }
    [ordered]@{
        'Directory.Build.props'             = "<Project>`n  <PropertyGroup>`n    <EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries>`n    <EnableSourceLink>false</EnableSourceLink>`n    <NuGetAudit>false</NuGetAudit>`n  </PropertyGroup>`n</Project>`n"
        'Directory.Build.targets'           = "<Project />`n"
        'Directory.Packages.props'          = "<Project>`n  <PropertyGroup>`n    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>`n  </PropertyGroup>`n</Project>`n"
        'nuget.config'                      = "<?xml version=`"1.0`" encoding=`"utf-8`"?>`n<configuration>`n  <packageSources>`n    <clear />`n    <add key=`"nuget.org`" value=`"https://api.nuget.org/v3/index.json`" />`n  </packageSources>`n</configuration>`n"
        'Fixture.Tests\Fixture.Tests.csproj' = "<Project Sdk=`"Microsoft.NET.Sdk`">`n  <PropertyGroup>`n    <TargetFramework>$TargetFramework</TargetFramework>`n    <Nullable>enable</Nullable>`n    <IsPackable>false</IsPackable>`n  </PropertyGroup>`n  <ItemGroup>`n    <PackageReference Include=`"Microsoft.NET.Test.Sdk`" Version=`"18.0.1`" />`n    <PackageReference Include=`"MSTest.TestAdapter`" Version=`"4.1.0`" />`n    <PackageReference Include=`"MSTest.TestFramework`" Version=`"4.1.0`" />$extra`n  </ItemGroup>`n</Project>`n"
        'Fixture.Tests\Adder.cs'            = "namespace Fixture.Tests;`n`npublic static class Adder`n{`n    public static int Add(int a, int b) => a + b;`n}`n"
        'Fixture.Tests\AdderTests.cs'       = "namespace Fixture.Tests;`n`n[TestClass]`npublic sealed class AdderTests`n{`n    [TestMethod]`n    public void Add_TwoAndThree_IsFive()`n    {`n        Assert.AreEqual(5, Adder.Add(2, 3));`n    }`n}`n"
        '.git\HEAD'                         = "ref: refs/heads/main`n"
        '.git\config'                       = "[core]`n`trepositoryformatversion = 0`n`tbare = false`n"
    }
}

function Get-MedianValue {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyCollection()][double[]]$Values)
    if ($Values.Count -eq 0) { return $null }
    $sorted = [double[]]($Values | Sort-Object)
    $mid = [int][math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { $sorted[$mid] } else { ($sorted[$mid - 1] + $sorted[$mid]) / 2 }
}

function Get-SpikeVerdicts {
    [CmdletBinding()]
    [OutputType([pscustomobject[]])]
    param(
        [Parameter(Mandatory)][hashtable]$Launches,
        [AllowNull()][pscustomobject]$Probe,
        [Parameter(Mandatory)][hashtable]$Context
    )
    $rows = [System.Collections.Generic.List[object]]::new()
    $add = { param($group, $check, $expected, $observed, $result) $rows.Add([pscustomobject]@{ Group = $group; Check = $check; Expected = $expected; Observed = "$observed"; Result = $result }) }

    $ordered = @('ProfileEnv', 'Probe', 'Build', 'Test', 'BuildMissingPackage').Where({ $Launches.ContainsKey($_) })
    foreach ($name in $ordered) {
        $l = $Launches[$name]
        $obs = if ($l.Started) { 'started' } else { "Win32 error $($l.Win32Error)" }
        & $add 'launch' "$name : CreateProcessWithLogonW as run user" 'started' $obs $(if ($l.Started) { 'PASS' } else { 'FAIL' })
        if ($l.Started) {
            $terminated = [bool](Get-OptionalValue $l 'TerminatedUnassigned' $false)
            $jobObs = if ($l.AssignedToJob) { 'assigned' } else { "AssignProcessToJobObject error $($l.AssignError)$(if ($terminated) { ' (terminated before resume)' })" }
            & $add 'spike' "$name : logon child accepts the host's kill-on-close job" 'assigned' $jobObs $(if ($l.AssignedToJob) { 'PASS' } else { 'FAIL' })
        }
    }
    $started = @($ordered.Where({ $Launches[$_].Started }))
    if ($started.Count -gt 0) {
        $dllInit = @($started.Where({ $Launches[$_].ExitCode -eq -1073741502 }))
        $obs = if ($dllInit.Count -eq 0) { 'no 0xC0000142' } else { "0xC0000142 in: $($dllInit -join ', ')" }
        & $add 'spike' 'desktop/window-station access for the logon child (lpDesktop NULL)' 'no 0xC0000142' $obs $(if ($dllInit.Count -eq 0) { 'PASS' } else { 'FAIL' })
    }
    $maxLen = (@($Launches.Values | ForEach-Object { [int]$_.CommandLineLength }) | Measure-Object -Maximum).Maximum
    & $add 'spike' 'longest command line vs the 1024-char cap' "<= $($script:AqIsolation.CommandLineCap)" $maxLen $(if ($maxLen -le $script:AqIsolation.CommandLineCap) { 'PASS' } else { 'FAIL' })
    if ($Launches.ContainsKey('ProfileEnv')) {
        & $add 'spike' 'logon+create latency, first launch (profile load)' 'measure' ("{0} ms" -f $Launches['ProfileEnv'].LogonMs) 'INFO'
    }
    $later = @($ordered.Where({ $_ -ne 'ProfileEnv' }) | ForEach-Object { [double]$Launches[$_].LogonMs })
    if ($later.Count -gt 0) {
        & $add 'spike' 'logon+create latency, later launches (median)' 'measure' ("{0} ms" -f (Get-MedianValue $later)) 'INFO'
    }
    if ($Launches.ContainsKey('Build') -and $Launches['Build'].Started) {
        $b = $Launches['Build']
        & $add 'spike' 'build: processes in job / still alive at root exit (killed on close)' 'measure' ("{0} / {1}" -f $b.JobTotalProcesses, $b.JobActiveProcessesAtExit) 'INFO'
        & $add 'spike' 'build wall time as run user' 'measure' ("{0} ms" -f $b.ElapsedMs) 'INFO'
    }

    if ($null -eq $Probe) {
        & $add 'probe' 'probe result file' 'written' 'missing' 'FAIL'
    } else {
        $identityOk = [string]::Equals($Probe.sid, $Context.RunUserSid, [StringComparison]::OrdinalIgnoreCase)
        & $add 'probe' 'probes ran as the run user' $Context.RunUserSid $Probe.sid $(if ($identityOk) { 'PASS' } else { 'FAIL' })
        if ($Context.ContainsKey('ProfileUserProfile')) {
            $own = -not [string]::Equals($Context.ProfileUserProfile, $Context.OwnerProfile, [StringComparison]::OrdinalIgnoreCase)
            & $add 'probe' 'run user got its own profile (USERPROFILE)' "not $($Context.OwnerProfile)" $Context.ProfileUserProfile $(if ($own) { 'PASS' } else { 'FAIL' })
        }
        foreach ($p in @($Probe.probes)) {
            $result = if ($p.expect -eq 'Info') { 'INFO' }
            elseif ($p.observed -eq $p.expect) { 'PASS' }
            elseif ($p.group -eq 'network' -and $p.observed -eq 'Unreachable') { 'INFO' }
            elseif ($p.observed -eq 'NotFound') { 'INCONCLUSIVE' }
            else { 'FAIL' }
            & $add $p.group "$($p.name) : $($p.target)" $p.expect $p.observed $result
        }
    }

    foreach ($pair in @(@('Build', 'offline build from the run cache (--source <empty dir>)'), @('Test', 'offline test (--no-build)'))) {
        if ($Launches.ContainsKey($pair[0]) -and $Launches[$pair[0]].Started) {
            $l = $Launches[$pair[0]]
            $ok = -not $l.TimedOut -and $l.ExitCode -eq 0
            & $add 'offline' $pair[1] 'exit 0' $(if ($l.TimedOut) { 'timed out' } else { "exit $($l.ExitCode)" }) $(if ($ok) { 'PASS' } else { 'FAIL' })
        }
    }
    if ($Launches.ContainsKey('BuildMissingPackage') -and $Launches['BuildMissingPackage'].Started) {
        $l = $Launches['BuildMissingPackage']
        $nu = [bool]($Context.MissingPackageLog -match 'NU110[123]')
        $ok = -not $l.TimedOut -and $l.ExitCode -ne 0 -and $nu
        & $add 'offline' 'package added mid-run fails offline, no online fallback (decision 2)' 'exit != 0 + NU1101' ("exit {0}{1}" -f $l.ExitCode, $(if ($nu) { ' + NU110x' } else { ', no NU110x' })) $(if ($ok) { 'PASS' } else { 'FAIL' })
    }
    if ($Context.ContainsKey('RestoreBeforeFirstLaunch')) {
        & $add 'offline' 'host pre-restore finished before the first run-user action' 'true' $Context.RestoreBeforeFirstLaunch $(if ($Context.RestoreBeforeFirstLaunch) { 'PASS' } else { 'FAIL' })
    }
    if ($Context.ContainsKey('HostImds')) {
        & $add 'probe' "host (owner) connect to IMDS: rule is user-scoped" 'not Denied' $Context.HostImds $(if ($Context.HostImds -ne 'Denied') { 'INFO' } else { 'FAIL' })
    }
    $rows.ToArray()
}

function Format-SpikeTable {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Rows)
    $w = @{
        Result   = [math]::Max(6, (@($Rows | ForEach-Object { $_.Result.Length }) + 0 | Measure-Object -Maximum).Maximum)
        Group    = [math]::Max(5, (@($Rows | ForEach-Object { $_.Group.Length }) + 0 | Measure-Object -Maximum).Maximum)
        Check    = [math]::Min(90, [math]::Max(5, (@($Rows | ForEach-Object { $_.Check.Length }) + 0 | Measure-Object -Maximum).Maximum))
        Expected = [math]::Min(30, [math]::Max(8, (@($Rows | ForEach-Object { $_.Expected.Length }) + 0 | Measure-Object -Maximum).Maximum))
    }
    $fmt = "{0,-$($w.Result)}  {1,-$($w.Group)}  {2,-$($w.Check)}  {3,-$($w.Expected)}  {4}"
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add(($fmt -f 'RESULT', 'GROUP', 'CHECK', 'EXPECTED', 'OBSERVED'))
    foreach ($r in $Rows) {
        $check = if ($r.Check.Length -gt $w.Check) { $r.Check.Substring(0, $w.Check - 3) + '...' } else { $r.Check }
        $lines.Add(($fmt -f $r.Result, $r.Group, $check, $r.Expected, $r.Observed))
    }
    $fail = @($Rows.Where({ $_.Result -in 'FAIL', 'INCONCLUSIVE' })).Count
    $pass = @($Rows.Where({ $_.Result -eq 'PASS' })).Count
    $lines.Add(("Overall: {0}  ({1} PASS, {2} FAIL/INCONCLUSIVE, {3} INFO)" -f $(if ($fail -eq 0) { 'PASS' } else { 'FAIL' }), $pass, $fail, @($Rows.Where({ $_.Result -eq 'INFO' })).Count))
    $lines.ToArray()
}

. (Join-Path $PSScriptRoot 'IsolationNative.ps1')
