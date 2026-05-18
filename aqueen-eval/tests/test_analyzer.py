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


def test_summarize_semantic_grade_buckets_runs():
    # All fixtures predate AB#22, so semantic_grade is None and lands in "(none)".
    s = summarize(load_runs(FIXTURES))
    assert s.by_semantic_grade["(none)"] == s.total_runs
    assert s.suspect_pass_count == 0


def test_summarize_suspect_pass_counts_success_with_concerns():
    # Synthetic run: mechanical Success but SemanticGrader raised Concerns —
    # the ADR-0009 target bucket.
    from aqueen_eval.loader import Money, Run, RunOutcome, Usage
    from pathlib import Path as P
    from aqueen_eval.loader import Contract as Ct

    def _run(grade: str | None, result: str) -> Run:
        outcome = RunOutcome(
            run_id="r1", contract_id="c1", task_id="t1",
            result=result, total_steps=1, total_duration_ms=1,
            total_usage=Usage(0, 0, 0, 0, Money("USD", Decimal("0"))),
            success_criteria=[], critic_verdict="pass", critic_notes="",
            semantic_grade=grade, semantic_grade_notes=None,
        )
        contract = Ct(contract_id="c1", run_id="r1", task_id="t1", goal="g",
                     model_profile_ref="m", max_steps=1, timeout="PT5M",
                     token_budget=0, cost_budget=Money("USD", Decimal("0")),
                     autonomy_level="bounded")
        return Run(run_id="r1", path=P("."), contract=contract, outcome=outcome,
                   ledger=[], model_calls=[])

    s = summarize([
        _run("pass", "success"),
        _run("concerns", "success"),  # suspect — exactly the bucket
        _run("concerns", "failure"),  # not suspect — failure is already flagged
        _run(None, "success"),        # no grade — not suspect
    ])
    assert s.suspect_pass_count == 1
    assert s.by_semantic_grade["pass"] == 1
    assert s.by_semantic_grade["concerns"] == 2
    assert s.by_semantic_grade["(none)"] == 1


def test_render_markdown_semantic_grade_section_when_data_exists():
    # Reuse the same synthetic generator.
    from aqueen_eval.loader import Money, Run, RunOutcome, Usage, Contract as Ct
    from pathlib import Path as P

    outcome = RunOutcome(
        run_id="r1", contract_id="c1", task_id="t1",
        result="success", total_steps=1, total_duration_ms=1,
        total_usage=Usage(0, 0, 0, 0, Money("USD", Decimal("0"))),
        success_criteria=[], critic_verdict="pass", critic_notes="",
        semantic_grade="concerns",
        semantic_grade_notes="src/Order.cs: alias method left behind",
    )
    contract = Ct(contract_id="c1", run_id="r1", task_id="t1", goal="g",
                  model_profile_ref="m", max_steps=1, timeout="PT5M",
                  token_budget=0, cost_budget=Money("USD", Decimal("0")),
                  autonomy_level="bounded")
    run = Run(run_id="r1", path=P("."), contract=contract, outcome=outcome,
              ledger=[], model_calls=[])

    md = render_markdown(summarize([run]))
    assert "## Semantic grade" in md
    assert "`concerns`" in md
    assert "Suspect passes" in md
