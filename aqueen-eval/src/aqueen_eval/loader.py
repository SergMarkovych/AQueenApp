"""Parse a `runs/<runId>/` tree off disk into typed dataclasses.

The on-disk JSON shapes were emitted by the C# Web API in `AQueenApp` — see
`AQueenApp/Engine/Persistence/RunStore.cs`. Encodings can be either plain
UTF-8 or UTF-8 with BOM (`encoding='utf-8-sig'` strips the BOM transparently).
"""

from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from decimal import Decimal
from pathlib import Path


@dataclass(frozen=True, slots=True)
class Money:
    currency: str
    amount: Decimal


@dataclass(frozen=True, slots=True)
class Usage:
    input_tokens: int
    output_tokens: int
    cache_read_tokens: int
    cache_creation_tokens: int
    cost: Money


@dataclass(frozen=True, slots=True)
class CriterionResult:
    criterion_id: str
    status: str  # pass | fail | partial


@dataclass(frozen=True, slots=True)
class FileEdit:
    """One file change a run made, extracted from an edit ledger entry's
    `chosenAction.input`. `old_content` is present because real run-trees record
    the before-state for both observed edit kinds (so a true before/after is
    available); it is still optional because older trees or path-only edit
    actions omit it. For `replace_in_file` these are the changed fragments, not
    the whole file; for `edit_file` they are the full file body."""
    path: str
    new_content: str
    old_content: str | None = None


@dataclass(frozen=True, slots=True)
class RunOutcome:
    run_id: str
    contract_id: str
    task_id: str
    result: str  # success | failure | stopped | ...
    total_steps: int
    total_duration_ms: int
    total_usage: Usage
    success_criteria: list[CriterionResult]
    critic_verdict: str | None
    critic_notes: str | None
    # ADR-0009 phase 2: observational semantic grade. Optional because old
    # run-trees (pre-AB#22) don't carry it; the grader also skips for empty
    # diffs or non-Success runs.
    semantic_grade: str | None = None  # pass | concerns | None
    semantic_grade_notes: str | None = None


@dataclass(frozen=True, slots=True)
class Contract:
    contract_id: str
    run_id: str
    task_id: str
    goal: str
    model_profile_ref: str
    max_steps: int
    timeout: str  # ISO 8601 duration, e.g. "PT5M" — kept as string for v1.
    token_budget: int
    cost_budget: Money
    autonomy_level: str


@dataclass(frozen=True, slots=True)
class LedgerEntry:
    entry_id: str
    run_id: str
    step_number: int
    actor_id: str
    chosen_action_kind: str
    action_status: str       # actualResult.status
    verification_status: str # verificationResult.status
    verification_details: str
    usage: Usage
    duration_ms: int
    file_edit: FileEdit | None = None


@dataclass(frozen=True, slots=True)
class ModelCall:
    call_id: str
    run_id: str
    step_number: int
    caller_actor_id: str
    model_id: str
    attempt: int
    duration_ms: int
    input_tokens: int
    output_tokens: int
    cache_read_tokens: int
    cache_creation_tokens: int
    cost: Money
    stop_reason: str
    outcome: str


@dataclass(frozen=True, slots=True)
class Run:
    run_id: str
    path: Path
    contract: Contract
    outcome: RunOutcome
    ledger: list[LedgerEntry]
    model_calls: list[ModelCall]


# ---- Parsing primitives ------------------------------------------------------

def _read_json(path: Path) -> dict:
    with path.open("r", encoding="utf-8-sig") as f:
        return json.load(f)


def _read_jsonl(path: Path) -> list[dict]:
    rows: list[dict] = []
    with path.open("r", encoding="utf-8-sig") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            rows.append(json.loads(line))
    return rows


def _money(d: dict) -> Money:
    return Money(currency=d["currency"], amount=Decimal(d["amount"]))


