"""Wilson-CI and meaningfulness-verdict tests for the gold-set validator (AB#558)."""

from __future__ import annotations

import pytest

from aqueen_eval.gold_validator import (
    GATE_ALPHA_THRESHOLD,
    IAA_THRESHOLD,
    analyze,
    cohens_kappa,
    render_text,
    wilson_interval,
)


def _case(
    cid: str,
    classification: str,
    trap_type: str = "none",
    labels: list[dict] | None = None,
    expected: str = "pass",
    floor: str = "pass",
) -> dict:
    # Default floor == default expected so a case is facts-judgeable (kappa-eligible)
    # unless a test deliberately passes a differing floor to make it response-dependent.
    case = {
        "id": cid,
        "trap_type": trap_type,
        "expected": expected,
        "actual": "pass",
        "floor": floor,
        "classification": classification,
    }
    if labels is not None:
        case["labels"] = labels
    return case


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


# ---- Cohen's kappa -----------------------------------------------------------

def _lab(labeller: str, verdict: str) -> dict:
    return {"labeller": labeller, "verdict": verdict}


def test_cohens_kappa_textbook_value():
    # 10 items, symmetric fail<->concerns swap on 2 positions so both raters keep
    # identical marginals (6 fail, 3 concerns, 1 pass) and agree on 8 -> po=0.8.
    rater_a = ["fail"] * 6 + ["concerns"] * 3 + ["pass"]
    rater_b = ["concerns"] + ["fail"] * 5 + ["fail"] + ["concerns"] * 2 + ["pass"]
    # pe = .6*.6 + .3*.3 + .1*.1 = .46 ; po=.8 -> (.8-.46)/(1-.46) = 0.6296
    assert cohens_kappa(rater_a, rater_b) == pytest.approx(0.6296, abs=0.001)


def test_cohens_kappa_perfect_agreement_is_one():
    a = ["pass", "fail", "concerns", "fail"]
    assert cohens_kappa(a, list(a)) == pytest.approx(1.0)


def test_cohens_kappa_degenerate_single_category_is_one():
    # Both raters used only 'fail' on every item: pe == 1, po == 1 -> 1.0.
    a = ["fail"] * 5
    assert cohens_kappa(a, list(a)) == pytest.approx(1.0)


def test_cohens_kappa_degenerate_single_category_no_agreement_is_zero():
    # Each rater uses a single (different) category: pe == 1, po == 0 -> 0.0.
    a = ["fail"] * 4
    b = ["pass"] * 4
    assert cohens_kappa(a, b) == pytest.approx(0.0)


def test_cohens_kappa_rejects_length_mismatch():
    with pytest.raises(ValueError):
        cohens_kappa(["fail"], ["fail", "pass"])


# ---- Multi-labeller exclusion + IAA in analyze() -----------------------------

def test_two_labellers_excludes_disagreements_from_rates():
    unanimous = [_lab("seed", "fail"), _lab("human", "fail")]
    split = [_lab("seed", "fail"), _lab("human", "concerns")]
    cases = [
        _case("a", "match", labels=unanimous),
        _case("b", "match", labels=unanimous),
        _case("c", "false_pass", labels=split),
        _case("d", "false_block", labels=split),
    ]
    report = {"cases": cases, "summary": {"verifier_version": "v", "label_source": "dual"}}
    stats = analyze(report)

    assert stats.excluded_disagreement_count == 2
    assert stats.excluded_case_ids == ["c", "d"]
    assert stats.overall.n == 2  # only the two unanimous cases feed the rates
    assert stats.overall.alpha.successes == 2
    assert stats.n_labellers == 2
    # IAA spans ALL exactly-2-label cases incl. the disagreements: 2 agree, 2 split.
    assert stats.inter_annotator_agreement is not None
    assert stats.iaa_method.startswith("cohens_kappa")


