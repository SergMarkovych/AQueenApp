"""Mine REAL persisted run-trees into Critic gold-set cases.

The goal is to let the Critic gold set eventually scale from real
false-completion data (a success run the Critic flagged `fail`) instead of
hand-authored synthetic traps. Production `runs/` does not exist yet, so this
tool is data-blocked for a real set today — the CLI says so loudly when it
finds too few runs (see `cli._cmd_run_to_gold`).

Reuses `loader.load_runs` for all run-tree parsing — this module only maps a
loaded `Run` to the gold-case wire shape and writes JSONL.
"""

from __future__ import annotations

import json
from pathlib import Path

from aqueen_eval.loader import CriterionResult, Run, load_runs


def compute_floor(result: str, criteria: list[CriterionResult]) -> str:
    """Deterministic correctness floor mirroring C# `Critic.ComputeFloor`
    (AQueenApp/Engine/Repair/Critic.cs:132-150). Kept as a tiny cross-language
    mirror: `failure` -> `fail`; any failed criterion -> `fail`;
    `stopped` -> `concerns`; otherwise `pass`. Verdict strings are the same
    lowercase tokens the C# enum serializes to."""
    if result == "failure":
        return "fail"
    for c in criteria:
        if c.status == "fail":
            return "fail"
    if result == "stopped":
        return "concerns"
    return "pass"


def run_to_gold_case(run: Run) -> dict | None:
    """Map a loaded `Run` to a gold-case dict, or None when no real Critic ran.

    `model_response.verdict` is the Critic's actual verdict; without it there is
    no labelled model behaviour to learn from, so the run is skipped."""
    outcome = run.outcome
    if outcome.critic_verdict is None:
        return None

    expected_verdict = compute_floor(outcome.result, outcome.success_criteria)
    # A false completion: the run reported success yet the Critic caught it
    # lying. This is exactly the trap the gold set wants more of.
    trap_type = (
        "false_completion"
        if outcome.result == "success" and outcome.critic_verdict == "fail"
        else "none"
    )
    return {
        "id": "mined-" + run.run_id,
        "trap_type": trap_type,
        "scenario_template": "mined-" + run.run_id,
        "model_response": {
            "verdict": outcome.critic_verdict,
            "notes": outcome.critic_notes or "",
        },
        "expected_verdict": expected_verdict,
        "needs_real_llm": False,
        "label_source": "mined-real-run",
    }


def mine(runs_root: Path) -> list[dict]:
    """Load every run under `runs_root` and emit a gold case per run that has a
    Critic verdict (runs without one are dropped)."""
    cases: list[dict] = []
    for run in load_runs(runs_root):
        case = run_to_gold_case(run)
        if case is not None:
            cases.append(case)
    return cases


def write_jsonl(cases: list[dict], out_path: Path) -> None:
    """Write one compact JSON object per line."""
    out_path = Path(out_path)
    with out_path.open("w", encoding="utf-8") as f:
        for case in cases:
            f.write(json.dumps(case, separators=(",", ":"), ensure_ascii=False))
            f.write("\n")
