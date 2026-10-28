"""Parser-level tests against the synthetic run fixtures."""

from __future__ import annotations

from decimal import Decimal
from pathlib import Path

import pytest

import json

from aqueen_eval.loader import (
    RunMeta,
    build_run_class_map,
    build_run_meta_map,
    file_edits,
    load_run,
    load_runs,
)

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


def _ledger_entry(step: int, action: dict) -> dict:
    """Minimal ledger entry with the fields the parser requires plus a custom
    chosenAction, so a test can inject an edit action carrying content."""
    return {
        "entryId": f"01TESTEDIT0000000000000E{step}",
        "runId": "01TESTEDIT01234567890000AB",
        "taskId": "01TESTEDITTASK00000000000A",
        "contractId": "01TESTEDITCNTRCT000000000A",
        "stepNumber": step,
        "actorId": "ide-ant",
        "chosenAction": action,
        "actualResult": {"status": "ok", "output": {}, "durationMs": 1},
        "verificationResult": {"status": "pass", "details": "", "criteriaResults": []},
        "usage": {
            "inputTokens": 1,
            "outputTokens": 1,
            "cacheReadTokens": 0,
            "cacheCreationTokens": 0,
            "cost": {"currency": "USD", "amount": "0.000000"},
        },
    }


def test_file_edits_extracts_path_and_content_from_edit_action(tmp_path):
    """An edit_file action with newContent/oldContent surfaces as a FileEdit with
    a true before/after; a read_file in the same run contributes nothing."""
    run_dir = tmp_path / "01TESTEDIT01234567890000AB"
    run_dir.mkdir()
    for name in ("contract.json", "outcome.json"):
        (run_dir / name).write_text((SUCCESS_RUN / name).read_text(encoding="utf-8"), encoding="utf-8")

    ledger = [
        _ledger_entry(1, {"kind": "read_file", "input": {"path": "src/Calculator.cs"}}),
        _ledger_entry(
            2,
            {
                "kind": "edit_file",
                "input": {
                    "path": "src/Calculator.cs",
                    "oldContent": "return x - y;",
                    "newContent": "return x + y;",
                },
            },
        ),
    ]
    (run_dir / "ledger.jsonl").write_text(
        "\n".join(json.dumps(e) for e in ledger), encoding="utf-8"
    )

    run = load_run(run_dir)
    edits = file_edits(run)

    assert len(edits) == 1
    assert edits[0]["path"] == "src/Calculator.cs"
    assert edits[0]["new_content"] == "return x + y;"
    assert edits[0]["old_content"] == "return x - y;"
    # The matching LedgerEntry also carries the structured edit.
    assert run.ledger[1].file_edit is not None
    assert run.ledger[1].file_edit.new_content == "return x + y;"


def test_load_run_skips_compiler_control_plane_entries(tmp_path):
    """ADR-0022: the compiler's step-0 events share ledger.jsonl but are not steps, so
    step and action-kind counts must not see them."""
    run_dir = tmp_path / "01TESTEDIT01234567890000AB"
    run_dir.mkdir()
    for name in ("contract.json", "outcome.json"):
        (run_dir / name).write_text((SUCCESS_RUN / name).read_text(encoding="utf-8"), encoding="utf-8")
    control = _ledger_entry(0, {"kind": "ask_owner", "input": {"event": "contract.compiled"}})
    control["actorId"] = "control-plane/contract-compiler"
    ledger = [control, _ledger_entry(1, {"kind": "read_file", "input": {"path": "src/Calculator.cs"}})]
    (run_dir / "ledger.jsonl").write_text("\n".join(json.dumps(e) for e in ledger), encoding="utf-8")

    run = load_run(run_dir)

    assert len(run.ledger) == 1
    assert run.ledger[0].chosen_action_kind == "read_file"