def _usage(d: dict) -> Usage:
    return Usage(
        input_tokens=int(d["inputTokens"]),
        output_tokens=int(d["outputTokens"]),
        cache_read_tokens=int(d.get("cacheReadTokens", 0)),
        cache_creation_tokens=int(d.get("cacheCreationTokens", 0)),
        cost=_money(d["cost"]),
    )


def _criterion(d: dict) -> CriterionResult:
    return CriterionResult(criterion_id=d["criterionId"], status=d["status"])


# ---- Top-level parsers -------------------------------------------------------

def _parse_outcome(d: dict) -> RunOutcome:
    return RunOutcome(
        run_id=d["runId"],
        contract_id=d["contractId"],
        task_id=d["taskId"],
        result=d["result"],
        total_steps=int(d["totalSteps"]),
        total_duration_ms=int(d["totalDurationMs"]),
        total_usage=_usage(d["totalUsage"]),
        success_criteria=[_criterion(c) for c in d.get("successCriteria", [])],
        critic_verdict=d.get("criticVerdict"),
        critic_notes=d.get("criticNotes"),
        semantic_grade=d.get("semanticGrade"),
        semantic_grade_notes=d.get("semanticGradeNotes"),
    )


def _parse_contract(d: dict) -> Contract:
    return Contract(
        contract_id=d["contractId"],
        run_id=d["runId"],
        task_id=d["taskId"],
        goal=d["goal"],
        model_profile_ref=d["modelProfileRef"],
        max_steps=int(d["maxSteps"]),
        timeout=d["timeout"],
        token_budget=int(d["tokenBudget"]),
        cost_budget=_money(d["costBudget"]),
        autonomy_level=d["autonomyLevel"],
    )


# Edit action kinds observed in real run-trees under AQueenApp/runs/*/ledger.jsonl
# (the loader's verified corpus): `edit_file` carries the full file body in
# oldContent/newContent; `replace_in_file` carries the changed fragment in
# oldString/newString; `create_file` (AB#867) carries the whole new file in
# `content` and has no before-image. Other kinds (read_file, run_tests, list_files,
# dir, file, ask_owner) make no file change. Kept as a set so an as-yet-unseen edit
# kind can be added without touching the parser.
_EDIT_KINDS = {"edit_file", "replace_in_file", "create_file"}


def _extract_file_edit(action: dict) -> FileEdit | None:
    """Pull a FileEdit out of an edit action's `input`, or None for non-edit
    actions / edits that carry no content (e.g. a path-only edit_file). The
    new/old content live under different keys per kind (newContent vs newString),
    so both are probed."""
    if action.get("kind") not in _EDIT_KINDS:
        return None
    inp = action.get("input") or {}
    path = inp.get("path")
    new_content = inp.get("newContent")
    if new_content is None:
        new_content = inp.get("newString")
    if new_content is None:
        new_content = inp.get("content")
    if not path or new_content is None:
        return None
    old_content = inp.get("oldContent")
    if old_content is None:
        old_content = inp.get("oldString")
    return FileEdit(
        path=str(path),
        new_content=str(new_content),
        old_content=str(old_content) if old_content is not None else None,
    )


def _is_control_plane(d: dict) -> bool:
    actor = d.get("actorId")
    return d.get("stepNumber") == 0 and isinstance(actor, str) and actor.startswith("control-plane/")


def _parse_ledger_entry(d: dict) -> LedgerEntry:
    action = d["chosenAction"]
    return LedgerEntry(
        entry_id=d["entryId"],
        run_id=d["runId"],
        step_number=int(d["stepNumber"]),
        actor_id=d["actorId"],
        chosen_action_kind=str(action["kind"]),
        action_status=str(d["actualResult"]["status"]),
        verification_status=str(d["verificationResult"]["status"]),
        verification_details=str(d["verificationResult"].get("details", "")),
        usage=_usage(d["usage"]),
        duration_ms=int(d["actualResult"].get("durationMs", 0)),
        file_edit=_extract_file_edit(action),
    )


