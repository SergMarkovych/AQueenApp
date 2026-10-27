#Requires -Version 7.0
<#
.SYNOPSIS
    Moves the ledger HMAC key from the AQUEEN_LEDGER_HMAC_KEY User env var (HKCU) into the
    host-only DPAPI store (ADR-0024 D3). Owner-run; never run by the host or by tests.

.DESCRIPTION
    Runs `AQueenApp ledger-key migrate`, which:
      1. reads the key from the User env var;
      2. writes it to %LOCALAPPDATA%\AQueen\secrets (DPAPI CurrentUser, ACL'd to you only);
      3. re-verifies EVERY chained ledger under -RunsRoot with the key read back from the
         store, and prints how many verified (a planted ledger chained with another key
         makes it abort);
      4. only then deletes the User env var.
    Any failure before step 4 deletes nothing and leaves the store as it was. Idempotent:
    re-running after success reports AlreadyMigrated. The key is never printed.

    Restart shells and tools started before the migration: they still hold the old copy.

    Limit: code running as your own user can still decrypt the store. Phase 3 (a separate run
    identity) closes that.

.PARAMETER RunsRoot
    The host's run root. Default: <repo>/AQueenApp/runs, which run-local.ps1 uses.

.PARAMETER AllowNoLedger
    Migrate even when no chained ledger exists to verify against (a host that never wrote one).

.PARAMETER Init
    New host with no key anywhere: generate a key straight into the store. Refused when a User
    env var or a chained ledger already exists.

.EXAMPLE
    ./scripts/migrate-ledger-key.ps1

.EXAMPLE
    ./scripts/migrate-ledger-key.ps1 -Init
#>
[CmdletBinding()]
param(
    [string]$RunsRoot,

    [switch]$AllowNoLedger,

    [switch]$Init
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$aqueenProject = Join-Path $repoRoot 'AQueenApp/AQueenApp.csproj'
if ([string]::IsNullOrWhiteSpace($RunsRoot)) {
    $RunsRoot = Join-Path $repoRoot 'AQueenApp/runs'
}

# NuGetAudit off: the private feed's vulnerability endpoint fails here (NU1900 as error).
& dotnet build $aqueenProject -c Debug --nologo -v minimal -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) {
    throw "AQueen build failed (exit $LASTEXITCODE)."
}

$verbArgs = if ($Init) { @('ledger-key', 'init', '--runs-root', $RunsRoot) } else { @('ledger-key', 'migrate', '--runs-root', $RunsRoot) }
if ($AllowNoLedger -and -not $Init) {
    $verbArgs += '--allow-no-ledger'
}

& dotnet run --project $aqueenProject -c Debug --no-build --no-launch-profile -- @verbArgs
$exit = $LASTEXITCODE
if ($exit -ne 0) {
    throw "ledger-key $($verbArgs[1]) did not complete (exit $exit); see the message above."
}
