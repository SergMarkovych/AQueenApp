"""Wilson-CI and meaningfulness-verdict tests for the gold-set validator (AB#558)."""

from __future__ import annotations

import pytest

from aqueen_eval.gold_validator import (
    GATE_ALPHA_THRESHOLD,
    analyze,
    render_text,
    wilson_interval,
)


def _case(cid: str, classification: str, trap_type: str = "none") -> dict:
    return {
        "id": cid,
        "trap_type": trap_type,
        "expected": "pass",
        "actual": "pass",
        "floor": "concerns",
        "classification": classification,
    }


def _report(classifications: list[tuple[str, str]], *, verifier: str = "v-test") -> dict:
    """classifications: list of (classification, trap_type)."""
    cases = [_case(f"c{i}", cls, trap) for i, (cls, trap) in enumerate(classifications)]
    return {
        "cases": cases,
        "summary": {
            "alpha": 0.0,
            "false_pass_rate": 0.0,
            "false_block_rate": 0.0,
            "total": len(cases),
            "matches": sum(1 for cls, _ in classifications if cls == "match"),
            "by_trap_type": [],
            "verifier_version": verifier,
            "label_source": "seed",
        },
    }


# ---- Wilson CI correctness ---------------------------------------------------

def test_wilson_textbook_8_of_10():
    # Standard worked example: 8/10 successes -> Wilson 95% CI ~ [0.49, 0.94].
    ci = wilson_interval(8, 10)
    assert ci.point == pytest.approx(0.8)
    assert ci.lower == pytest.approx(0.490, abs=0.005)
    assert ci.upper == pytest.approx(0.943, abs=0.005)


def test_wilson_stays_in_unit_interval_at_extremes():
    # Wald would give zero width here; Wilson must not, and must not escape [0,1].
    all_success = wilson_interval(7, 7)
    assert all_success.point == 1.0
    assert all_success.upper <= 1.0
    assert all_success.lower < 1.0  # non-degenerate

    none = wilson_interval(0, 7)
    assert none.point == 0.0
    assert none.lower >= 0.0
    assert none.upper > 0.0  # non-degenerate


def test_wilson_zero_n_is_degenerate_not_a_crash():
    ci = wilson_interval(0, 0)
    assert ci.n == 0
    assert (ci.point, ci.lower, ci.upper) == (0.0, 0.0, 0.0)


def test_wilson_rejects_impossible_counts():
    with pytest.raises(ValueError):
        wilson_interval(8, 5)
    with pytest.raises(ValueError):
        wilson_interval(-1, 5)


# ---- Meaningfulness verdict --------------------------------------------------

def test_n7_seed_flags_gate_not_meaningful():
    # 6 matches / 7 -> alpha point ~0.857 (passes the 0.80 gate point-estimate),
    # but the Wilson lower bound (~0.487) sits well under 0.80.
    report = _report([("match", "none")] * 6 + [("false_pass", "none")])
    stats = analyze(report)

    assert stats.overall.n == 7
    assert stats.overall.alpha.point == pytest.approx(6 / 7, abs=1e-6)
    assert stats.gate_point_pass is True
    assert stats.overall.alpha.lower < GATE_ALPHA_THRESHOLD
    assert stats.gate_meaningful is False


def test_large_n_flags_gate_meaningful():
    # 450 matches / 500 -> alpha 0.90, Wilson lower ~0.871 >= 0.80.
    report = _report([("match", "none")] * 450 + [("false_pass", "none")] * 50)
    stats = analyze(report)

    assert stats.overall.n == 500
    assert stats.overall.alpha.point == pytest.approx(0.9)
    assert stats.overall.alpha.lower >= GATE_ALPHA_THRESHOLD
    assert stats.gate_point_pass is True
    assert stats.gate_meaningful is True


def test_low_point_estimate_also_not_meaningful():
    # Point estimate itself below the gate -> neither point nor CI passes.
    report = _report([("match", "none")] * 3 + [("false_pass", "none")] * 4)
    stats = analyze(report)
    assert stats.gate_point_pass is False
    assert stats.gate_meaningful is False


# ---- Classification bookkeeping ----------------------------------------------

def test_counts_derive_from_classifications_overall_and_per_trap():
    report = _report([
        ("match", "all_pass"),
        ("match", "all_pass"),
        ("false_pass", "all_pass"),
        ("false_block", "edit_clean"),
        ("match", "edit_clean"),
    ])
    stats = analyze(report)

    assert stats.overall.n == 5
    assert stats.overall.alpha.successes == 3
    assert stats.overall.false_pass_rate.successes == 1
    assert stats.overall.false_block_rate.successes == 1

    by_label = {t.label: t for t in stats.by_trap_type}
    assert set(by_label) == {"all_pass", "edit_clean"}
    assert by_label["all_pass"].n == 3
    assert by_label["all_pass"].alpha.successes == 2
    assert by_label["all_pass"].false_pass_rate.successes == 1
    assert by_label["edit_clean"].n == 2
    assert by_label["edit_clean"].false_block_rate.successes == 1


def test_unknown_classification_rejected():
    report = _report([("bogus", "none")])
    with pytest.raises(ValueError):
        analyze(report)


# ---- Render ------------------------------------------------------------------

def test_render_text_surfaces_not_meaningful_verdict_for_seed():
    report = _report([("match", "none")] * 6 + [("false_pass", "none")])
    text = render_text(analyze(report))
    assert "gate_meaningful = False" in text
    assert "point-estimate-only" in text or "point-only" in text
    assert "§13.2" in text
    assert "Wilson 95% CI" in text


def test_render_text_surfaces_meaningful_verdict_for_large_n():
    report = _report([("match", "none")] * 450 + [("false_pass", "none")] * 50)
    text = render_text(analyze(report))
    assert "gate_meaningful = True" in text