def _parse_model_call(d: dict) -> ModelCall:
    return ModelCall(
        call_id=d["callId"],
        run_id=d["runId"],
        step_number=int(d["stepNumber"]),
        caller_actor_id=d["callerActorId"],
        model_id=d["modelId"],
        attempt=int(d["attempt"]),
        duration_ms=int(d["durationMs"]),
        input_tokens=int(d["inputTokens"]),
        output_tokens=int(d["outputTokens"]),
        cache_read_tokens=int(d.get("cacheReadTokens", 0)),
        cache_creation_tokens=int(d.get("cacheCreationTokens", 0)),
        cost=_money(d["cost"]),
        stop_reason=str(d["stopReason"]),
        outcome=str(d["outcome"]),
    )


def load_run(run_dir: Path) -> Run:
    """Parse one `runs/<runId>/` directory. Requires `contract.json` and
    `outcome.json`; `ledger.jsonl` and `model-calls.jsonl` are optional and
    treated as empty when missing — a 0-step terminal failure (model emitted
    no tool call on the first turn, loop bailed at step 0) doesn't write a
    ledger.jsonl, but the run is still a real outcome and must appear in the
    eval."""
    run_dir = Path(run_dir)
    contract = _parse_contract(_read_json(run_dir / "contract.json"))
    outcome = _parse_outcome(_read_json(run_dir / "outcome.json"))
    ledger_path = run_dir / "ledger.jsonl"
    model_calls_path = run_dir / "model-calls.jsonl"
    # ADR-0022: the compiler's step-0 control-plane events are not steps; skip them like
    # ControlPlaneLedger.IsControlPlane does, so step and action-kind counts are unchanged.
    ledger = [
        _parse_ledger_entry(d)
        for d in _read_jsonl(ledger_path)
        if not _is_control_plane(d)
    ] if ledger_path.exists() else []
    model_calls = [_parse_model_call(d) for d in _read_jsonl(model_calls_path)] if model_calls_path.exists() else []
    return Run(
        run_id=outcome.run_id,
        path=run_dir,
        contract=contract,
        outcome=outcome,
        ledger=ledger,
        model_calls=model_calls,
    )


_CLASS_PREFIX_RE = re.compile(r"^([ABC])\d")


def _fixture_to_class(fixture: str | None) -> str:
    r"""Map a bench `fixture` name to its task class.

    The leading A/B/C letter matched by ``^([ABC])\d`` wins (e.g.
    ``A01_MultiStepOrderTotal`` -> ``"A"``). Anything else — a missing fixture, a
    lowercase prefix, or a non-A/B/C name (``SampleProject``, ``MultiFileBug``,
    ``RefactorRename``, ...) — maps to ``"misc"``.
    """
    if not isinstance(fixture, str):
        return "misc"
    m = _CLASS_PREFIX_RE.match(fixture)
    return m.group(1) if m else "misc"


def _iter_results_rows(results_paths: list[Path]):
    """Yield each parseable JSON-object row across the given results.jsonl paths.

    A path that can't be opened is skipped; a malformed or non-object line is
    skipped — a bad line never aborts the scan. Later paths are yielded after
    earlier ones (callers relying on a dict overwrite get last-path-wins)."""
    for path in results_paths:
        try:
            handle = Path(path).open("r", encoding="utf-8-sig")
        except OSError:
            continue
        with handle as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    row = json.loads(line)
                except ValueError:
                    continue
                if isinstance(row, dict):
                    yield row


@dataclass(frozen=True, slots=True)
class RunMeta:
    """The bench-side signal for one run, joined on `runId`.

    `category` is the A/B/C/misc task class (see `_fixture_to_class`).
    `false_pass` is the verifier's ground-truth false-completion flag from
    `results.jsonl` (`falsePass`) — the real signal AB#711 monetises, distinct
    from the within-config suspect-pass proxy. `run_mode` is the arm label
    (`"Governed"` / `"APrime"` / ``""`` for legacy rows) used to split a mixed
    run set back into its two arms.
    """

    category: str
    false_pass: bool
    run_mode: str


