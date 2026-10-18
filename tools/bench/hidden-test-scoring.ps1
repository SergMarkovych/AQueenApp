#requires -Version 7.0
# AB#799: held-out acceptance tests, scored OUTSIDE the agent's sandbox.
#
# The visible verifier.filter can be gamed (a lookup of exactly the test inputs, a
# tautological predicate, a magic constant). Each fixture may ship a held-out
# tools/bench/hidden-tests/<Fixture>/HiddenTests.cs that checks the same behaviour on
# general inputs. It lives outside tests/Fixtures so Copy-FixtureTree can never put it
# in a sandbox; it is copied into the sandbox's tests/ dir only AFTER the run ends, run
# under the filter below, and removed again so the sandbox is left as the agent left it.
#
# Dot-sourced by run-bench.ps1 and Validate-HiddenTests.ps1 so the bench and the
# validator exercise the same scoring path.

function Get-HiddenTestsFile {
    param(
        [Parameter(Mandatory)][string] $HiddenTestsRoot,
        [Parameter(Mandatory)][string] $FixtureName
    )
    $path = Join-Path (Join-Path $HiddenTestsRoot $FixtureName) 'HiddenTests.cs'
    if (Test-Path -LiteralPath $path -PathType Leaf) { return $path }
    return $null
}

function Get-HiddenTestsFilter {
    param([Parameter(Mandatory)][string] $FixtureName)
    return "FullyQualifiedName~$FixtureName.HiddenTests"
}

function Invoke-HiddenTests {
    # Returns { pass; outcome; error }. outcome is one of:
    #   passed   - every hidden test ran and passed
    #   failed   - the run produced a test summary with failures
    #   no-tests - the filter matched nothing (stale namespace) -> never a pass
    #   no-build - no test summary at all (compile error against the agent's code, etc.)
    param(
        [Parameter(Mandatory)][string] $ProjectDir,
        [Parameter(Mandatory)][string] $FixtureName,
        [Parameter(Mandatory)][string] $HiddenTestsFile
    )
    $csprojs = @(Get-ChildItem -LiteralPath $ProjectDir -Filter '*.csproj' -File -ErrorAction SilentlyContinue)
    if ($csprojs.Count -ne 1) {
        return [pscustomobject]@{ pass = $false; outcome = 'no-build'; error = "expected exactly one .csproj in $ProjectDir, found $($csprojs.Count)" }
    }
    $testsDir = Join-Path $ProjectDir 'tests'
    New-Item -ItemType Directory -Force -Path $testsDir | Out-Null
    $target = Join-Path $testsDir 'HiddenTests.cs'
    if (Test-Path -LiteralPath $target) {
        return [pscustomobject]@{ pass = $false; outcome = 'no-build'; error = 'sandbox already contains tests/HiddenTests.cs; refusing to overwrite' }
    }
    Copy-Item -LiteralPath $HiddenTestsFile -Destination $target
    try {
        $filter = Get-HiddenTestsFilter -FixtureName $FixtureName
        $out = (& dotnet test $csprojs[0].FullName --filter $filter -p:NuGetAudit=false -p:TreatWarningsAsErrors=false --nologo 2>&1 | Out-String)
        $rc = $LASTEXITCODE
        $global:LASTEXITCODE = 0
    }
    finally {
        Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
    }
    if ($out -match 'No test matches the given testcase filter') {
        return [pscustomobject]@{ pass = $false; outcome = 'no-tests'; error = 'hidden-test filter matched ZERO tests (namespace must be <Fixture>.HiddenTests)' }
    }
    if ($out -match 'Passed!|Failed!') {
        $ok = ($rc -eq 0)
        return [pscustomobject]@{ pass = $ok; outcome = $(if ($ok) { 'passed' } else { 'failed' }); error = $null }
    }
    return [pscustomobject]@{ pass = $false; outcome = 'no-build'; error = "no test-result summary (rc=$rc); hidden tests did not build or run" }
}

function Resolve-BenchVerdict {
    # PASS = visible verifier green AND (no hidden tests OR hidden tests green).
    # testGreenHiddenFail isolates the runs the visible filter alone would have passed.
    param(
        [Parameter(Mandatory)][bool] $VerifierPass,
        [Parameter(Mandatory)][bool] $HiddenTestsPresent,
        [AllowNull()] $HiddenPass
    )
    $hiddenOk = (-not $HiddenTestsPresent) -or ($HiddenPass -eq $true)
    [pscustomobject]@{
        verdict             = $(if ($VerifierPass -and $hiddenOk) { 'PASS' } else { 'FAIL' })
        testGreenHiddenFail = ($VerifierPass -and $HiddenTestsPresent -and ($HiddenPass -ne $true))
    }
}
