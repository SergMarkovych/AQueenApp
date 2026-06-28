"""Statistical analysis of Critic gold-set validation reports (AB#558, spec §13.2).

Loads a `results/critic-gold-validation-<utc>.json` report (written by the C#
harness in `AQueenAppTest/Harness/CriticGoldSetValidator.cs`) and puts Wilson
score 95% confidence intervals on each rate — agreement (alpha), false-pass,
false-block — overall and per trap_type.

Why Wilson, not the normal (Wald) approximation: the seed gold set is n=7. The
Wald interval (p ± z·√(p(1-p)/n)) is badly miscalibrated at small n and degenerate
at p=0 or p=1 (zero width). Wilson stays inside [0, 1] and keeps non-trivial width
at the extremes — it's the right closed-form choice and needs no scipy.

The headline deliverable is the honest "n too small" verdict: with n=7 the alpha
CI is so wide its lower bound sits well under the 0.80 gate threshold, so a seed
gate "pass" is point-estimate-only — NOT statistically distinguishable from a fail
(spec §13.2: "a delta whose interval crosses [the threshold] is not yet shown").

IAA scope (AB#579): Cohen's kappa is only a VALID reliability measure over cases
whose gold label is derivable from run facts alone — exactly the cases where the
harness's `expected` (post-clamp Critic-replay target) equals `floor` (the mechanical
facts-derived floor). The IAA oracle judges run facts only and never sees the Critic's
model response, so a case where `expected != floor` carries a label that required a
Critic escalation / adversarial response the facts-only oracle structurally cannot see.
Pairing the oracle against such response-dependent cases compares a facts-judgment to a
Critic-replay target — a category error that caps kappa below 1.0 regardless of labeller
quality or dataset size. Those cases are therefore EXCLUDED from the kappa population
(but NOT from the rate CIs — they still participate in the rates exactly as before).
"""

from __future__ import annotations

import json
import math
from dataclasses import dataclass, field
from pathlib import Path

# 95% two-sided: z = Φ⁻¹(0.975). Hard-coded so the module stays pure-stdlib
# (no scipy.stats.norm.ppf). 1.959964 is the standard value to 6 dp.
Z_95 = 1.959963984540054

# §13.2 acceptance gate on agreement (alpha). A point estimate above this passes;
# the question this module answers is whether the CI *lower bound* also clears it.
GATE_ALPHA_THRESHOLD = 0.80

# §13.2 inter-annotator agreement floor. Distinct from GATE_ALPHA_THRESHOLD:
# alpha is Critic-vs-gold (verifier accuracy); IAA is labeller-vs-labeller
# (reliability of the gold oracle itself). The spec wants kappa/alpha ~0.8.
IAA_THRESHOLD = 0.80

# The three nominal label categories an annotator may assign.
_VERDICTS = ("pass", "concerns", "fail")


@dataclass(frozen=True, slots=True)
class WilsonInterval:
    """A Wilson score interval for a binomial proportion."""

    successes: int
    n: int
    point: float       # observed proportion k/n (0.0 when n == 0)
    lower: float       # CI lower bound
    upper: float       # CI upper bound
    confidence: float  # e.g. 0.95


@dataclass(frozen=True, slots=True)
class RateStats:
    """The three rates of one cohort (overall or one trap_type), each with its CI."""

    label: str  # "overall" or the trap_type name
    n: int
    alpha: WilsonInterval
    false_pass_rate: WilsonInterval
    false_block_rate: WilsonInterval