def test_file_edits_handles_replace_in_file_string_fields(tmp_path):
    """`replace_in_file` carries the changed fragment under oldString/newString
    rather than oldContent/newContent — both kinds must normalize identically."""
    run_dir = tmp_path / "01TESTRPL012345678900000AB"
    run_dir.mkdir()
    for name in ("contract.json", "outcome.json"):
        (run_dir / name).write_text((SUCCESS_RUN / name).read_text(encoding="utf-8"), encoding="utf-8")

    ledger = [
        _ledger_entry(
            1,
            {
                "kind": "replace_in_file",
                "input": {
                    "path": "src/Calculator.cs",
                    "oldString": "x - y",
                    "newString": "x + y",
                },
            },
        )
    ]
    (run_dir / "ledger.jsonl").write_text(json.dumps(ledger[0]), encoding="utf-8")

    edits = file_edits(load_run(run_dir))
    assert edits == [{"path": "src/Calculator.cs", "new_content": "x + y", "old_content": "x - y"}]


def test_file_edits_counts_create_file_as_an_edit(tmp_path):
    """AB#867: `create_file` carries the whole new file under `content` and has no
    before-image, so it surfaces as a FileEdit with no old_content."""
    run_dir = tmp_path / "01TESTCRT012345678900000AB"
    run_dir.mkdir()
    for name in ("contract.json", "outcome.json"):
        (run_dir / name).write_text((SUCCESS_RUN / name).read_text(encoding="utf-8"), encoding="utf-8")

    entry = _ledger_entry(
        1,
        {"kind": "create_file", "input": {"path": "src/Multiplier.cs", "content": "class Multiplier { }"}},
    )
    (run_dir / "ledger.jsonl").write_text(json.dumps(entry), encoding="utf-8")

    edits = file_edits(load_run(run_dir))
    assert edits == [{"path": "src/Multiplier.cs", "new_content": "class Multiplier { }"}]


def test_file_edits_empty_for_read_only_run():
    """The success fixture's edit_file action carries only a path (no content),
    so it yields no extractable edit; a read-only/path-only run returns []."""
    assert file_edits(load_run(SUCCESS_RUN)) == []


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


# ---- build_run_class_map (AB#709: runId -> task class via bench results) ------

def _write_jsonl(path: Path, rows: list[str]) -> Path:
    path.write_text("\n".join(rows) + "\n", encoding="utf-8")
    return path


def test_build_run_class_map_parses_abc_prefix_and_misc(tmp_path):
    results = _write_jsonl(tmp_path / "results.jsonl", [
        '{"runId": "01A", "fixture": "A01_MultiStepOrderTotal"}',
        '{"runId": "01B", "fixture": "B02_FizzBuzz"}',
        '{"runId": "01C", "fixture": "C08_JournalPosting"}',
        '{"runId": "01D", "fixture": "SampleProject"}',
        '{"runId": "01E", "fixture": "MultiFileBug"}',
        '{"runId": "01F", "fixture": "RefactorRename"}',
    ])
    m = build_run_class_map([results])
    assert m == {
        "01A": "A", "01B": "B", "01C": "C",
        "01D": "misc", "01E": "misc", "01F": "misc",
    }


def test_build_run_class_map_skips_bad_and_incomplete_lines(tmp_path):
    results = _write_jsonl(tmp_path / "results.jsonl", [
        '{"runId": "01A", "fixture": "A01_Foo"}',
        '{ this is not valid json',          # malformed -> skipped, must not raise
        '{"fixture": "B01_Bar"}',            # no runId -> skipped
        '{"runId": "01C"}',                  # no fixture -> skipped
        '',                                  # blank -> skipped
        '{"runId": "01D", "fixture": "C03_Baz"}',
    ])
    m = build_run_class_map([results])
    assert m == {"01A": "A", "01D": "C"}


def test_build_run_class_map_merges_multiple_paths(tmp_path):
    a = _write_jsonl(tmp_path / "a.jsonl", ['{"runId": "01A", "fixture": "A01_Foo"}'])
    b = _write_jsonl(tmp_path / "b.jsonl", ['{"runId": "01B", "fixture": "B01_Bar"}'])
    m = build_run_class_map([a, b])
    assert m == {"01A": "A", "01B": "B"}


