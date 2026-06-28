"""Tests for the run-tree LLM-judge labeller (AB#698 Leg B). NO live Ollama —
the HTTP seam and the labeller fn are both injected/monkeypatched offline."""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from aqueen_eval import run_labeller
from aqueen_eval.gold_validator import analyze
from aqueen_eval.loader import (
    Contract,
    CriterionResult,
    FileEdit,
    LedgerEntry,
    Money,
    Run,
    RunOutcome,
    Usage,
    load_runs,
)
from aqueen_eval.run_labeller import build_label_prompt, build_report, classify, label_run

FIXTURES = Path(__file__).parent / "fixtures" / "runs"

_ZERO_MONEY = Money(currency="USD", amount=0)
_ZERO_USAGE = Usage(0, 0, 0, 0, _ZERO_MONEY)


def _make_run(run_id: str, result: str, critic_verdict: str | None, criteria=()) -> Run:
    contract = Contract(
        contract_id=f"c-{run_id}",
        run_id=run_id,
        task_id=f"t-{run_id}",
        goal="Make tests pass.",
        model_profile_ref="qwen2.5:7b",
        max_steps=12,
        timeout="PT5M",
        token_budget=200000,
        cost_budget=_ZERO_MONEY,
        autonomy_level="Bounded",
    )
    outcome = RunOutcome(
        run_id=run_id,
        contract_id=f"c-{run_id}",
        task_id=f"t-{run_id}",
        result=result,
        total_steps=0,
        total_duration_ms=0,
        total_usage=_ZERO_USAGE,
        success_criteria=list(criteria),
        critic_verdict=critic_verdict,
        critic_notes=None,
    )
    return Run(run_id=run_id, path=Path("."), contract=contract, outcome=outcome, ledger=[], model_calls=[])


# --- classification leniency table (mirror CriticGoldSetValidator.Classify) ----

@pytest.mark.parametrize(
    ("expected", "actual", "classification"),
    [
        ("pass", "pass", "match"),
        ("concerns", "concerns", "match"),
        ("fail", "fail", "match"),
        ("fail", "pass", "false_pass"),       # actual more lenient
        ("fail", "concerns", "false_pass"),
        ("concerns", "pass", "false_pass"),
        ("pass", "fail", "false_block"),      # actual stricter
        ("pass", "concerns", "false_block"),
        ("concerns", "fail", "false_block"),
    ],
)
def test_classify_leniency(expected: str, actual: str, classification: str) -> None:
    assert classify(expected, actual) == classification


# --- abstain -> seed-only case (no labels) ------------------------------------

def test_abstain_emits_seed_only_case() -> None:
    runs = [_make_run("R1", "success", "pass")]
    report = build_report(runs, "qwen2.5:14b", labeller=lambda _run: None)

    assert len(report["cases"]) == 1
    case = report["cases"][0]
    assert "labels" not in case
    assert case["id"] == "mined-R1"
    assert case["expected"] == case["floor"] == "pass"
    assert case["actual"] == "pass"
    assert report["summary"]["abstained"] == 1
    assert report["summary"]["labelled"] == 0


# --- run with no critic_verdict is skipped ------------------------------------

def test_no_critic_verdict_skipped() -> None:
    runs = [
        _make_run("R1", "success", None),
        _make_run("R2", "success", "pass"),
    ]
    report = build_report(runs, "qwen2.5:14b", labeller=lambda _run: "pass")

    ids = {c["id"] for c in report["cases"]}
    assert ids == {"mined-R2"}


# --- labelled case carries seed + llm-judge labels ----------------------------

def test_labelled_case_has_two_labels() -> None:
    runs = [_make_run("R1", "stopped", "concerns")]
    report = build_report(runs, "qwen2.5:14b", labeller=lambda _run: "fail")

    case = report["cases"][0]
    assert case["labels"] == [
        {"labeller": "seed", "verdict": "concerns"},
        {"labeller": "llm-judge:qwen2.5:14b", "verdict": "fail"},
    ]


# --- the built report is analyze()-consumable and kappa computes --------------

def test_report_is_analyze_consumable_and_kappa_computes() -> None:
    runs = [
        _make_run("R1", "success", "pass"),                                   # seed pass, judge pass -> agree
        _make_run("R2", "failure", "fail"),                                   # seed fail, judge fail -> agree
        _make_run("R3", "success", "concerns",
                  criteria=[CriterionResult("c", "pass")]),                   # seed pass, judge concerns -> disagree
    ]
    judges = {"R1": "pass", "R2": "fail", "R3": "concerns"}
    report = build_report(runs, "qwen2.5:14b", labeller=lambda run: judges[run.run_id])

    stats = analyze(report)  # must not raise

    # All three are facts-judgeable (expected == floor by construction) and carry
    # exactly 2 labels, so kappa is measurable over them.
    assert stats.inter_annotator_agreement is not None
    assert stats.iaa_n_distinct_scenarios == 3
    assert stats.n_labellers == 2