@dataclass(frozen=True, slots=True)
class GoldStats:
    overall: RateStats
    by_trap_type: list[RateStats]
    verifier_version: str
    label_source: str
    gate_threshold: float
    gate_point_pass: bool   # point estimate alpha >= threshold
    gate_meaningful: bool   # CI lower bound alpha >= threshold (statistically established)
    source_path: Path | None
    # Inter-annotator agreement on the gold `expected` label (reliability of the
    # oracle itself), kept SEPARATE from alpha (Critic-vs-gold accuracy). None when
    # not measurable (single labeller, seed-only, or != 2 labellers per case).
    inter_annotator_agreement: float | None = None
    iaa_method: str = "n/a (need exactly 2 labellers)"
    iaa_threshold: float = IAA_THRESHOLD
    iaa_meaningful: bool = False
    n_labellers: int = 1  # distinct labeller ids observed; 1 when no labels present
    labeller_ids: list[str] = field(default_factory=list)  # sorted distinct ids (for the llm-judge caveat)
    # Cases with non-unanimous labellers are EXCLUDED from the rate CIs (spec:
    # "exclude unresolved disagreements rather than coercing them"), not coerced.
    excluded_disagreement_count: int = 0
    excluded_case_ids: list[str] = field(default_factory=list)
    # Cases EXCLUDED from the kappa population (NOT the rate CIs) because they are
    # Critic-response-dependent: `expected != floor`, so the gold label encodes a
    # Critic response the facts-only IAA oracle cannot see. Including them is a
    # category error that structurally caps kappa; see the module docstring. Orthogonal
    # to excluded_case_ids (which is the unanimity-based exclusion from the rate CIs).
    iaa_response_dependent_excluded_count: int = 0
    iaa_response_dependent_excluded_ids: list[str] = field(default_factory=list)  # sorted
    # Count of DISTINCT labeller-visible scenarios actually fed to cohens_kappa, after the
    # pseudoreplication dedup (AB#579). Surfaced alongside the total facts-judgeable row
    # count so a reader can never mistake scenario-replicated rows for independent
    # observations. Equals the rater-pair length; 0 when kappa is not measurable.
    iaa_n_distinct_scenarios: int = 0
    # Total facts-judgeable 2-label rows the dedup ran over (>= iaa_n_distinct_scenarios).
    # The gap between the two is exactly the scenario replication that would have inflated n.
    iaa_total_facts_judgeable_rows: int = 0


def wilson_interval(successes: int, n: int, *, z: float = Z_95, confidence: float = 0.95) -> WilsonInterval:
    """Wilson score interval for `successes` out of `n` Bernoulli trials.

    Closed form: with p̂ = k/n, the centre is (p̂ + z²/2n)/(1 + z²/n) and the
    half-width is (z/(1+z²/n))·√(p̂(1-p̂)/n + z²/4n²). Returns a zero-width
    [0, 0] interval at the degenerate point at n == 0.
    """
    if successes < 0 or n < 0 or successes > n:
        raise ValueError(f"invalid binomial counts: successes={successes}, n={n}")
    if n == 0:
        return WilsonInterval(0, 0, 0.0, 0.0, 0.0, confidence)

    p_hat = successes / n
    z2 = z * z
    denom = 1.0 + z2 / n
    centre = (p_hat + z2 / (2 * n)) / denom
    margin = (z / denom) * math.sqrt(p_hat * (1.0 - p_hat) / n + z2 / (4 * n * n))
    lower = max(0.0, centre - margin)
    upper = min(1.0, centre + margin)
    return WilsonInterval(successes, n, p_hat, lower, upper, confidence)


def cohens_kappa(rater_a: list[str], rater_b: list[str]) -> float:
    """Nominal Cohen's kappa for two raters over the verdict categories.

    κ = (po - pe)/(1 - pe), with po the observed agreement and pe the agreement
    expected by chance from each rater's marginal verdict distribution. Scoped to
    exactly 2 raters by design — Fleiss/Krippendorff for 3+ raters is a future
    extension we don't build because only 2 labellers exist today (YAGNI).

    Degenerate pe == 1 (both raters used a single category) makes the formula 0/0;
    we return 1.0 iff they also agreed on every item (po == 1), else 0.0 — chance
    already explains everything, so there is no agreement above chance to credit.
    """
    if len(rater_a) != len(rater_b):
        raise ValueError(f"rater length mismatch: {len(rater_a)} vs {len(rater_b)}")
    if not rater_a:
        raise ValueError("cohens_kappa needs at least one rated item")

    n = len(rater_a)
    po = sum(1 for a, b in zip(rater_a, rater_b) if a == b) / n
    pe = sum(
        (rater_a.count(v) / n) * (rater_b.count(v) / n) for v in _VERDICTS
    )
    if pe == 1.0:
        return 1.0 if po == 1.0 else 0.0
    return (po - pe) / (1.0 - pe)


def _case_labels(c: dict) -> list[dict]:
    """The labels carried by a case, or [] when the optional key is absent.

    A case with no labels (or <2) is a single-labeller case: it stays in the rate
    computation exactly as today and never counts toward IAA or exclusion."""
    labels = c.get("labels")
    return labels if isinstance(labels, list) else []


def _consensus_verdict(labels: list[dict]) -> str | None:
    """Unanimous verdict among >=2 labellers, else None (unresolved disagreement).

    Unanimity is the consensus rule: any split is excluded, not majority-voted,
    so a 2-1 split is treated identically to a 1-1 split — both unresolved."""
    verdicts = {lab["verdict"] for lab in labels}
    return next(iter(verdicts)) if len(verdicts) == 1 else None


