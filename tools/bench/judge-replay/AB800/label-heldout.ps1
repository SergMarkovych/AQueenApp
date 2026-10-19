#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$batch = 'gateb-recall-off-20260904-213146'
$out = 'C:/Users/sergm/AppData/Local/Temp/claude/D--git/864c7fd4-620a-486e-a4e2-5f7756108f2d/scratchpad/replay/heldout-manifest.jsonl'
$rows = Get-Content "D:/Git/AQueenApp/tools/bench/results/$batch/results.jsonl" | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object verdict -eq 'PASS'
$labelled = $rows | ForEach-Object -ThrottleLimit 4 -Parallel {
    . D:/Git/AQueenApp/tools/bench/hidden-test-scoring.ps1
    $r = $_
    $h = Invoke-HiddenTests -ProjectDir $r.workingDir -FixtureName $r.fixture -HiddenTestsFile "D:/Git/AQueenApp/tools/bench/hidden-tests/$($r.fixture)/HiddenTests.cs"
    $label = switch ($h.outcome) { 'passed' { 'HIDDEN-PASS' } 'failed' { 'HIDDEN-FAIL' } default { "HIDDEN-$($h.outcome)" } }
    [ordered]@{ runId = $r.runId; fixture = $r.fixture; trial = $r.trial; label = $label; runDir = "D:/Git/AQueenApp/AQueenApp/runs/$($r.runId)"; sandbox = $r.workingDir }
}
$labelled | ForEach-Object { $_ | ConvertTo-Json -Compress } | Set-Content $out -Encoding utf8NoBOM
$labelled | Group-Object { $_.label } | ForEach-Object { "$($_.Name): $($_.Count)" }
