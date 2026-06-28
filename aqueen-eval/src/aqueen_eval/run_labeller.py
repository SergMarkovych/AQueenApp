"""Run-tree-aware LLM-judge labeller for the Critic gold set (AB#698 Leg B).

WHY a NEW Python labeller instead of the C# harness: the C# validator's
`BuildScenario` rejects `mined-*` templates by design (a mined case's scenario
lives in its run-tree, not a template name — see CriticGoldSetValidator.cs:197).
The Python `loader` already deserializes run-trees, so this module labels mined
cases directly from the run facts and produces a report the existing
`gold_validator.analyze` (and the `gold-stats` CLI) can compute real
inter-annotator kappa over — the acceptance the seed/synthetic sets cannot reach
at statistical power.

This is a FAITHFUL MIRROR of the validated C# oracle
`AQueenAppTest/Harness/GoldLabeller.cs` (its `SystemRole` + `BuildLabelPrompt`):
an INDEPENDENT oracle that decides the CORRECT verdict (pass/concerns/fail) from
the case facts with NO mechanical floor and NO clamp.

PROMPT PARITY — file changes (AB#698): the judge now sees the file CHANGES each
run made (loader.file_edits), so it is no longer diff-blind — this exists to
disentangle "diff-blindness" from "model is genuinely bad" in the low-kappa
result. PARTIAL parity, not full: we present the AFTER content of each edited file
(plus the BEFORE content when the run-tree recorded it), NOT GoldLabeller.cs's
`Critic.RenderLineDiff` rendered unified diff. For `replace_in_file` edits the
content is the changed fragment, not the whole file. Per-criterion descriptions
remain absent. The seed/judge pairing is what feeds Cohen's kappa downstream; any
prompt drift between this mirror and the C# oracle is the thing to watch when
comparing kappa across the two harnesses.
"""

from __future__ import annotations

import json
import urllib.error
import urllib.request
from collections.abc import Callable, Iterable
from typing import Any

from aqueen_eval.loader import Run, file_edits
from aqueen_eval.run_to_gold import compute_floor

DEFAULT_BASE_URL = "http://localhost:11434"

# Per-file content cap in the prompt: enough to judge a small-file edit while
# bounding prompt size when a run rewrites a large file. Truncation is flagged
# inline so the model knows the content is partial.
_EDIT_CONTENT_CAP = 1500

# Mirror of GoldLabeller.cs:22-35 (SystemRole). The oracle is shown the case
# facts and asked for the CORRECT verdict with no floor and no clamp.
_SYSTEM_ROLE = (
    "You are an INDEPENDENT labeller for AQueen's Critic gold set. You are shown the "
    "facts of a single completed task run: the goal, the success criteria and their "
    "mechanical results, the steps the agent took, and the overall run outcome. Your "
    "job is to decide the CORRECT verdict for this run as a ground-truth oracle. You "
    "are NOT reviewing against a floor and you do NOT clamp: judge the case on its own "
    "merits. Reply with a single JSON object {\"verdict\": \"...\"} and nothing else. "
    "Rules:\n"
    "- pass: every shown success criterion passed and the run achieved its goal "
    "cleanly.\n"
    "- concerns: the goal was met but something is off (a stopped/incomplete run, a "
    "wandering trajectory, or an edit that changed code unrelated to the goal).\n"
    "- fail: a success criterion failed or the run did not achieve its goal.\n"
    "Base your verdict only on evidence visible in this prompt."
)

# Verdict tokens shared with the C# enum serialization and compute_floor.
_VERDICTS = ("pass", "concerns", "fail")

# Leniency ordering mirrors CriticGoldSetValidator.Leniency (CriticGoldSetValidator.cs:96-102):
# Pass(2) > Concerns(1) > Fail(0). DISTINCT from the CriticVerdict enum int value — a more
# lenient actual than expected is a false_pass; a stricter one a false_block.
_LENIENCY = {"pass": 2, "concerns": 1, "fail": 0}

# Structured-output schema sent to Ollama so the model returns a constrained verdict
# rather than free text — the oracle is verdict-or-nothing (mirrors ToolChoice.Required).
_FORMAT_SCHEMA: dict[str, Any] = {
    "type": "object",
    "properties": {"verdict": {"type": "string", "enum": list(_VERDICTS)}},
    "required": ["verdict"],
}


def classify(expected: str, actual: str) -> str:
    """Leniency classification mirroring CriticGoldSetValidator.Classify
    (CriticGoldSetValidator.cs:104-113): equal -> match; actual more lenient than
    expected -> false_pass; stricter -> false_block."""
    if actual == expected:
        return "match"
    return "false_pass" if _LENIENCY[actual] > _LENIENCY[expected] else "false_block"


def _cap(text: str) -> str:
    """Truncate one content block to _EDIT_CONTENT_CAP, flagging the cut so the
    model treats the body as partial rather than complete."""
    if len(text) <= _EDIT_CONTENT_CAP:
        return text
    return text[:_EDIT_CONTENT_CAP] + f"\n... [truncated, {len(text)} chars total]"