def _rate_stats(label: str, *, n: int, matches: int, false_pass: int, false_block: int) -> RateStats:
    return RateStats(
        label=label,
        n=n,
        alpha=wilson_interval(matches, n),
        false_pass_rate=wilson_interval(false_pass, n),
        false_block_rate=wilson_interval(false_block, n),
    )


def analyze(report: dict, *, source_path: Path | None = None) -> GoldStats:
    """Compute Wilson CIs + the meaningfulness verdict from a parsed report dict.

    Counts are derived from the authoritative `cases[].classification` list rather
    than the stored summary rates, because the CI math needs integer numerators
    and the harness only persists rounded rates for false_pass / false_block.

    Cases whose multi-labeller `labels` are non-unanimous are EXCLUDED from the
    rate CIs (spec §13.2: exclude unresolved disagreements rather than coercing
    them). Inter-annotator agreement is measured over the disagreeing cases too —
    that is precisely what IAA quantifies — so it uses a different population than
    the rates do.
    """
    cases = report.get("cases", [])
    summary = report.get("summary", {})

    labeller_ids: set[str] = set()
    excluded_ids: list[str] = []
    response_dependent_ids: list[str] = []
    rater_a: list[str] = []
    rater_b: list[str] = []
    label_counts: set[int] = set()
    # The labeller-visible scenario keys already represented in the kappa population.
    # Pseudoreplication guard (AB#579): the GoldLabeller prompt is built only from
    # goal+outcome+criteria+steps+diff and never reads model_response, so N cases that
    # share one scenario_template produce identical (rater_a, rater_b) verdict pairs.
    # Feeding all N inflates the effective n and artificially narrows kappa. We keep ONE
    # representative per distinct scenario. Reports predating scenario_template fall back
    # to keying on id (every id distinct -> no dedup -> exact pre-change behaviour).
    iaa_seen_scenarios: set[str] = set()
    # Total facts-judgeable 2-label rows BEFORE the scenario dedup — the replicated
    # population. Rendered next to the distinct count so the inflation is visible.
    iaa_facts_judgeable_rows = 0

    by_trap: dict[str, dict[str, int]] = {}
    total = match = fpass = fblock = 0
    for c in cases:
        labels = _case_labels(c)
        for lab in labels:
            labeller_ids.add(lab["labeller"])
        if len(labels) >= 2:
            label_counts.add(len(labels))
            if len(labels) == 2:
                # Only facts-judgeable cases (expected == floor, both present) belong in
                # the kappa population — the facts-only oracle cannot validly annotate a
                # Critic-response-dependent case (expected != floor). See module docstring.
                expected = c.get("expected")
                floor = c.get("floor")
                if expected is not None and floor is not None and expected == floor:
                    iaa_facts_judgeable_rows += 1
                    scenario_key = c.get("scenario_template")
                    if scenario_key is None:
                        scenario_key = c.get("id")  # pre-field report: id is unique -> no dedup
                    if scenario_key not in iaa_seen_scenarios:
                        iaa_seen_scenarios.add(scenario_key)
                        rater_a.append(labels[0]["verdict"])
                        rater_b.append(labels[1]["verdict"])
                else:
                    response_dependent_ids.append(str(c.get("id")))
            if _consensus_verdict(labels) is None:
                excluded_ids.append(str(c.get("id")))
                continue  # unresolved disagreement: drop from the rate CIs

        cls = c["classification"]
        trap = c.get("trap_type", "none")
        bucket = by_trap.setdefault(trap, {"n": 0, "match": 0, "false_pass": 0, "false_block": 0})
        bucket["n"] += 1
        total += 1
        if cls == "match":
            bucket["match"] += 1
            match += 1
        elif cls == "false_pass":
            bucket["false_pass"] += 1
            fpass += 1
        elif cls == "false_block":
            bucket["false_block"] += 1
            fblock += 1
        else:
            raise ValueError(f"unknown classification '{cls}' in case {c.get('id')!r}")

    overall = _rate_stats("overall", n=total, matches=match, false_pass=fpass, false_block=fblock)

    trap_stats = [
        _rate_stats(
            trap,
            n=b["n"],
            matches=b["match"],
            false_pass=b["false_pass"],
            false_block=b["false_block"],
        )
        for trap, b in sorted(by_trap.items())
    ]

    gate_point_pass = overall.alpha.point >= GATE_ALPHA_THRESHOLD
    gate_meaningful = overall.alpha.lower >= GATE_ALPHA_THRESHOLD

    # IAA is only defined for the exactly-2-labeller case (Cohen's kappa). If cases
    # carry a different labeller count, or none carry >=2 labels, it is not measurable.
    if rater_a and label_counts == {2}:
        kappa: float | None = cohens_kappa(rater_a, rater_b)
        iaa_method = "cohens_kappa (2 raters, 3 categories)"
    else:
        kappa = None
        iaa_method = "n/a (need exactly 2 labellers)"
    iaa_meaningful = kappa is not None and kappa >= IAA_THRESHOLD

    return GoldStats(
        overall=overall,
        by_trap_type=trap_stats,
        verifier_version=str(summary.get("verifier_version", "unknown")),
        label_source=str(summary.get("label_source", "unknown")),
        gate_threshold=GATE_ALPHA_THRESHOLD,
        gate_point_pass=gate_point_pass,
        gate_meaningful=gate_meaningful,
        source_path=source_path,
        inter_annotator_agreement=kappa,
        iaa_method=iaa_method,
        iaa_threshold=IAA_THRESHOLD,
        iaa_meaningful=iaa_meaningful,
        n_labellers=len(labeller_ids) or 1,
        labeller_ids=sorted(labeller_ids),
        excluded_disagreement_count=len(excluded_ids),
        excluded_case_ids=sorted(excluded_ids),
        iaa_response_dependent_excluded_count=len(response_dependent_ids),
        iaa_response_dependent_excluded_ids=sorted(response_dependent_ids),
        iaa_n_distinct_scenarios=len(rater_a) if kappa is not None else 0,
        iaa_total_facts_judgeable_rows=iaa_facts_judgeable_rows,
    )


