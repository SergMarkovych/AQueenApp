#Requires -Version 7.0
<#
.SYNOPSIS
    Adds (or with -Revert removes) an outbound Windows Firewall rule that blocks the Azure
    Instance Metadata Service (169.254.169.254) for the run user's SID only (ADR-0024,
    AB#845 Phase 3). Owner-run, elevated, AFTER new-run-user.ps1.

.DESCRIPTION
    On the dev box there is no IMDS, so the rule changes nothing there. If this host ever
    runs on an Azure VM, the rule stops run code from minting a managed-identity token.
    The host (your user) is not affected. Idempotent: an existing rule that matches is left
    alone; one that differs is replaced. spike-check.ps1 probes it: a run-user connect that
    the firewall blocks fails with WSAEACCES (10013), which the probe reports as Denied.

.EXAMPLE
    ./scripts/isolation/block-imds.ps1 -WhatIf

.EXAMPLE
    ./scripts/isolation/block-imds.ps1 -Revert
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string]$RunUserName = 'aqueen-run',

    [ValidateNotNullOrEmpty()]
    [string[]]$RemoteAddress = @('169.254.169.254'),

    [ValidateNotNullOrEmpty()]
    [string]$RuleName = 'AQueen-RunUser-Block-IMDS',

    [switch]$Revert,

    [switch]$PassThru
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'IsolationCommon.ps1')

if (-not $WhatIfPreference) {
    Assert-CanApply -Cmdlet $PSCmdlet -Reason 'creating a firewall rule'
}

$account = Get-RunUserAccount -Name $RunUserName
$hostIdentity = Get-CurrentIdentity
$violations = @(Get-RunIdentityViolations -Name $RunUserName -Sid $account.Sid -AccountExists $account.Exists -Description $account.Description `
        -CurrentUserSid $hostIdentity.Sid -CurrentUserName $hostIdentity.Name -AdministratorSids (Get-AdministratorSids) -ExpectedDescription $script:AqIsolation.RunUserDescription)
$rule = Get-ImdsRuleState -RuleName $RuleName
$plan = @(New-ImdsRulePlan -Account $account -Rule $rule -RuleName $RuleName -RemoteAddress $RemoteAddress -IdentityViolations $violations -Revert:$Revert)

Write-IsolationLine ("Run user: {0} ({1}); rule '{2}' exists: {3}" -f $RunUserName, $(if ($account.Exists) { $account.Sid } else { 'missing' }), $RuleName, $rule.Exists)
Write-IsolationLine ''
Write-IsolationPlan -Title $(if ($Revert) { 'Remove IMDS block' } else { 'IMDS block for the run user' }) -Plan $plan

function New-ImdsRule($Item) {
    New-NetFirewallRule -Name $RuleName -DisplayName 'AQueen run user: block Azure IMDS' -Group $script:AqIsolation.FirewallGroup `
        -Description 'ADR-0024 / AB#845: run code must not reach the instance metadata service.' `
        -Direction Outbound -Action Block -RemoteAddress $Item.Data.RemoteAddress -LocalUser $Item.Data.Sddl -Profile Any -Enabled True | Out-Null
}

$executor = {
    param($item)
    switch ($item.Kind) {
        'RemoveRule' { Remove-NetFirewallRule -Name $RuleName -Confirm:$false }
        'ReplaceRule' { Remove-NetFirewallRule -Name $RuleName -Confirm:$false; New-ImdsRule $item }
        'CreateRule' { New-ImdsRule $item }
        default { throw "block-imds: unknown plan item '$($item.Kind)'." }
    }
}
Invoke-IsolationPlan -Plan $plan -Executor $executor -Cmdlet $PSCmdlet

if (-not $WhatIfPreference) {
    $after = @(New-ImdsRulePlan -Account (Get-RunUserAccount -Name $RunUserName) -Rule (Get-ImdsRuleState -RuleName $RuleName) -RuleName $RuleName -RemoteAddress $RemoteAddress -Revert:$Revert)
    $left = @($after.Where({ $_.Status -eq 'Change' }))
    Write-IsolationLine $(if ($left.Count -eq 0) { 'Converged.' } else { "NOT converged: $(($left | ForEach-Object { $_.Description }) -join '; ')" })
}
if ($PassThru) { $plan }
