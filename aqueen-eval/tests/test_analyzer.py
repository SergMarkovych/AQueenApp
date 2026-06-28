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


# ---- Governance overhead-ratio (spec §13.3, R9) ------------------------------

import json

from aqueen_eval.analyzer import (
    GovernanceParams,
    compute_overhead_ratio,
    task_class_of,
)
from aqueen_eval.loader import Contract as Ct
from aqueen_eval.loader import Money, Run, RunOutcome, Usage


def _make_run(
    run_dir: Path,
    *,
    result: str = "success",
    grade: str | None = None,
    duration_ms: int = 1000,
    cost: str = "0.00",
    task_id: str = "01TASK0000000000000000000",
    write_fixture_category: str | None = None,
) -> Run:
    run_dir.mkdir(parents=True, exist_ok=True)
    if write_fixture_category is not None:
        (run_dir / "fixture.json").write_text(
            json.dumps({"category": write_fixture_category}), encoding="utf-8"
        )
    outcome = RunOutcome(
        run_id=run_dir.name, contract_id="c", task_id=task_id,
        result=result, total_steps=1, total_duration_ms=duration_ms,
        total_usage=Usage(0, 0, 0, 0, Money("USD", Decimal(cost))),
        success_criteria=[], critic_verdict=None, critic_notes=None,
        semantic_grade=grade, semantic_grade_notes=None,
    )
    contract = Ct(contract_id="c", run_id=run_dir.name, task_id=task_id, goal="g",
                  model_profile_ref="m", max_steps=1, timeout="PT5M",
                  token_budget=0, cost_budget=Money("USD", Decimal("0")),
                  autonomy_level="bounded")
    return Run(run_id=run_dir.name, path=run_dir, contract=contract,
               outcome=outcome, ledger=[], model_calls=[])


def test_task_class_of_reads_fixture_category(tmp_path):
    run = _make_run(tmp_path / "r1", write_fixture_category="B")
    assert task_class_of(run) == "B"


def test_task_class_of_falls_back_to_task_id_leading_letter(tmp_path):
    run = _make_run(tmp_path / "r1", task_id="C7-refactor-order")
    assert task_class_of(run) == "C"


def test_task_class_of_unknown_when_no_fixture_and_numeric_task_id(tmp_path):
    run = _make_run(tmp_path / "r1", task_id="01NUMERICLEADING000000000")
    assert task_class_of(run) == "unknown"


def test_task_class_of_does_not_raise_on_malformed_fixture(tmp_path):
    run_dir = tmp_path / "r1"
    run_dir.mkdir()
    (run_dir / "fixture.json").write_text("{ not json", encoding="utf-8")
    run = _make_run(run_dir, task_id="A-task")  # _make_run won't overwrite fixture
    assert task_class_of(run) == "A"