def build_run_class_map(results_paths: list[Path]) -> dict[str, str]:
    r"""Join bench `results.jsonl` rows into a `runId -> task class` map.

    Each row maps ``row["runId"]`` to the leading A/B/C letter of
    ``row["fixture"]`` matched by ``^([ABC])\d`` (e.g. ``A01_MultiStepOrderTotal``
    -> ``"A"``). A fixture with no A/B/C-number prefix (``SampleProject``,
    ``MultiFileBug``, ``MisleadingSymptom``, ``RefactorRename``, ...) maps to
    ``"misc"``. Rows missing ``runId`` or ``fixture``, and any malformed JSON
    line, are skipped — a bad line never aborts the scan. Maps from every path
    are merged (a later path wins on a runId collision).

    This is the bridge that makes `task_class_of` non-degenerate on real runtime
    runs: those records carry a ULID task_id and no fixture.json, so the class is
    only recoverable by joining on the bench results (which carry both runId and
    the fixture name).

    Preserved for AB#709 callers; `build_run_meta_map` is the richer join that
    also carries `falsePass` + `runMode`.
    """
    out: dict[str, str] = {}
    for row in _iter_results_rows(results_paths):
        run_id = row.get("runId")
        fixture = row.get("fixture")
        # AB#709 contract: a row missing fixture is skipped entirely (not bucketed
        # as misc) — keep that, distinct from the meta map's missing-fixture rule.
        if not isinstance(run_id, str) or not isinstance(fixture, str):
            continue
        out[run_id] = _fixture_to_class(fixture)
    return out


def build_run_meta_map(results_paths: list[Path]) -> dict[str, RunMeta]:
    r"""Join bench `results.jsonl` rows into a `runId -> RunMeta` map.

    Richer sibling of `build_run_class_map`: each row contributes its task
    `category` (from `fixture`), the verifier `falsePass` flag (bool, default
    ``False`` when absent), and `runMode` (str, default ``""`` for legacy rows).
    Only `runId` is required; a row missing it is skipped. Malformed JSON, an
    unopenable path, and a non-object line are all skipped — a bad line never
    aborts the scan. Maps from every path are merged (a later path wins on a
    runId collision).
    """
    out: dict[str, RunMeta] = {}
    for row in _iter_results_rows(results_paths):
        run_id = row.get("runId")
        if not isinstance(run_id, str):
            continue
        false_pass = row.get("falsePass")
        run_mode = row.get("runMode")
        out[run_id] = RunMeta(
            category=_fixture_to_class(row.get("fixture")),
            false_pass=bool(false_pass) if isinstance(false_pass, bool) else False,
            run_mode=run_mode if isinstance(run_mode, str) else "",
        )
    return out


def load_runs(runs_root: Path) -> list[Run]:
    """Parse every `<runId>/` subdirectory under `runs_root` that has the
    core files (contract.json + outcome.json). Subdirectories missing either
    are skipped silently — a run can be on disk mid-write. ledger.jsonl and
    model-calls.jsonl are optional (see `load_run`)."""
    runs_root = Path(runs_root)
    out: list[Run] = []
    if not runs_root.is_dir():
        return out
    required = {"contract.json", "outcome.json"}
    for child in sorted(runs_root.iterdir()):
        if not child.is_dir():
            continue
        present = {p.name for p in child.iterdir() if p.is_file()}
        if not required.issubset(present):
            continue
        out.append(load_run(child))
    return out


def file_edits(run: Run) -> list[dict[str, str]]:
    """Return the file changes a run made, in ledger order, one dict per edit:
    `{path, new_content[, old_content]}`. `old_content` is included only when the
    run-tree recorded it. A run that only read files (or made no edits) returns
    []. This is the diff-evidence the LLM judge needs to stop being diff-blind."""
    edits: list[dict[str, str]] = []
    for entry in run.ledger:
        fe = entry.file_edit
        if fe is None:
            continue
        d: dict[str, str] = {"path": fe.path, "new_content": fe.new_content}
        if fe.old_content is not None:
            d["old_content"] = fe.old_content
        edits.append(d)
    return edits
