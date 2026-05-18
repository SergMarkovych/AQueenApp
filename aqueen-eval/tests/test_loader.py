"""Parser-level tests against the synthetic run fixtures."""

from __future__ import annotations

from decimal import Decimal
from pathlib import Path

import pytest

from aqueen_eval.loader import load_run, load_runs

FIXTURES = Path(__file__).parent / "fixtures" / "runs"
SUCCESS_RUN = FIXTURES / "01TESTSUCCESS01234567890AB"
FAILURE_RUN = FIXTURES / "01TESTFAILURE01234567890CD"


def test_load_run_success_fixture_parses_all_files():
    run = load_run(SUCCESS_RUN)

    assert run.run_id == "01TESTSUCCESS01234567890AB"
    assert run.contract.goal == "Make tests pass."
    assert run.contract.model_profile_ref == "qwen2.5:7b"
    assert run.outcome.result == "success"
    assert run.outcome.critic_verdict == "pass"
    assert run.outcome.total_usage.cost.amount == Decimal("0.000000")
    assert run.outcome.total_usage.cost.currency == "USD"

    # Two ledger entries: read_file then edit_file
    assert [e.chosen_action_kind for e in run.ledger] == ["read_file", "edit_file"]
    assert all(e.action_status == "ok" for e in run.ledger)
    assert run.ledger[1].verification_status == "pass"

    # Three model calls: two for ide-ant, one for critic
    assert len(run.model_calls) == 3
    assert {m.caller_actor_id for m in run.model_calls} == {"ide-ant", "critic"}


def test_load_run_failure_fixture_captures_error_status():
    run = load_run(FAILURE_RUN)

    assert run.outcome.result == "failure"
    assert run.outcome.critic_verdict == "concerns"
    assert run.contract.model_profile_ref == "qwen3-vl:8b"

    assert len(run.ledger) == 1
    entry = run.ledger[0]
    assert entry.chosen_action_kind == "edit_file"
    assert entry.action_status == "error"
    assert entry.verification_status == "fail"


def test_load_run_semantic_grade_optional_omitted_in_pre_ab22_fixtures():
    # The fixture predates AB#22; outcome.json has no semanticGrade field.
    # Loader must default to None rather than crash.
    run = load_run(SUCCESS_RUN)
    assert run.outcome.semantic_grade is None
    assert run.outcome.semantic_grade_notes is None


def test_load_runs_skips_partial_run_directory():
    runs = load_runs(FIXTURES)
    # `01PARTIAL...` has only outcome.json (no contract.json) — must be skipped.
    # `01ZEROSTEP...` has contract + outcome but no ledger/model-calls — must be INCLUDED.
    run_ids = {r.run_id for r in runs}
    assert run_ids == {
        "01TESTSUCCESS01234567890AB",
        "01TESTFAILURE01234567890CD",
        "01ZEROSTEPNOTOOLCALL000000",
    }


def test_load_run_zero_step_failure_treats_missing_ledger_as_empty():
    """0-step terminal failures (model emits no tool call on first turn) don't
    write ledger.jsonl or model-calls.jsonl. The loader must still surface the
    run so failure modes are visible in the eval summary. Tonight's
    qwen2.5-coder:14b and devstral:24b runs hit exactly this shape; the prior
    loader silently dropped them, hiding 40% of the bake-off results."""
    run = load_run(FIXTURES / "01ZEROSTEPNOTOOLCALL000000")

    assert run.run_id == "01ZEROSTEPNOTOOLCALL000000"
    assert run.outcome.result == "failure"
    assert run.outcome.total_steps == 0
    assert run.ledger == []
    assert run.model_calls == []


def test_load_runs_on_nonexistent_directory_returns_empty(tmp_path):
    assert load_runs(tmp_path / "does-not-exist") == []


def test_load_runs_strips_utf8_bom(tmp_path):
    """Files emitted by .NET with BOM-encoded UTF-8 must still parse cleanly.
    The C# RunStore explicitly suppresses BOM but the eval pipeline can also
    be pointed at runs from other tools; tolerate both."""
    bom_run = tmp_path / "01BOMTEST00000000000000000"
    bom_run.mkdir(parents=True)

    bom = b"\xef\xbb\xbf"
    src = SUCCESS_RUN
    for name in ("contract.json", "outcome.json", "ledger.jsonl", "model-calls.jsonl"):
        body = (src / name).read_bytes()
        (bom_run / name).write_bytes(bom + body)

    run = load_run(bom_run)
    # Run was parsed despite the BOM; content matches the original fixture.
    assert run.outcome.result == "success"
    assert len(run.ledger) == 2