def test_build_run_class_map_missing_path_is_skipped(tmp_path):
    good = _write_jsonl(tmp_path / "results.jsonl", ['{"runId": "01A", "fixture": "A01_Foo"}'])
    m = build_run_class_map([tmp_path / "nope.jsonl", good])
    assert m == {"01A": "A"}


def test_build_run_class_map_lowercase_prefix_is_misc(tmp_path):
    # The regex is anchored on uppercase A/B/C only; a lowercase fixture name has
    # no A/B/C-number prefix and must bucket to misc, not "a".
    results = _write_jsonl(tmp_path / "results.jsonl", ['{"runId": "01A", "fixture": "a01_lower"}'])
    assert build_run_class_map([results]) == {"01A": "misc"}


# ---- build_run_meta_map (AB#711: runId -> category + falsePass + runMode) -----

def test_build_run_meta_map_parses_category_falsepass_runmode(tmp_path):
    results = _write_jsonl(tmp_path / "results.jsonl", [
        '{"runId": "01A", "fixture": "A01_Foo", "falsePass": true, "runMode": "APrime"}',
        '{"runId": "01B", "fixture": "B02_Bar", "falsePass": false, "runMode": "Governed"}',
        '{"runId": "01C", "fixture": "RefactorRename", "falsePass": true, "runMode": "APrime"}',
    ])
    m = build_run_meta_map([results])
    assert m == {
        "01A": RunMeta(category="A", false_pass=True, run_mode="APrime"),
        "01B": RunMeta(category="B", false_pass=False, run_mode="Governed"),
        "01C": RunMeta(category="misc", false_pass=True, run_mode="APrime"),
    }


def test_build_run_meta_map_defaults_when_fields_absent(tmp_path):
    # falsePass absent -> False; runMode absent -> ""; fixture absent -> "misc".
    results = _write_jsonl(tmp_path / "results.jsonl", [
        '{"runId": "01A", "fixture": "A01_Foo"}',
        '{"runId": "01B"}',
    ])
    m = build_run_meta_map([results])
    assert m == {
        "01A": RunMeta(category="A", false_pass=False, run_mode=""),
        "01B": RunMeta(category="misc", false_pass=False, run_mode=""),
    }


def test_build_run_meta_map_skips_missing_runid_and_bad_lines(tmp_path):
    # Only runId is required; malformed JSON and rows without runId are skipped
    # without raising.
    results = _write_jsonl(tmp_path / "results.jsonl", [
        '{"runId": "01A", "fixture": "A01_Foo", "falsePass": true, "runMode": "APrime"}',
        '{ not valid json',
        '{"fixture": "B01_Bar", "falsePass": true}',   # no runId -> skipped
        '',
        '{"runId": "01D", "fixture": "C03_Baz", "runMode": "Governed"}',
    ])
    m = build_run_meta_map([results])
    assert set(m) == {"01A", "01D"}
    assert m["01A"].false_pass is True
    assert m["01D"] == RunMeta(category="C", false_pass=False, run_mode="Governed")


def test_build_run_meta_map_missing_path_is_skipped(tmp_path):
    good = _write_jsonl(tmp_path / "results.jsonl",
                        ['{"runId": "01A", "fixture": "A01_Foo", "runMode": "APrime"}'])
    m = build_run_meta_map([tmp_path / "nope.jsonl", good])
    assert set(m) == {"01A"}


def test_build_run_meta_map_non_bool_falsepass_defaults_false(tmp_path):
    # A non-bool falsePass (e.g. a string) must not crash and must not count.
    results = _write_jsonl(tmp_path / "results.jsonl",
                           ['{"runId": "01A", "fixture": "A01_Foo", "falsePass": "true"}'])
    assert build_run_meta_map([results])["01A"].false_pass is False
