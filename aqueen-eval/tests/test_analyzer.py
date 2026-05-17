"""Aggregation tests against the synthetic run fixtures."""

from __future__ import annotations

from decimal import Decimal
from pathlib import Path

from aqueen_eval.analyzer import summarize
from aqueen_eval.loader import load_runs
from aqueen_eval.report import render_markdown

FIXTURES = Path(__file__).parent / "fixtures" / "runs"


def test_summarize_counts_outcomes_and_critic_verdicts():
    runs = load_runs(FIXTURES)
    s = summarize(runs)

    # 01TESTSUCCESS (success/pass) + 01TESTFAILURE (failure/concerns) +
    # 01ZEROSTEP (failure/fail, 0-step, no ledger/model-calls).
    assert s.total_runs == 3
    assert s.by_result["success"] == 1
    assert s.by_result["failure"] == 2
    assert s.by_critic_verdict["pass"] == 1
    assert s.by_critic_verdict["concerns"] == 1
    assert s.by_critic_verdict["fail"] == 1


def test_summarize_aggregates_tokens_and_cost():
    s = summarize(load_runs(FIXTURES))
    # success: 2000 in / 200 out; failure: 1500 in / 600 out; 0-step: 1300 in / 30 out.
    assert s.total_input_tokens == 2000 + 1500 + 1300
    assert s.total_output_tokens == 200 + 600 + 30
    assert s.total_cost == Decimal("0.000000")


def test_summarize_action_kind_and_error_breakdown():
    s = summarize(load_runs(FIXTURES))
    # success: read_file + edit_file (both ok); failure: edit_file (error).
    assert s.action_kinds["read_file"] == 1
    assert s.action_kinds["edit_file"] == 2
    # Only the failure-run edit was an error.
    assert s.action_errors["edit_file"] == 1
    assert "read_file" not in s.action_errors


def test_summarize_per_model_stats_split_by_model_id():
    s = summarize(load_runs(FIXTURES))
    # success uses qwen2.5:7b (3 calls); failure uses qwen3-vl:8b (1 call).
    by_id = {m.model_id: m for m in s.per_model}
    assert set(by_id) == {"qwen2.5:7b", "qwen3-vl:8b"}
    assert by_id["qwen2.5:7b"].call_count == 3
    assert by_id["qwen3-vl:8b"].call_count == 1
    # qwen3-vl took much longer (145s vs 2s avg)
    assert by_id["qwen3-vl:8b"].avg_duration_ms > by_id["qwen2.5:7b"].avg_duration_ms


def test_render_markdown_contains_key_sections():
    md = render_markdown(summarize(load_runs(FIXTURES)))
    for section in (
        "Total runs: **3**",
        "## Outcome",
        "## Critic verdict",
        "## Run averages",
        "## Action kinds",
        "## Per-model statistics",
        "qwen2.5:7b",
        "qwen3-vl:8b",
    ):
        assert section in md, f"missing section: {section}"


def test_render_markdown_empty_runs_shows_no_data_message():
    s = summarize([])
    md = render_markdown(s)
    assert "Total runs: **0**" in md
    assert "_No runs found._" in md
