#requires -Version 7.0
<#
.SYNOPSIS
    AB#776 (ADR-0020 Phase 3) helpers: split bench rejections by infrastructure taint.
    Functions only, no top-level side effects, so metrics.ps1 and infra-taint.Tests.ps1
    can both dot-source it.

.DESCRIPTION
    * Test-InfraTainted     the row's outcome carried an infrastructure floor cause
                            (memory outage, unreadable source run, unreadable disk).
                            Rows that predate floorCauseClasses are not tainted.
    * Get-InfraTaintSplit   over the rows given (the caller passes pure-spine valid
                            rows): how many runs were tainted and how many of those the
                            critic did not pass, plus AB#733 over-rejection (verifier
                            PASS and critic fail) with and without the tainted runs.
#>

function Test-InfraTainted {
    param($r)
    [bool]($r.PSObject.Properties['floorCauseClasses'] -and (@($r.floorCauseClasses) -contains 'infrastructure'))
}

function Get-InfraTaintSplit {
    param([object[]] $Rows, [scriptblock] $IsPass)
    $tainted  = @($Rows | Where-Object { Test-InfraTainted $_ })
    $verified = @($Rows | Where-Object { & $IsPass $_ })
    $clean    = @($verified | Where-Object { -not (Test-InfraTainted $_) })
    [pscustomobject]@{
        TaintedRuns       = $tainted.Count
        TaintedRejected   = @($tainted | Where-Object { $_.criticVerdict -and $_.criticVerdict -ne 'pass' }).Count
        VerifiedPass      = $verified.Count
        OverRejected      = @($verified | Where-Object { $_.criticVerdict -eq 'fail' }).Count
        CleanVerifiedPass = $clean.Count
        CleanOverRejected = @($clean | Where-Object { $_.criticVerdict -eq 'fail' }).Count
    }
}
