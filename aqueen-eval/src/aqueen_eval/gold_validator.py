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
"""

from __future__ import annotations

import json
import math
from dataclasses import dataclass
from pathlib import Path

# 95% two-sided: z = Φ⁻¹(0.975). Hard-coded so the module stays pure-stdlib
# (no scipy.stats.norm.ppf). 1.959964 is the standard value to 6 dp.
Z_95 = 1.959963984540054

# §13.2 acceptance gate on agreement (alpha). A point estimate above this passes;
# the question this module answers is whether the CI *lower bound* also clears it.
GATE_ALPHA_THRESHOLD = 0.80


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
    """
    cases = report.get("cases", [])
    summary = report.get("summary", {})

    by_trap: dict[str, dict[str, int]] = {}
    total = match = fpass = fblock = 0
    for c in cases:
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

    return GoldStats(
        overall=overall,
        by_trap_type=trap_stats,
        verifier_version=str(summary.get("verifier_version", "unknown")),
        label_source=str(summary.get("label_source", "unknown")),
        gate_threshold=GATE_ALPHA_THRESHOLD,
        gate_point_pass=gate_point_pass,
        gate_meaningful=gate_meaningful,
        source_path=source_path,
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

    return out.getvalue()