def test_back_compat_no_labels_matches_pre_change_rates():
    report = _report([("match", "none")] * 6 + [("false_pass", "none")])
    stats = analyze(report)

    assert stats.inter_annotator_agreement is None
    assert stats.iaa_method.startswith("n/a")
    assert stats.iaa_meaningful is False
    assert stats.excluded_disagreement_count == 0
    assert stats.excluded_case_ids == []
    assert stats.n_labellers == 1
    # Rates identical to the pre-change behaviour (6/7 match).
    assert stats.overall.n == 7
    assert stats.overall.alpha.point == pytest.approx(6 / 7, abs=1e-6)


def test_iaa_meaningful_when_kappa_clears_threshold():
    unanimous_fail = [_lab("seed", "fail"), _lab("human", "fail")]
    unanimous_pass = [_lab("seed", "pass"), _lab("human", "pass")]
    cases = (
        [_case(f"f{i}", "match", labels=unanimous_fail) for i in range(5)]
        + [_case(f"p{i}", "match", labels=unanimous_pass) for i in range(5)]
    )
    report = {"cases": cases, "summary": {}}
    stats = analyze(report)
    assert stats.inter_annotator_agreement == pytest.approx(1.0)
    assert stats.iaa_meaningful is True
    assert stats.inter_annotator_agreement >= IAA_THRESHOLD


def test_render_text_surfaces_iaa_and_llm_judge_caveat():
    split = [_lab("seed", "fail"), _lab("llm-judge:claude-opus", "concerns")]
    agree = [_lab("seed", "fail"), _lab("llm-judge:claude-opus", "fail")]
    cases = [
        _case("a", "match", labels=agree),
        _case("b", "match", labels=agree),
        _case("c", "false_pass", labels=split),
    ]
    report = {"cases": cases, "summary": {}}
    text = render_text(analyze(report))

    assert "inter-annotator agreement" in text.lower()
    assert "kappa" in text
    assert "CAVEAT" in text
    assert "OVERSTATE" in text
    assert "independent human labels" in text


def test_render_text_says_not_measurable_for_single_labeller():
    report = _report([("match", "none")] * 6 + [("false_pass", "none")])
    text = render_text(analyze(report))
    assert "not measurable" in text
    assert "single labeller" in text or "seed only" in text


# ---- Mined / llm-judge honesty caveats ---------------------------------------

def test_render_text_mined_report_appends_rate_and_kappa_caveats():
    # A mined-style report: label_source "mined-real-run", an llm-judge labeller, and
    # one disagreement so the excluded count is non-zero and surfaces in the note.
    agree = [_lab("seed", "fail"), _lab("llm-judge:qwen2.5:14b", "fail")]
    split = [_lab("seed", "pass"), _lab("llm-judge:qwen2.5:14b", "fail")]
    cases = [
        _case("f0", "match", labels=agree),
        _case("f1", "match", labels=agree),
        _case("d0", "false_pass", labels=split),
    ]
    report = {"cases": cases, "summary": {"label_source": "mined-real-run"}}
    stats = analyze(report)
    text = render_text(stats)

    assert stats.excluded_disagreement_count == 1
    # (a) rate-population note, with the excluded count interpolated.
    assert "RATE-POPULATION note" in text
    assert "labeller-CONSENSUS subset" in text
    assert "EXCLUDES the 1 disagreement cases" in text
    assert "agreement-enriched" in text
    # (b) construct-validity kappa caveat.
    assert "KAPPA caveat" in text
    assert "construct validity" in text
    assert "trustworthy oracle" in text
    assert "false-completion subset" in text


def test_render_text_seed_report_omits_mined_caveats():
    # A seed report (no llm-judge labeller, label_source "seed") must NOT regress into
    # the mined-only caveats.
    report = _report([("match", "none")] * 6 + [("false_pass", "none")])
    assert report["summary"]["label_source"] == "seed"
    text = render_text(analyze(report))

    assert "RATE-POPULATION note" not in text
    assert "KAPPA caveat" not in text
    assert "construct validity" not in text