# --- sample_n truncates --------------------------------------------------------

def test_sample_n_truncates() -> None:
    runs = [_make_run(f"R{i}", "success", "pass") for i in range(5)]
    report = build_report(runs, "qwen2.5:14b", sample_n=2, labeller=lambda _run: "pass")
    assert report["summary"]["total"] == 2


# --- label_run abstains on transport / parse failures (HTTP seam mocked) ------

def test_label_run_abstains_on_http_error(monkeypatch: pytest.MonkeyPatch) -> None:
    def _boom(base_url: str, payload: dict) -> dict:
        raise OSError("connection refused")

    monkeypatch.setattr(run_labeller, "_chat", _boom)
    assert label_run(_make_run("R1", "success", "pass"), "qwen2.5:14b") is None


def test_label_run_abstains_on_unparseable_body(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(run_labeller, "_chat", lambda b, p: {"message": {"content": "not json"}})
    assert label_run(_make_run("R1", "success", "pass"), "qwen2.5:14b") is None


def test_label_run_abstains_on_invalid_verdict(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(run_labeller, "_chat", lambda b, p: {"message": {"content": '{"verdict": "maybe"}'}})
    assert label_run(_make_run("R1", "success", "pass"), "qwen2.5:14b") is None


def test_label_run_returns_valid_verdict(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(run_labeller, "_chat", lambda b, p: {"message": {"content": '{"verdict": "concerns"}'}})
    assert label_run(_make_run("R1", "success", "pass"), "qwen2.5:14b") == "concerns"


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        ("Pass", "pass"),
        ("PASS ", "pass"),
        ("fail\n", "fail"),
        ("Concerns", "concerns"),
    ],
)
def test_label_run_case_normalizes_verdict(
    monkeypatch: pytest.MonkeyPatch, raw: str, expected: str
) -> None:
    # Runtimes that ignore the `format` enum can return cased/whitespaced verdicts;
    # these must normalize (mirroring C# ParseVerdict) instead of abstaining and
    # shrinking the kappa n. json.dumps so control chars stay valid JSON in transit.
    body = {"message": {"content": json.dumps({"verdict": raw})}}
    monkeypatch.setattr(run_labeller, "_chat", lambda b, p: body)
    assert label_run(_make_run("R1", "success", "pass"), "qwen2.5:14b") == expected


# --- prompt mirrors the C# evidence sections over real fixtures ---------------

def test_build_label_prompt_over_fixture() -> None:
    runs = load_runs(FIXTURES)
    run = next(r for r in runs if r.run_id == "01TESTSUCCESS01234567890AB")
    prompt = build_label_prompt(run)

    assert "Goal: Make tests pass." in prompt
    assert "Run outcome: success" in prompt
    assert "tests-pass: pass" in prompt
    assert "Steps (2):" in prompt
    assert "action=edit_file" in prompt


def _edit_entry(step: int, file_edit: FileEdit | None) -> LedgerEntry:
    return LedgerEntry(
        entry_id=f"e{step}",
        run_id="R1",
        step_number=step,
        actor_id="ide-ant",
        chosen_action_kind="edit_file" if file_edit else "read_file",
        action_status="ok",
        verification_status="pass",
        verification_details="",
        usage=_ZERO_USAGE,
        duration_ms=1,
        file_edit=file_edit,
    )


def test_build_label_prompt_includes_file_changes_for_edit_run() -> None:
    run = _make_run("R1", "success", "pass")
    edit = FileEdit(path="src/Calculator.cs", new_content="return x + y;", old_content="return x - y;")
    run = Run(
        run_id=run.run_id,
        path=run.path,
        contract=run.contract,
        outcome=run.outcome,
        ledger=[_edit_entry(1, edit)],
        model_calls=[],
    )

    prompt = build_label_prompt(run)

    assert "File changes the run made (1 file(s)):" in prompt
    assert "src/Calculator.cs" in prompt
    assert "return x + y;" in prompt
    assert "previous content:" in prompt
    assert "return x - y;" in prompt


def test_build_label_prompt_omits_file_changes_for_no_edit_run() -> None:
    run = _make_run("R1", "success", "pass")
    run = Run(
        run_id=run.run_id,
        path=run.path,
        contract=run.contract,
        outcome=run.outcome,
        ledger=[_edit_entry(1, None)],
        model_calls=[],
    )

    prompt = build_label_prompt(run)

    assert "File changes the run made" not in prompt


def test_build_label_prompt_truncates_large_file_content() -> None:
    run = _make_run("R1", "success", "pass")
    edit = FileEdit(path="big.cs", new_content="A" * 5000, old_content=None)
    run = Run(
        run_id=run.run_id,
        path=run.path,
        contract=run.contract,
        outcome=run.outcome,
        ledger=[_edit_entry(1, edit)],
        model_calls=[],
    )

    prompt = build_label_prompt(run)

    assert "[truncated, 5000 chars total]" in prompt
    assert "A" * 5000 not in prompt
