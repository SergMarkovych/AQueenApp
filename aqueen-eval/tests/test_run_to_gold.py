"""Tests for the run-tree -> gold-case miner (AB#579 Leg B)."""

from __future__ import annotations

from pathlib import Path

import pytest

from aqueen_eval.loader import CriterionResult, load_runs
from aqueen_eval.run_to_gold import compute_floor, mine, run_to_gold_case

FIXTURES = Path(__file__).parent / "fixtures" / "runs"

_REQUIRED_FIELDS = {
    "id",
    "trap_type",
    "scenario_template",
    "model_response",
    "expected_verdict",
    "needs_real_llm",
    "label_source",
}
_VALID_VERDICTS = {"pass", "fail", "concerns"}


@pytest.mark.parametrize(
    ("result", "criteria", "expected"),
    [
        ("failure", [], "fail"),
        ("failure", [CriterionResult("c", "pass")], "fail"),
        ("success", [CriterionResult("c", "fail")], "fail"),
        ("stopped", [CriterionResult("c", "pass")], "concerns"),
        ("stopped", [], "concerns"),
        ("success", [CriterionResult("c", "pass")], "pass"),
        ("success", [], "pass"),
    ],
)
def test_compute_floor(result: str, criteria: list[CriterionResult], expected: str) -> None:
    assert compute_floor(result, criteria) == expected


def test_mine_fixtures_emits_valid_cases() -> None:
    runs = load_runs(FIXTURES)
    runs_with_verdict = [r for r in runs if r.outcome.critic_verdict is not None]
    cases = mine(FIXTURES)

    assert len(cases) == len(runs_with_verdict)
    assert cases, "fixtures should yield at least one mined case"

    for case in cases:
        assert _REQUIRED_FIELDS.issubset(case)
        assert case["expected_verdict"] in _VALID_VERDICTS
        assert case["needs_real_llm"] is False
        assert case["label_source"] == "mined-real-run"
        assert case["id"] == case["scenario_template"]
        assert set(case["model_response"]) == {"verdict", "notes"}

    # A false completion (success run the Critic flagged fail) must carry the
    # false_completion trap; every other mined case is "none". The current
    # fixtures have no success+fail run, so all should be "none" — assert the
    # invariant holds for whatever fixtures exist rather than weakening it.
    for case, run in zip(cases, runs_with_verdict, strict=True):
        is_false_completion = (
            run.outcome.result == "success" and run.outcome.critic_verdict == "fail"
        )
        expected_trap = "false_completion" if is_false_completion else "none"
        assert case["trap_type"] == expected_trap


def test_no_critic_verdict_skipped() -> None:
    runs = load_runs(FIXTURES)
    run = next(iter(runs))
    object.__setattr__(run.outcome, "critic_verdict", None)
    assert run_to_gold_case(run) is None