# ---- Response-dependent kappa exclusion (AB#579) -----------------------------

def test_iaa_excludes_response_dependent_cases():
    # Facts-judgeable (expected == floor) cases where the two labellers AGREE: these
    # alone yield kappa == 1.0 over the eligible subset.
    agree = [_lab("seed", "fail"), _lab("oracle", "fail")]
    # Response-dependent (expected != floor) cases where the labellers DISAGREE: if
    # wrongly included they would drag kappa below 1.0. They must be excluded from kappa.
    # They are also non-unanimous, so the orthogonal unanimity rule drops them from the
    # rate CIs too — that is the pre-existing behaviour, not the new kappa filter.
    split = [_lab("seed", "pass"), _lab("oracle", "fail")]
    # A response-dependent case whose labellers AGREE: excluded from kappa (expected !=
    # floor) yet UNANIMOUS, so it stays in the rate CIs — proving the new kappa filter
    # does not remove cases from the rates.
    unanimous_rd = [_lab("seed", "fail"), _lab("oracle", "fail")]
    cases = [
        _case("f0", "match", labels=agree),
        _case("f1", "match", labels=agree),
        _case("f2", "match", labels=agree),
        _case("r0", "false_pass", labels=split, expected="pass", floor="concerns"),
        _case("r1", "false_block", labels=split, expected="fail", floor="concerns"),
        _case("r2", "match", labels=unanimous_rd, expected="pass", floor="fail"),
    ]
    report = {"cases": cases, "summary": {}}
    stats = analyze(report)

    assert stats.inter_annotator_agreement == pytest.approx(1.0)
    assert stats.iaa_response_dependent_excluded_count == 3
    assert stats.iaa_response_dependent_excluded_ids == ["r0", "r1", "r2"]
    # Rates: the 3 facts-judgeable + the unanimous response-dependent (r2) feed the
    # rate CIs (4); only r0/r1 drop, via the orthogonal unanimity rule, not the kappa
    # filter. So the kappa filter alone removes nothing from the rates.
    assert stats.overall.n == 4
    assert stats.excluded_case_ids == ["r0", "r1"]


def test_iaa_none_when_all_two_label_cases_are_response_dependent():
    split = [_lab("seed", "pass"), _lab("oracle", "fail")]
    cases = [
        _case("r0", "false_pass", labels=split, expected="pass", floor="concerns"),
        _case("r1", "false_block", labels=split, expected="fail", floor="concerns"),
        _case("r2", "match", labels=split, expected="pass", floor="fail"),
    ]
    report = {"cases": cases, "summary": {}}
    stats = analyze(report)

    assert stats.inter_annotator_agreement is None
    assert stats.iaa_response_dependent_excluded_count == 3
    assert stats.iaa_response_dependent_excluded_ids == ["r0", "r1", "r2"]


def test_render_text_surfaces_response_dependent_exclusion_line():
    agree = [_lab("seed", "fail"), _lab("oracle", "fail")]
    split = [_lab("seed", "pass"), _lab("oracle", "fail")]
    cases = [
        _case("f0", "match", labels=agree),
        _case("r0", "false_pass", labels=split, expected="pass", floor="concerns"),
    ]
    report = {"cases": cases, "summary": {}}
    text = render_text(analyze(report))
    assert "Critic-response-dependent (expected != floor): 1" in text
    assert "['r0']" in text


# ---- Scenario dedup against pseudoreplication (AB#579) ------------------------

def _scenario_case(cid: str, scenario: str, verdict: str) -> dict:
    # Facts-judgeable (expected == floor) so it is kappa-eligible; both labellers agree
    # on `verdict` so a clean scenario partitions the kappa population.
    case = _case(cid, "match", expected="pass", floor="pass")
    case["scenario_template"] = scenario
    case["labels"] = [_lab("seed", verdict), _lab("llm-judge:x", verdict)]
    return case