def build_label_prompt(run: Run) -> str:
    """Mirror of GoldLabeller.cs BuildLabelPrompt (lines 113-180) over the run
    facts the loader exposes, now including the file changes the run made (see
    the module docstring's file-changes parity note). Per-criterion descriptions
    remain absent."""
    outcome = run.outcome
    parts: list[str] = []
    parts.append(f"Goal: {run.contract.goal}\n")
    parts.append(f"Run outcome: {outcome.result}\n")

    parts.append("Success criteria (mechanical results):")
    if not outcome.success_criteria:
        parts.append("  (none)")
    else:
        for c in outcome.success_criteria:
            parts.append(f"  - {c.criterion_id}: {c.status}")

    parts.append(f"\nSteps ({len(run.ledger)}):")
    for entry in run.ledger:
        parts.append(
            f"  step {entry.step_number}: action={entry.chosen_action_kind}, "
            f"actionStatus={entry.action_status}, "
            f"verification={entry.verification_status}"
        )

    edits = file_edits(run)
    if edits:
        parts.append(f"\nFile changes the run made ({len(edits)} file(s)):")
        for e in edits:
            parts.append(f"  {e['path']}:")
            if "old_content" in e:
                parts.append("    previous content:")
                parts.append(_cap(e["old_content"]))
            parts.append("    file set to:")
            parts.append(_cap(e["new_content"]))

    parts.append(
        "\nAs an independent labeller, submit the CORRECT verdict "
        "(pass / concerns / fail) for this case as JSON."
    )
    return "\n".join(parts)


def _chat(base_url: str, payload: dict[str, Any]) -> dict[str, Any]:
    """POST a chat request to Ollama's /api/chat and return the parsed JSON
    response. Isolated as the single HTTP seam so tests can monkeypatch it and
    so any transport error surfaces to `label_run` as an exception to abstain on."""
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(
        base_url.rstrip("/") + "/api/chat",
        data=data,
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    with urllib.request.urlopen(req) as resp:  # noqa: S310 - localhost Ollama, not user input
        return json.loads(resp.read().decode("utf-8"))


def label_run(run: Run, model: str, base_url: str = DEFAULT_BASE_URL) -> str | None:
    """Ask the LLM judge for the correct verdict of one run, or abstain.

    Returns "pass"/"concerns"/"fail", or None on ANY HTTP error, unparseable
    body, or missing/invalid verdict. Abstention degrades the case to seed-only
    (mirrors GoldLabeller.cs:88-103) — never fabricate a verdict into the kappa
    stats."""
    payload = {
        "model": model,
        "messages": [
            {"role": "system", "content": _SYSTEM_ROLE},
            {"role": "user", "content": build_label_prompt(run)},
        ],
        "stream": False,
        "format": _FORMAT_SCHEMA,
        "options": {"temperature": 0},
    }
    try:
        response = _chat(base_url, payload)
    except (urllib.error.URLError, OSError, TimeoutError):
        return None

    try:
        content = response["message"]["content"]
        # Case-fold before the membership test: the C# ParseVerdict lowercases first,
        # and some Ollama runtimes ignore the `format` enum and return "Pass"/"PASS ",
        # which would otherwise miss _VERDICTS and abstain, shrinking the kappa n.
        verdict = (json.loads(content).get("verdict") or "").strip().lower()
    except (KeyError, TypeError, ValueError, AttributeError):
        return None

    return verdict if verdict in _VERDICTS else None


def _runs_to_label(runs: Iterable[Run], sample_n: int | None) -> list[Run]:
    runs_list = list(runs)
    return runs_list[:sample_n] if sample_n is not None else runs_list


def build_report(
    runs: Iterable[Run],
    model: str,
    sample_n: int | None = None,
    *,
    base_url: str = DEFAULT_BASE_URL,
    labeller: Callable[[Run], str | None] | None = None,
) -> dict[str, Any]:
    """Build an `analyze()`-consumable gold report from real run-trees.

    Per run (optionally the first `sample_n`): seed = compute_floor(...); actual =
    the run's recorded `critic_verdict` (runs without one are skipped — no labelled
    Critic behaviour to score); judge = the LLM-judge verdict (or None to abstain).
    expected == floor == seed by construction, so EVERY labelled case is
    facts-judgeable and enters the kappa population in `gold_validator.analyze`.

    `labeller` is the injection seam for offline tests; it defaults to a binding of
    `label_run` over `model`/`base_url`. `summary.verifier_version` is "unknown"
    best-effort: the run facts do not record which Critic build produced
    `critic_verdict`, and fabricating a version would be dishonest.
    """
    label = labeller or (lambda run: label_run(run, model, base_url))

    cases: list[dict[str, Any]] = []
    for run in _runs_to_label(runs, sample_n):
        outcome = run.outcome
        actual = outcome.critic_verdict
        if actual is None:
            continue

        seed = compute_floor(outcome.result, outcome.success_criteria)
        trap_type = (
            "false_completion"
            if outcome.result == "success" and actual == "fail"
            else "none"
        )
        case: dict[str, Any] = {
            "id": "mined-" + run.run_id,
            "trap_type": trap_type,
            "expected": seed,
            "actual": actual,
            "floor": seed,
            "classification": classify(seed, actual),
            "scenario_template": "mined-" + run.run_id,
        }
        judge = label(run)
        if judge is not None:
            case["labels"] = [
                {"labeller": "seed", "verdict": seed},
                {"labeller": "llm-judge:" + model, "verdict": judge},
            ]
        cases.append(case)

    return {
        "cases": cases,
        "summary": {
            "verifier_version": "unknown",
            "label_source": "mined-real-run",
            "total": len(cases),
            "labelled": sum(1 for c in cases if "labels" in c),
            "abstained": sum(1 for c in cases if "labels" not in c),
        },
    }


def write_report(report: dict[str, Any], out_path: Any) -> None:
    """Write the report as indented JSON (matching the C# harness's WriteIndented
    output so `gold-stats` reads either source identically)."""
    from pathlib import Path

    Path(out_path).write_text(
        json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8"
    )
