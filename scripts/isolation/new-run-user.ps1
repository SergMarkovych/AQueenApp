#Requires -Version 7.0
<#
.SYNOPSIS
    Creates (or with -Uninstall removes) the hidden low-privilege local account that runs
    agent-executed code (ADR-0024 Option A, AB#845 Phase 3). Owner-run, elevated, once.

.DESCRIPTION
    Idempotent. It reads the current state, prints every change it would make, and then
    applies each one behind ShouldProcess. ConfirmImpact is High, so each change prompts
    unless you pass -Confirm:$false. That prompt is the execution-time confirmation from
    owner decision 1.

    Ensures:
      - local account '<Name>' exists, enabled, with a random 40-char password that never
        expires and that the user cannot change;
      - the password is stored DPAPI-encrypted (CurrentUser) in the Phase 2 host-only store
        (%LOCALAPPDATA%\AQueen\secrets\AQUEEN_RUN_USER_PASSWORD.dpapi), in the same format as
        DpapiHostSecretStore. It is never printed;
      - member of BUILTIN\Users only. Removed from Administrators and the other privileged
        local groups;
      - hidden from the sign-in screen (Winlogon\SpecialAccounts\UserList = 0);
      - denied RDP, batch (scheduled tasks), network and service logon. It keeps "log on
        locally" through Users, which CreateProcessWithLogonW needs.

    When the account exists but the store has no password, or the stored password does not
    log on, it sets a new one. Under -WhatIf nothing is changed and no test logon happens.

    -Uninstall reverses this in order: the user rights, the profile, the account, the
    UserList value, and the stored password. It is BLOCKED while the IMDS firewall rule
    exists or while <GitRoot> still carries an explicit ACE for the SID: run
    block-imds.ps1 -Revert and set-fs-boundary.ps1 -Revert first, while the SID resolves.

    Identity guard (apply and -Uninstall): the plan is BLOCKED unless the account's SID is a
    user SID (S-1-5-21-...), is not you, is not in Administrators, and an existing account's
    Description is the AQueen marker. So `-Name <you>` or `-Name Administrator` can never be
    modified or deleted by this script.

    Must run from YOUR OWN elevated shell (split-token admin). The password store is your
    DPAPI CurrentUser scope, so an elevated shell of a different admin account would write
    the password where the host cannot read it.

.EXAMPLE
    ./scripts/isolation/new-run-user.ps1 -WhatIf

.EXAMPLE
    ./scripts/isolation/new-run-user.ps1

.EXAMPLE
    ./scripts/isolation/new-run-user.ps1 -Uninstall
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [ValidatePattern('^[A-Za-z][A-Za-z0-9_-]{0,19}$')]
    [string]$Name = 'aqueen-run',

    [ValidateNotNullOrEmpty()]
    [string]$SecretStoreDirectory,

    [string[]]$DenyRights,

    [ValidateNotNullOrEmpty()]
    [ValidateScript({ $_ -match '^[A-Za-z]:\\(?!\\)[^:*?"<>|]+$' -and $_ -notmatch '(^|[\\/])\.\.([\\/]|$)' }, ErrorMessage = "-GitRoot '{0}' must be an absolute path on a local drive, like D:\Git. UNC (\\server\share), device paths (\\?\, \\.\), relative paths, volume roots (D:\) and '..' segments are rejected.")]
    [string]$GitRoot = 'D:\Git',

    [switch]$Uninstall,

    [switch]$PassThru
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'IsolationCommon.ps1')
Assert-IsolationLocalRoot -Path $GitRoot -Cmdlet $PSCmdlet

$defaults = Get-IsolationDefaults
if (-not $SecretStoreDirectory) { $SecretStoreDirectory = $defaults.SecretStoreDirectory }
if (-not $DenyRights) { $DenyRights = $script:AqIsolation.DenyLogonRights }
$description = $script:AqIsolation.RunUserDescription
$secretName = $script:AqIsolation.PasswordSecretName
$hostIdentity = Get-CurrentIdentity