def test_compute_overhead_ratio_caught_false_completion_meets_threshold(tmp_path):
    # Class A: one caught false-completion (success + concerns), small real cost.
    runs = [
        _make_run(tmp_path / "a1", result="success", grade="concerns",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
        _make_run(tmp_path / "a2", result="success", grade="pass",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
    ]
    stats = compute_overhead_ratio(runs, GovernanceParams())
    a = stats["A"]
    assert a.runs == 2
    assert a.benefit_usd > 0
    assert a.ratio >= 1.0
    assert a.meets_threshold is True
    assert a.dominance_pass is None  # no baseline supplied
    assert a.dominance_note == "no baseline"


def test_compute_overhead_ratio_no_catch_with_real_cost_below_threshold(tmp_path):
    # Class B: no caught false-completions but real wall-clock cost -> ratio < 1.
    runs = [
        _make_run(tmp_path / "b1", result="success", grade="pass",
                  duration_ms=600_000, cost="1.00", write_fixture_category="B"),
        _make_run(tmp_path / "b2", result="failure", grade=None,
                  duration_ms=600_000, cost="1.00", write_fixture_category="B"),
    ]
    stats = compute_overhead_ratio(runs, GovernanceParams())
    b = stats["B"]
    assert b.benefit_usd == 0.0
    assert b.cost_usd > 0
    assert b.ratio < 1.0
    assert b.meets_threshold is False


def test_dominance_pass_true_when_governed_fcr_lower(tmp_path):
    # Governed arm: 0 false-completions; baseline arm: 1 of 2 -> governed wins.
    governed = [
        _make_run(tmp_path / "g1", result="success", grade="pass",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
        _make_run(tmp_path / "g2", result="success", grade="pass",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
    ]
    baseline = [
        _make_run(tmp_path / "b1", result="success", grade="concerns",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
        _make_run(tmp_path / "b2", result="success", grade="pass",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
    ]
    stats = compute_overhead_ratio(governed, GovernanceParams(), baseline_runs=baseline)
    assert stats["A"].dominance_pass is True


def test_dominance_pass_false_when_governed_fcr_higher(tmp_path):
    # Governed arm worse on false-completion-rate than baseline -> dominance fails.
    governed = [
        _make_run(tmp_path / "g1", result="success", grade="concerns",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
        _make_run(tmp_path / "g2", result="success", grade="pass",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
    ]
    baseline = [
        _make_run(tmp_path / "b1", result="success", grade="pass",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
        _make_run(tmp_path / "b2", result="success", grade="pass",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
    ]
    stats = compute_overhead_ratio(governed, GovernanceParams(), baseline_runs=baseline)
    assert stats["A"].dominance_pass is False


def test_render_markdown_includes_overhead_ratio_section(tmp_path):
    runs = [
        _make_run(tmp_path / "a1", result="success", grade="concerns",
                  duration_ms=1000, cost="0.01", write_fixture_category="A"),
    ]
    md = render_markdown(summarize(runs))
    assert "## Governance overhead-ratio" in md
    assert "dominance" in md
    assert "Caveat" in md


# ---- class_map threading (AB#709: rescue real ULID runs from "unknown") ------

def test_task_class_of_uses_class_map_when_run_id_present(tmp_path):
    # ULID task_id + no fixture.json => would be "unknown"; the map overrides.
    run = _make_run(tmp_path / "01ULIDRUN0000000000000000",
                    task_id="01ULIDTASK000000000000000")
    assert task_class_of(run) == "unknown"
    class_map = {"01ULIDRUN0000000000000000": "B"}
    assert task_class_of(run, class_map) == "B"


def test_task_class_of_falls_back_when_run_id_not_in_map(tmp_path):
    # Map supplied but this run isn't in it -> existing fixture.json logic wins.
    run = _make_run(tmp_path / "r1", write_fixture_category="C")
    assert task_class_of(run, {"someone-else": "A"}) == "C"


def test_task_class_of_none_map_is_unchanged(tmp_path):
    run = _make_run(tmp_path / "r1", task_id="A-task")
    assert task_class_of(run, None) == "A"


def test_compute_overhead_ratio_groups_real_style_runs_by_class_map(tmp_path):
    # Real-style runs: ULID ids, no fixture.json -> all "unknown" without a map.
    runs = [
        _make_run(tmp_path / "01ULIDA000000000000000000", task_id="01TASKA0000000000000000",
                  result="success", grade="concerns", cost="0.01"),
        _make_run(tmp_path / "01ULIDB000000000000000000", task_id="01TASKB0000000000000000",
                  result="success", grade="pass", cost="0.01"),
    ]
    # No map -> degenerate single "unknown" bucket (the AB#556 bug).
    degenerate = compute_overhead_ratio(runs, GovernanceParams())
    assert set(degenerate) == {"unknown"}

    class_map = {
        "01ULIDA000000000000000000": "A",
        "01ULIDB000000000000000000": "B",
    }
    grouped = compute_overhead_ratio(runs, GovernanceParams(), class_map=class_map)
    assert set(grouped) == {"A", "B"}
    assert grouped["A"].runs == 1
    assert grouped["B"].runs == 1


def test_summarize_threads_class_map_into_overhead_ratio(tmp_path):
    runs = [
        _make_run(tmp_path / "01ULIDA000000000000000000", task_id="01TASKA0000000000000000",
                  result="success", grade="pass", cost="0.01"),
    ]
    s = summarize(runs, class_map={"01ULIDA000000000000000000": "C"})
    assert set(s.overhead_ratio_by_task_class) == {"C"}


def test_summarize_default_class_map_unchanged(tmp_path):
    # Default (None) path must behave exactly as before: ULID -> "unknown".
    runs = [
        _make_run(tmp_path / "01ULIDA000000000000000000", task_id="01TASKA0000000000000000"),
    ]
    s = summarize(runs)
    assert set(s.overhead_ratio_by_task_class) == {"unknown"}


# ---- AB#711: baseline-relative benefit off the verifier falsePass signal -----

from aqueen_eval.loader import RunMeta


def _meta(category: str, *, false_pass: bool, run_mode: str = "Governed") -> RunMeta:
    return RunMeta(category=category, false_pass=false_pass, run_mode=run_mode)


def test_baseline_relative_benefit_uses_prevented_false_completions(tmp_path):
    # Class A: governed prevented 2 of the baseline's 2 false-completions.
    governed = [
        _make_run(tmp_path / "g1", cost="0.01"),
        _make_run(tmp_path / "g2", cost="0.01"),
    ]
    baseline = [
        _make_run(tmp_path / "b1", cost="0.01"),
        _make_run(tmp_path / "b2", cost="0.01"),
    ]
    meta_map = {
        "g1": _meta("A", false_pass=False),
        "g2": _meta("A", false_pass=False),
        "b1": _meta("A", false_pass=True, run_mode="APrime"),
        "b2": _meta("A", false_pass=True, run_mode="APrime"),
    }
    params = GovernanceParams()
    stats = compute_overhead_ratio(governed, params, baseline_runs=baseline, meta_map=meta_map)
    a = stats["A"]
    assert a.benefit_model == "baseline-relative"
    per_fc = (
        params.rework_hours_per_false_completion * params.value_of_time_usd_per_hour
        + params.incident_cost_usd_per_false_completion
    )
    # benefit = (baseline_fc 2 - governed_fc 0) * per_fc
    assert a.benefit_usd == 2 * per_fc
    # Tiny token cost -> ratio comfortably >= 1 with two prevented false-completions.
    assert a.ratio >= 1.0
    assert a.meets_threshold is True


def test_baseline_relative_benefit_floored_at_zero_when_governed_worse(tmp_path):
    # Governed has MORE false-completions than baseline -> benefit floored at 0,
    # not negative.
    governed = [
        _make_run(tmp_path / "g1", cost="0.01"),
        _make_run(tmp_path / "g2", cost="0.01"),
    ]
    baseline = [_make_run(tmp_path / "b1", cost="0.01")]
    meta_map = {
        "g1": _meta("A", false_pass=True),
        "g2": _meta("A", false_pass=True),
        "b1": _meta("A", false_pass=True, run_mode="APrime"),
    }
    stats = compute_overhead_ratio(governed, GovernanceParams(), baseline_runs=baseline, meta_map=meta_map)
    a = stats["A"]
    assert a.benefit_model == "baseline-relative"
    assert a.benefit_usd == 0.0
    assert a.ratio == 0.0


def test_baseline_relative_partial_prevention(tmp_path):
    # Baseline 3 false-completions, governed still leaks 1 -> 2 prevented.
    governed = [_make_run(tmp_path / f"g{i}", cost="0.01") for i in range(3)]
    baseline = [_make_run(tmp_path / f"b{i}", cost="0.01") for i in range(3)]
    meta_map = {
        "g0": _meta("B", false_pass=True),
        "g1": _meta("B", false_pass=False),
        "g2": _meta("B", false_pass=False),
        "b0": _meta("B", false_pass=True, run_mode="APrime"),
        "b1": _meta("B", false_pass=True, run_mode="APrime"),
        "b2": _meta("B", false_pass=True, run_mode="APrime"),
    }
    params = GovernanceParams()
    stats = compute_overhead_ratio(governed, params, baseline_runs=baseline, meta_map=meta_map)
    per_fc = (
        params.rework_hours_per_false_completion * params.value_of_time_usd_per_hour
        + params.incident_cost_usd_per_false_completion
    )
    assert stats["B"].benefit_usd == 2 * per_fc


def test_no_baseline_path_keeps_proxy_benefit(tmp_path):
    # No baseline_runs -> proxy benefit (suspect-pass), even if a meta_map exists.
    runs = [
        _make_run(tmp_path / "a1", result="success", grade="concerns",
                  cost="0.01", write_fixture_category="A"),
    ]
    meta_map = {"a1": _meta("A", false_pass=False)}
    stats = compute_overhead_ratio(runs, GovernanceParams(), meta_map=meta_map)
    a = stats["A"]
    assert a.benefit_model == "proxy"
    assert a.benefit_usd > 0  # the suspect-pass proxy still fires


def test_no_meta_map_with_baseline_keeps_proxy_benefit(tmp_path):
    # Baseline supplied but no meta_map -> proxy benefit, dominance still computed.
    governed = [
        _make_run(tmp_path / "g1", result="success", grade="concerns",
                  cost="0.01", write_fixture_category="A"),
    ]
    baseline = [
        _make_run(tmp_path / "b1", result="success", grade="pass",
                  cost="0.01", write_fixture_category="A"),
    ]
    stats = compute_overhead_ratio(governed, GovernanceParams(), baseline_runs=baseline)
    a = stats["A"]
    assert a.benefit_model == "proxy"
    assert a.dominance_pass is False  # governed fcr higher than baseline


def test_dominance_fcr_uses_falsepass_meta_not_proxy(tmp_path):
    # The bug: both arms grade="pass", so the suspect-pass PROXY reads 0.00 vs
    # 0.00 (an uninformative tie). The verifier falsePass meta tells the real
    # story: baseline leaked false completions, governed didn't. The dominance
    # fcr criterion must use the SAME falsePass signal the benefit uses.
    governed = [
        _make_run(tmp_path / "g1", result="success", grade="pass", cost="0.01"),
        _make_run(tmp_path / "g2", result="success", grade="pass", cost="0.01"),
    ]
    baseline = [
        _make_run(tmp_path / "b1", result="success", grade="pass", cost="0.01"),
        _make_run(tmp_path / "b2", result="success", grade="pass", cost="0.01"),
    ]
    meta_map = {
        "g1": _meta("A", false_pass=False),
        "g2": _meta("A", false_pass=False),
        "b1": _meta("A", false_pass=True, run_mode="APrime"),
        "b2": _meta("A", false_pass=True, run_mode="APrime"),
    }
    stats = compute_overhead_ratio(
        governed, GovernanceParams(), baseline_runs=baseline, meta_map=meta_map
    )
    a = stats["A"]
    # Real signal: governed 0.00 vs baseline 1.00 -> NOT a 0-vs-0 proxy tie.
    assert "fcr 0.00 vs baseline 1.00" in a.dominance_note
    assert a.dominance_pass is True


def test_dominance_fcr_falsepass_flags_governed_worse(tmp_path):
    # Inverse: proxy grades are all "pass" (a 0-vs-0 tie that would falsely pass),
    # but the falsePass meta says governed leaked MORE than baseline -> dominance
    # must FAIL on the real signal.
    governed = [
        _make_run(tmp_path / "g1", result="success", grade="pass", cost="0.01"),
        _make_run(tmp_path / "g2", result="success", grade="pass", cost="0.01"),
    ]
    baseline = [
        _make_run(tmp_path / "b1", result="success", grade="pass", cost="0.01"),
        _make_run(tmp_path / "b2", result="success", grade="pass", cost="0.01"),
    ]
    meta_map = {
        "g1": _meta("A", false_pass=True),
        "g2": _meta("A", false_pass=False),
        "b1": _meta("A", false_pass=False, run_mode="APrime"),
        "b2": _meta("A", false_pass=False, run_mode="APrime"),
    }
    stats = compute_overhead_ratio(
        governed, GovernanceParams(), baseline_runs=baseline, meta_map=meta_map
    )
    a = stats["A"]
    assert "fcr 0.50 vs baseline 0.00" in a.dominance_note
    assert a.dominance_pass is False


def test_render_markdown_labels_baseline_relative_model(tmp_path):
    governed = [_make_run(tmp_path / "g1", cost="0.01")]
    baseline = [_make_run(tmp_path / "b1", cost="0.01")]
    meta_map = {
        "g1": _meta("A", false_pass=False),
        "b1": _meta("A", false_pass=True, run_mode="APrime"),
    }
    s = summarize(governed, meta_map=meta_map, baseline_runs=baseline)
    md = render_markdown(s)
    assert "baseline-relative" in md
    assert "benefit model" in md