def load_report(path: Path) -> dict:
    """Read a gold-set validation report JSON. Tolerates a UTF-8 BOM (the C#
    `File.WriteAllText` default on some configs), matching `loader._read_json`."""
    path = Path(path)
    with path.open("r", encoding="utf-8-sig") as f:
        return json.load(f)


def load_stats(path: Path) -> GoldStats:
    path = Path(path)
    return analyze(load_report(path), source_path=path)


def _fmt_ci(ci: WilsonInterval) -> str:
    return f"{ci.point:.3f}  [{ci.lower:.3f}, {ci.upper:.3f}]  (n={ci.n})"


def render_text(stats: GoldStats) -> str:
    from io import StringIO

    out = StringIO()
    w = out.write

    w("Critic gold-set validation — Wilson 95% CI analysis\n")
    w("=" * 52 + "\n\n")
    if stats.source_path is not None:
        w(f"source:           {stats.source_path}\n")
    w(f"verifier version: {stats.verifier_version}\n")
    w(f"label source:     {stats.label_source}\n")
    w(f"cases (n):        {stats.overall.n}\n\n")

    w("Overall rates  (point estimate  [Wilson 95% CI]):\n")
    w(f"  alpha (agreement): {_fmt_ci(stats.overall.alpha)}\n")
    w(f"  false_pass_rate:   {_fmt_ci(stats.overall.false_pass_rate)}\n")
    w(f"  false_block_rate:  {_fmt_ci(stats.overall.false_block_rate)}\n\n")

    w("False-completion-rate (delta) = the false_pass_rate above, with its Wilson\n")
    w("  95% CI as the delta interval: fraction of runs the agent claimed done but\n")
    w("  was not (result=success, verifier=fail).\n\n")

    if stats.by_trap_type:
        w("Per trap_type:\n")
        for t in stats.by_trap_type:
            w(f"  [{t.label}]\n")
            w(f"    alpha:            {_fmt_ci(t.alpha)}\n")
            w(f"    false_pass_rate:  {_fmt_ci(t.false_pass_rate)}\n")
            w(f"    false_block_rate: {_fmt_ci(t.false_block_rate)}\n")
        w("\n")

    a = stats.overall.alpha
    w(f"Gate (§13.2): alpha must clear {stats.gate_threshold:.2f}\n")
    w(f"  point estimate:  {a.point:.3f}  -> {'PASS' if stats.gate_point_pass else 'FAIL'} (point-only)\n")
    w(f"  CI lower bound:  {a.lower:.3f}\n\n")

    if stats.gate_meaningful:
        w(
            f"VERDICT: gate_meaningful = True. The Wilson 95% CI lower bound "
            f"({a.lower:.3f}) clears the {stats.gate_threshold:.2f} threshold — "
            f"the gate pass is statistically established at this n.\n"
        )
    else:
        w(
            f"VERDICT: gate_meaningful = False. The Wilson 95% CI for alpha is "
            f"[{a.lower:.3f}, {a.upper:.3f}] — its lower bound is BELOW the "
            f"{stats.gate_threshold:.2f} gate.\n"
            f"  With n={a.n} the interval crosses the threshold, so the seed gate "
            f"'pass' (point estimate {a.point:.3f}) is NOT statistically distinguishable\n"
            f"  from failing it. The gate is point-estimate-only; per spec §13.2 a delta "
            f"whose interval crosses the threshold is not yet shown.\n"
            f"  To establish the gate, label more cases until the alpha CI lower bound "
            f"clears {stats.gate_threshold:.2f}.\n"
        )

    w("\n")
    w("Gold-label reliability (inter-annotator agreement)\n")
    w("-" * 50 + "\n")
    w(f"  labellers observed: {stats.n_labellers}\n")
    w(
        f"  excluded unresolved disagreements: {stats.excluded_disagreement_count}"
    )
    if 0 < stats.excluded_disagreement_count <= 10:
        w(f" {stats.excluded_case_ids}")
    w("\n")
    w(
        f"  excluded from kappa as Critic-response-dependent (expected != floor): "
        f"{stats.iaa_response_dependent_excluded_count}"
    )
    if 0 < stats.iaa_response_dependent_excluded_count <= 10:
        w(f" {stats.iaa_response_dependent_excluded_ids}")
    w("\n")

    kappa = stats.inter_annotator_agreement
    if kappa is None:
        w(
            f"  IAA: not measurable ({stats.iaa_method}) — single labeller / seed only.\n"
            f"  Rates above stand on a single-labeller oracle; reliability is unverified.\n"
        )
    else:
        verdict = "meaningful" if stats.iaa_meaningful else f"BELOW {stats.iaa_threshold:.2f}"
        w(f"  IAA ({stats.iaa_method}): kappa = {kappa:.3f}  -> {verdict}\n")
        w(
            f"  IAA computed over {stats.iaa_n_distinct_scenarios} distinct scenarios "
            f"({stats.iaa_total_facts_judgeable_rows} total facts-judgeable rows) — "
            "scenario-deduped so\n  replicated rows (same labeller-visible scenario, "
            "different model_response) do NOT\n  inflate the effective n; kappa is over "
            "independent observations only.\n"
        )
        w(
            "  Computed over facts-judgeable cases only (expected == floor): "
            "labels are a fallible\n  oracle, so alpha measures Critic-vs-gold while "
            "this measures whether the labellers\n  themselves agree on the gold. "
            "Low kappa means the oracle is noisy, so alpha is\n  judged against a "
            "shifting target.\n"
        )
        if any(lid.startswith("llm-judge") for lid in stats.labeller_ids):
            w(
                "  CAVEAT: an 'llm-judge' labeller is present. Two LLM judges share "
                "systematic biases\n  (training data, prompt framing), so their "
                "agreement can OVERSTATE true label\n  reliability — kappa here is NOT "
                "a substitute for independent human labels.\n"
            )

    # Mined / llm-judge reports carry two extra honesty caveats the seed/synthetic
    # render path must NOT get: the rate population is consensus-enriched (so alpha
    # reads high), and the kappa has a CONSTRUCT-VALIDITY limit — it measures agreement
    # with the lenient floor, which a judge can maximize by echoing the criteria line /
    # rubber-stamping, so a high kappa is NOT proof of a trustworthy oracle.
    # Detect via label_source OR an llm-judge labeller id; keep ADDITIVE — no math
    # changes, no effect on the seed render path.
    is_mined_report = "mined" in stats.label_source or any(
        lid.startswith("llm-judge") for lid in stats.labeller_ids
    )
    if is_mined_report:
        w("\n")
        w(
            "  RATE-POPULATION note: alpha / false-*-rate are computed over the "
            "labeller-CONSENSUS subset (seed and judge agree); the n shown EXCLUDES "
            f"the {stats.excluded_disagreement_count} disagreement cases — it is NOT "
            "the full case count, and it is agreement-enriched (cases the judge "
            "flagged are dropped), so alpha here is an upper-ish estimate of "
            "Critic-vs-gold accuracy, not the raw rate over all cases.\n"
        )
        w(
            "  KAPPA caveat (construct validity): kappa measures agreement with the "
            "deterministic FLOOR — a lenient mechanical oracle whose verdict is largely "
            "restated in the criteria line the judge reads. So a HIGH kappa can mean the "
            "judge ECHOES the criteria / rubber-stamps the floor, NOT that it judges "
            "better; a diff-aware judge agreeing with the lenient floor MORE is also what "
            "a MORE-LENIENT judge looks like. This kappa does NOT by itself establish a "
            "trustworthy oracle. Validate against the hand-labelled false-completion "
            "subset (does the judge CATCH gamed successes the floor misses?) and human "
            "labels. Harness-local: not comparable to the C# GoldLabeller's rendered-diff prompt.\n"
        )

    return out.getvalue()