if (-not $WhatIfPreference) {
    Assert-CanApply -Cmdlet $PSCmdlet -Reason 'creating a local account, local policy and HKLM changes'
}

function Get-RunUserState {
    $account = Get-RunUserAccount -Name $Name
    $violations = @(Get-RunIdentityViolations -Name $Name -Sid $account.Sid -AccountExists $account.Exists -Description $account.Description `
            -CurrentUserSid $hostIdentity.Sid -CurrentUserName $hostIdentity.Name -AdministratorSids (Get-AdministratorSids) -ExpectedDescription $description)
    $aclLeft = @()
    if ($account.Exists) {
        $aclLeft = @(@($GitRoot) | Where-Object {
                $p = $_
                @((Get-PathAccessState -Path $p).Aces.Where({ -not $_.IsInherited -and $_.Sid -eq $account.Sid })).Count -gt 0
            })
    }
    $privileged = @{}
    foreach ($groupSid in $script:AqIsolation.PrivilegedGroupSids) {
        $privileged[$groupSid] = if ($account.Exists) { @(Get-LocalGroupMemberSids -GroupSid $groupSid) } else { @() }
    }
    $secretPath = Get-HostSecretPath -StoreDirectory $SecretStoreDirectory -Name $secretName
    $secretPresent = Test-HostSecretPresent -StoreDirectory $SecretStoreDirectory -Name $secretName
    $credentialValid = $null
    if ($account.Exists -and $secretPresent -and $violations.Count -eq 0 -and -not $WhatIfPreference -and -not $Uninstall) {
        Initialize-IsolationNative
        $passwordBytes = Read-HostSecretFile -StoreDirectory $SecretStoreDirectory -Name $secretName
        $chars = [Text.Encoding]::UTF8.GetChars($passwordBytes)
        try {
            $credentialValid = [AQueenIsolation.RunAsUser]::TestCredential($Name, '.', (ConvertTo-SecureChars $chars)) -eq 0
        } finally {
            [Array]::Clear($chars, 0, $chars.Length)
            [Array]::Clear($passwordBytes, 0, $passwordBytes.Length)
        }
    }
    [pscustomobject]@{
        IdentityViolations  = $violations
        ExplicitAcePaths    = $aclLeft
        Account             = $account
        UsersGroupMembers   = if ($account.Exists) { @(Get-LocalGroupMemberSids -GroupSid $script:AqIsolation.UsersGroupSid) } else { @() }
        PrivilegedMembers   = $privileged
        HiddenValue         = Get-HiddenFromLogonValue -Name $Name
        Rights              = if ($account.Exists) { Get-AccountRightsSafe -Sid $account.Sid } else { @() }
        StoreDirectory      = $SecretStoreDirectory
        StoreExists         = Test-Path -LiteralPath $SecretStoreDirectory -PathType Container
        SecretPath          = $secretPath
        SecretPresent       = $secretPresent
        CredentialValid     = $credentialValid
        ProfilePath         = if ($account.Exists) { Get-UserProfilePath -Sid $account.Sid } else { $null }
        FirewallRulePresent = (Get-ImdsRuleState -RuleName $script:AqIsolation.FirewallRuleName).Exists
    }
}

function Get-SidBytes([string]$Sid) {
    $id = [Security.Principal.SecurityIdentifier]::new($Sid)
    $bytes = [byte[]]::new($id.BinaryLength)
    $id.GetBinaryForm($bytes, 0)
    , $bytes
}

function Set-NewPassword([bool]$Create) {
    $chars = New-RunUserPassword
    $bytes = [Text.Encoding]::UTF8.GetBytes($chars)
    try {
        $secure = ConvertTo-SecureChars $chars
        if ($Create) {
            New-LocalUser -Name $Name -Password $secure -Description $description -PasswordNeverExpires -UserMayNotChangePassword -AccountNeverExpires -Confirm:$false | Out-Null
        } else {
            Set-LocalUser -Name $Name -Password $secure -Confirm:$false
        }
        Write-HostSecretFile -StoreDirectory $SecretStoreDirectory -Name $secretName -Plaintext $bytes
    } finally {
        [Array]::Clear($chars, 0, $chars.Length)
        [Array]::Clear($bytes, 0, $bytes.Length)
    }
}

$executor = {
    param($item)
    $sid = (Get-RunUserAccount -Name $Name).Sid
    switch ($item.Kind) {
        'CreateUser' { Set-NewPassword -Create $true }
        'ResetPassword' { Set-NewPassword -Create $false }
        'SetAccountFlags' {
            Set-LocalUser -Name $Name -PasswordNeverExpires $true -UserMayChangePassword $false -Description $description -Confirm:$false
            Enable-LocalUser -Name $Name -Confirm:$false
        }
        'AddToGroup' { Add-LocalGroupMember -SID $item.Data.GroupSid -Member $Name -Confirm:$false }
        'RemoveFromGroup' { Remove-LocalGroupMember -SID $item.Data.GroupSid -Member $sid -Confirm:$false }
        'HideFromLogon' {
            if (-not (Test-Path -LiteralPath $script:AqIsolation.UserListKey)) { New-Item -Path $script:AqIsolation.UserListKey -Force | Out-Null }
            New-ItemProperty -Path $script:AqIsolation.UserListKey -Name $Name -PropertyType DWord -Value 0 -Force | Out-Null
        }
        'GrantRight' { Initialize-IsolationNative; [AQueenIsolation.AccountRights]::Add((Get-SidBytes $sid), $item.Data.Right) }
        'RevokeRight' { Initialize-IsolationNative; [AQueenIsolation.AccountRights]::Remove((Get-SidBytes $sid), $item.Data.Right) }
        'RevokeAllRights' { Initialize-IsolationNative; [AQueenIsolation.AccountRights]::RemoveAll((Get-SidBytes $sid)) }
        'RemoveProfile' { Get-CimInstance -ClassName Win32_UserProfile -Filter "SID='$sid'" | Remove-CimInstance -Confirm:$false }
        'RemoveUser' { Remove-LocalUser -Name $Name -Confirm:$false }
        'UnhideFromLogon' { Remove-ItemProperty -Path $script:AqIsolation.UserListKey -Name $Name -Confirm:$false }
        'RemoveStoredPassword' { Remove-Item -LiteralPath $item.Target -Force -Confirm:$false }
        default { throw "new-run-user: unknown plan item '$($item.Kind)'." }
    }
}

$state = Get-RunUserState
$plan = @(New-RunUserPlan -State $state -Name $Name -Description $description -DenyRights $DenyRights -Uninstall:$Uninstall)

Write-IsolationLine ("Host identity: {0} ({1}); elevated: {2}; store: {3}" -f $hostIdentity.Name, $hostIdentity.Sid, (Test-IsElevated), $SecretStoreDirectory)
Write-IsolationLine ''
Write-IsolationPlan -Title $(if ($Uninstall) { "Remove run user '$Name'" } else { "Run user '$Name'" }) -Plan $plan
Invoke-IsolationPlan -Plan $plan -Executor $executor -Cmdlet $PSCmdlet

if (-not $WhatIfPreference) {
    $after = @(New-RunUserPlan -State (Get-RunUserState) -Name $Name -Description $description -DenyRights $DenyRights -Uninstall:$Uninstall)
    $left = @($after.Where({ $_.Status -eq 'Change' }))
    Write-IsolationLine $(if ($left.Count -eq 0) { 'Converged: re-reading the state finds nothing left to change.' } else { "NOT converged: $($left.Count) change(s) remain (declined prompts or errors): $(($left | ForEach-Object { $_.Target }) -join '; ')" })
}
if ($PassThru) { $plan }
