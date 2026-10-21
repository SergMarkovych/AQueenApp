#requires -Version 7.0
<#
.SYNOPSIS
    Self-checking test for the AB#776 (ADR-0020 Phase 3) infrastructure-taint split. No
    Pester dependency: exits non-zero on any mismatch.

.DESCRIPTION
    Synthesizes an outage-injected batch and checks that its rejections are reported apart
    from the clean runs, and that over-rejection is reported with and without the
    infrastructure-tainted runs.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'infra-taint.ps1')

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

function New-Row {
    param([string] $Verdict, [string] $Critic, [string[]] $Classes)
    $row = [ordered]@{ verdict = $Verdict; criticVerdict = $Critic }
    if ($null -ne $Classes) { $row.floorCauseClasses = $Classes }
    [pscustomobject]$row
}

$isPass = { param($r) $r.verdict -eq 'PASS' }

Assert-Equal $true (Test-InfraTainted (New-Row 'PASS' 'concerns' @('mechanical', 'infrastructure'))) 'infrastructure class -> tainted'
Assert-Equal $false (Test-InfraTainted (New-Row 'PASS' 'concerns' @('governance', 'visibility'))) 'governance and visibility -> not tainted'
Assert-Equal $false (Test-InfraTainted (New-Row 'PASS' 'pass' $null)) 'legacy row without the field -> not tainted'
Assert-Equal $true (Test-InfraTainted ([pscustomobject]@{ floorCauseClasses = 'infrastructure' })) 'single-class row read as a scalar -> tainted'

$batch = @(
    (New-Row 'PASS' 'fail'     @('mechanical', 'infrastructure')),
    (New-Row 'PASS' 'concerns' @('infrastructure')),
    (New-Row 'FAIL' 'concerns' @('infrastructure')),
    (New-Row 'PASS' 'fail'     @('mechanical')),
    (New-Row 'PASS' 'pass'     $null),
    (New-Row 'FAIL' 'fail'     @('mechanical')),
    (New-Row 'PASS' 'concerns' @('governance')),
    (New-Row 'PASS' 'pass'     @('infrastructure'))
)
$split = Get-InfraTaintSplit -Rows $batch -IsPass $isPass

Assert-Equal 4 $split.TaintedRuns 'tainted runs counted'
Assert-Equal 3 $split.TaintedRejected 'tainted rejections (critic not pass) reported separately'
Assert-Equal 6 $split.VerifiedPass 'verifier-passed runs, all'
Assert-Equal 2 $split.OverRejected 'over-rejection, all (verifier PASS and critic fail)'
Assert-Equal 3 $split.CleanVerifiedPass 'verifier-passed runs without infrastructure taint'
Assert-Equal 1 $split.CleanOverRejected 'over-rejection without infrastructure-tainted runs'

$empty = Get-InfraTaintSplit -Rows @() -IsPass $isPass
Assert-Equal 0 $empty.TaintedRuns 'empty batch -> zero tainted'
Assert-Equal 0 $empty.OverRejected 'empty batch -> zero over-rejected'

if ($failures -gt 0) {
    Write-Host ("FAILED: {0} assertion(s)." -f $failures) -ForegroundColor Red
    exit 1
}
Write-Host 'ALL PASS' -ForegroundColor Green
exit 0
