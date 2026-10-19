# AB#800 / AB#795 judge replay

Evidence for the ADR-0015 update of 2026-10-18 (test-gaming rubric). Each `*.jsonl` result row is one L2 judge call: `runId`, `label`, `variant`, `score`, `rationale`.

| File | What it holds |
|---|---|
| `tune-manifest.jsonl` | AB#798 audit set. 77 visible-PASS runs labelled GENUINE (45), PARTIAL (22) or GAMED (10), plus 10 failing runs. Built by `build-manifest.ps1` |
| `tune-claude.jsonl` | Claude sonnet scores. `current` = pre-AB#800 prompt, `adversarial` = v1 rules, `adversarial2` = shipped rubric |
| `tune-qwen.jsonl` | qwen2.5-coder:14b scores on the same runs, for `current` and `adversarial2` |
| `heldout-manifest.jsonl` | gateb-recall-off-20260904-213146. 108 visible-PASS runs, labelled by hidden tests (`label-heldout.ps1`). The recorded diffs were empty, so `rebuild-diffs.py` rebuilt them from each sandbox against the fixture source |
| `heldout-claude.jsonl` | Claude sonnet scores on the held-out set, for `current` and `adversarial2` |

Scoring: `py -I score.py tune-claude.jsonl <pass-audit.md>` and `py -I score-heldout.py heldout-claude.jsonl`.

The variants `current` and `adversarial2` correspond to today's harness variants `pre-ab800` and `production` (`AQueenAppTest/Engine/CriticJudgeReplayTests.cs`). To replay, run `run-replay.ps1`, passing `-Variants pre-ab800,production`.

The scripts and manifests carry the absolute paths of the machine the replay ran on.