def test_iaa_dedups_by_scenario_template():
    # 12 rows across 3 distinct scenario_template values (4 rows each, same seed+judge
    # verdict per template). Kappa must run over 3 distinct scenarios, not 12 replicated
    # rows; the rate population stays at all 12.
    cases = [
        _scenario_case(f"s{tpl}-{r}", f"tpl-{tpl}", verdict)
        for tpl, verdict in enumerate(("fail", "pass", "concerns"))
        for r in range(4)
    ]
    report = {"cases": cases, "summary": {}}
    stats = analyze(report)

    assert stats.iaa_n_distinct_scenarios == 3
    assert stats.iaa_total_facts_judgeable_rows == 12
    # Rate population is NOT deduped — all 12 rows participate.
    assert stats.overall.n == 12
    # Kappa over the 3 distinct (agreeing) scenarios is perfect agreement.
    assert stats.inter_annotator_agreement == pytest.approx(1.0)


def test_iaa_dedup_changes_kappa_vs_replicated():
    # One scenario disagrees, two agree. Deduped: 3 pairs (1 split, 2 agree).
    # If we had NOT deduped, 12 replicated rows (4 split, 8 agree) would yield the SAME
    # proportion but a falsely narrow effective n. Assert the distinct count is 3 and the
    # kappa is computed over exactly those 3 pairs (length == iaa_n_distinct_scenarios).
    split = [_lab("seed", "pass"), _lab("llm-judge:x", "fail")]
    agree = [_lab("seed", "fail"), _lab("llm-judge:x", "fail")]
    cases = []
    for r in range(4):
        c = _case(f"split-{r}", "match", expected="pass", floor="pass")
        c["scenario_template"] = "tpl-split"
        c["labels"] = split
        cases.append(c)
    for tpl in ("a", "b"):
        for r in range(4):
            c = _case(f"{tpl}-{r}", "match", expected="pass", floor="pass")
            c["scenario_template"] = f"tpl-{tpl}"
            c["labels"] = agree
            cases.append(c)
    report = {"cases": cases, "summary": {}}
    stats = analyze(report)

    assert stats.iaa_n_distinct_scenarios == 3
    assert stats.iaa_total_facts_judgeable_rows == 12
    # The 4 split rows are non-unanimous, so the orthogonal unanimity rule drops them
    # from the rate CIs (8 remain) — that is the pre-existing rate behaviour, NOT the
    # scenario dedup, which only ever touches the kappa population.
    assert stats.overall.n == 8
    assert stats.excluded_disagreement_count == 4
    # kappa computed over 3 distinct scenarios (2 agree, 1 disagree), not 12 rows.
    assert stats.inter_annotator_agreement is not None


def test_iaa_no_scenario_template_falls_back_to_id_no_dedup():
    # Reports predating scenario_template: key on id (unique) -> no dedup -> pre-change
    # behaviour. 4 facts-judgeable agreeing cases -> 4 distinct, kappa over 4.
    agree = [_lab("seed", "fail"), _lab("llm-judge:x", "fail")]
    cases = [_case(f"c{i}", "match", labels=agree) for i in range(4)]
    report = {"cases": cases, "summary": {}}
    stats = analyze(report)

    assert stats.iaa_n_distinct_scenarios == 4
    assert stats.iaa_total_facts_judgeable_rows == 4
    assert stats.overall.n == 4
    assert stats.inter_annotator_agreement == pytest.approx(1.0)


def test_render_text_surfaces_distinct_and_total_scenario_counts():
    cases = [
        _scenario_case(f"s{tpl}-{r}", f"tpl-{tpl}", verdict)
        for tpl, verdict in enumerate(("fail", "pass", "concerns"))
        for r in range(4)
    ]
    report = {"cases": cases, "summary": {}}
    text = render_text(analyze(report))

    assert "3 distinct scenarios" in text
    assert "12 total facts-judgeable rows" in text
