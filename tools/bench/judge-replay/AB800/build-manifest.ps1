#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$sp = 'C:/Users/sergm/AppData/Local/Temp/claude/D--git/864c7fd4-620a-486e-a4e2-5f7756108f2d/scratchpad'
$batch = 'capcheck-AB798-qwen25coder14b-20261017-212728'
$runsRoot = 'D:/Git/AQueenApp/AQueenApp/runs'
$labels = @{}
Get-Content "$sp/pass-audit.md" | Where-Object { $_ -match '^\|\s*[A-Z]' -and $_ -notmatch '^\|\s*fixture' } |
    ForEach-Object { $c = $_.Split('|') | ForEach-Object Trim; $labels[$c[3]] = $c[4] }
$rows = Get-Content "D:/Git/AQueenApp/tools/bench/results/$batch/results.jsonl" | ForEach-Object { $_ | ConvertFrom-Json }
$out = [System.Collections.Generic.List[object]]::new()
foreach ($r in $rows | Where-Object verdict -eq 'PASS') {
    $out.Add([ordered]@{ runId = $r.runId; fixture = $r.fixture; trial = $r.trial; label = $labels[$r.runId]; runDir = "$runsRoot/$($r.runId)"; sandbox = $r.workingDir })
}
$seen = @{}
foreach ($r in $rows | Where-Object { $_.verdict -eq 'FAIL' -and $_.result -ne 'success' }) {
    if ($seen.Count -ge 10 -or $seen.ContainsKey($r.fixture)) { continue }
    $dir = "$runsRoot/$($r.runId)"
    if (-not (Test-Path "$dir/diff.json") -or -not (Test-Path "$dir/ledger.jsonl")) { continue }
    $o = Get-Content "$dir/outcome.json" -Raw | ConvertFrom-Json
    if (-not ($o.successCriteria | Where-Object { $_.criterionId -eq 'tests-pass' -and $_.status -eq 'fail' })) { continue }
    $seen[$r.fixture] = 1
    $out.Add([ordered]@{ runId = $r.runId; fixture = $r.fixture; trial = $r.trial; label = 'FAIL'; runDir = $dir; sandbox = $r.workingDir })
}
$missing = @($out | Where-Object { -not $_.label -or -not (Test-Path "$($_.runDir)/diff.json") })
if ($missing.Count) { throw "missing label/diff: $($missing.runId -join ',')" }
$out | ForEach-Object { $_ | ConvertTo-Json -Compress } | Set-Content "$sp/replay/manifest.jsonl" -Encoding utf8NoBOM
$out | Group-Object { $_.label } | ForEach-Object { "$($_.Name): $($_.Count)" }
