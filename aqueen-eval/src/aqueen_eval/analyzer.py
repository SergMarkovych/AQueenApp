"""Aggregate a list of `Run` into a `Summary`. Pure functions, no I/O."""

from __future__ import annotations

import json
import re
from collections import Counter, defaultdict
from dataclasses import dataclass, field
from decimal import Decimal
from statistics import mean, median

from aqueen_eval.loader import Run, RunMeta

# How much worse the governed arm may be on mean cost / latency before the
# param-free dominance check fails it. The false-completion-rate is the hard
# gate; cost and latency are guardrails with slack (governance legitimately
# costs a bit more — the question is whether it costs a LOT more).
_DOMINANCE_ENVELOPE = 1.5

_MS_PER_HOUR = 3_600_000.0


@dataclass(frozen=True, slots=True)
class GovernanceParams:
    """Monetisation knobs for the governance overhead-ratio (spec §13.3).

    EVERY VALUE HERE IS AN ESTIMATE, not a measured quantity. The defaults are
    deliberately conservative placeholders so the dollar ratio is directional,
    not authoritative. The ratio is only as trustworthy as these guesses — which
    is exactly why `OverheadRatioStat` also carries a param-free dominance check
    (see `compute_overhead_ratio`). No I/O happens here; this is pure config.

    - value_of_time_usd_per_hour: blended loaded cost of an engineer-hour.
    - rework_hours_per_false_completion: hours to detect + undo + redo a
      shipped-but-wrong "success" that governance would have caught.
    - incident_cost_usd_per_false_completion: expected non-labour blast-radius
      cost (support, rollback, reputation) per false completion that escapes.
    - infra_cost_per_run_usd: amortised compute/storage cost of running the
      governance machinery for one run, on top of token cost.

    Human-review-minutes are intentionally NOT modelled: the run records carry
    no reviewer-time field, and inventing one would fabricate data. That cost is
    therefore EXCLUDED from the ratio (it would only push cost up / ratio down).
    """

    value_of_time_usd_per_hour: float = 150.0
    rework_hours_per_false_completion: float = 2.0
    incident_cost_usd_per_false_completion: float = 500.0
    infra_cost_per_run_usd: float = 0.10


@dataclass(frozen=True, slots=True)
class OverheadRatioStat:
    """Governance cost-vs-benefit for one task class.

    `ratio` / `meets_threshold` are ESTIMATE-DRIVEN (they depend entirely on
    `GovernanceParams`). `dominance_pass` is the param-free signal: did the
    governed arm avoid being worse than an ungoverned baseline on the north-stars
    we can actually measure (false-completion-rate, plus cost/latency guardrails)?
    `None` means no baseline was supplied to compare against.
    """

    task_class: str
    runs: int
    cost_usd: float
    benefit_usd: float
    ratio: float
    meets_threshold: bool
    dominance_pass: bool | None
    dominance_note: str
    # Which benefit model produced `benefit_usd`. "baseline-relative" = the
    # AB#711 verifier-signal model (false-completions PREVENTED vs the ungoverned
    # baseline arm); "proxy" = the legacy within-config suspect-pass count (used
    # only when no meta map / no baseline is available). The two are NOT
    # comparable — the proxy reads ~0 on the governed arm by construction.
    benefit_model: str = "proxy"


@dataclass(frozen=True, slots=True)
class ModelStats:
    model_id: str
    call_count: int
    total_input_tokens: int
    total_output_tokens: int
    total_cost: Decimal
    avg_duration_ms: float
    p50_duration_ms: float


@dataclass(frozen=True, slots=True)
class Summary:
    total_runs: int
    by_result: Counter           # result string -> count
    by_critic_verdict: Counter   # verdict string -> count (None bucketed as "(none)")
    by_semantic_grade: Counter   # grade string -> count (None bucketed as "(none)") — ADR-0009 phase 3
    # Suspect-pass bucket: mechanical Success but SemanticGrader raised Concerns.
    # The whole point of ADR-0009 — flags passes that satisfy the test floor
    # but leave half-done refactors, alias methods, etc.
    suspect_pass_count: int
    avg_steps: float
    avg_duration_ms: float
    p50_duration_ms: float
    total_input_tokens: int
    total_output_tokens: int
    total_cost: Decimal
    cost_currency: str
    action_kinds: Counter        # ledger.chosenAction.kind -> count
    action_errors: Counter       # chosenAction.kind -> count where actionStatus != ok
    verification_statuses: Counter
    per_model: list[ModelStats]
    # spec §13.3 / R9 ("Pyrrhic win"): governance cost-vs-benefit per task class.
    # Populated with GovernanceParams() defaults; the dollar ratio is estimate-
    # driven, the dominance check (when a baseline is supplied) is param-free.
    overhead_ratio_by_task_class: dict[str, OverheadRatioStat] = field(default_factory=dict)


def _safe_mean(xs: list[float]) -> float:
    return float(mean(xs)) if xs else 0.0


def _safe_median(xs: list[float]) -> float:
    return float(median(xs)) if xs else 0.0


def summarize(
    runs: list[Run],
    class_map: dict[str, str] | None = None,
    *,
    meta_map: dict[str, RunMeta] | None = None,
    baseline_runs: list[Run] | None = None,
) -> Summary:
    """Aggregate `runs` (the governed arm) into a `Summary`.

    When `meta_map` (runId -> RunMeta, from `loader.build_run_meta_map`) and
    `baseline_runs` (the ungoverned APrime arm) are both supplied, the
    overhead-ratio benefit is computed baseline-relative off the verifier
    `falsePass` signal (AB#711). With neither, behaviour is unchanged: the
    legacy within-config suspect-pass proxy. Headline stats summarise `runs`
    only — the baseline arm is consumed solely for the benefit comparison."""
    by_result: Counter = Counter()
    by_critic: Counter = Counter()
    by_semantic: Counter = Counter()
    suspect_pass_count = 0
    steps: list[int] = []
    durations: list[int] = []
    total_in = 0
    total_out = 0
    total_cost = Decimal("0")
    currency = "USD"
    action_kinds: Counter = Counter()
    action_errors: Counter = Counter()
    verifs: Counter = Counter()

    per_model_calls: dict[str, list] = {}

    for r in runs:
        by_result[r.outcome.result] += 1
        by_critic[r.outcome.critic_verdict or "(none)"] += 1
        by_semantic[r.outcome.semantic_grade or "(none)"] += 1
        if r.outcome.result == "success" and r.outcome.semantic_grade == "concerns":
            suspect_pass_count += 1
        steps.append(r.outcome.total_steps)
        durations.append(r.outcome.total_duration_ms)
        total_in += r.outcome.total_usage.input_tokens
        total_out += r.outcome.total_usage.output_tokens
        total_cost += r.outcome.total_usage.cost.amount
        currency = r.outcome.total_usage.cost.currency

        for e in r.ledger:
            action_kinds[e.chosen_action_kind] += 1
            if e.action_status.lower() != "ok":
                action_errors[e.chosen_action_kind] += 1
            verifs[e.verification_status] += 1

        for m in r.model_calls:
            per_model_calls.setdefault(m.model_id, []).append(m)

    model_stats: list[ModelStats] = []
    for model_id, calls in sorted(per_model_calls.items()):
        durations_ms = [c.duration_ms for c in calls]
        model_stats.append(ModelStats(
            model_id=model_id,
            call_count=len(calls),
            total_input_tokens=sum(c.input_tokens for c in calls),
            total_output_tokens=sum(c.output_tokens for c in calls),
            total_cost=sum((c.cost.amount for c in calls), start=Decimal("0")),
            avg_duration_ms=_safe_mean(durations_ms),
            p50_duration_ms=_safe_median(durations_ms),
        ))

    return Summary(
        total_runs=len(runs),
        by_result=by_result,
        by_critic_verdict=by_critic,
        by_semantic_grade=by_semantic,
        suspect_pass_count=suspect_pass_count,
        avg_steps=_safe_mean(steps),
        avg_duration_ms=_safe_mean(durations),
        p50_duration_ms=_safe_median(durations),
        total_input_tokens=total_in,
        total_output_tokens=total_out,
        total_cost=total_cost,
        cost_currency=currency,
        action_kinds=action_kinds,
        action_errors=action_errors,
        verification_statuses=verifs,
        per_model=model_stats,
        overhead_ratio_by_task_class=compute_overhead_ratio(
            runs,
            GovernanceParams(),
            baseline_runs=baseline_runs,
            class_map=class_map,
            meta_map=meta_map,
        ),
    )


# ---- Governance overhead-ratio (spec §13.3, risk R9) -------------------------

def _is_caught_false_completion(r: Run) -> bool:
    """Suspect-pass proxy: governance flagged a would-ship success as concerns."""
    return r.outcome.result == "success" and r.outcome.semantic_grade == "concerns"


def task_class_of(run: Run, class_map: dict[str, str] | None = None) -> str:
    """Best-effort task class (e.g. A/B/C) for a run. Never raises.

    When `class_map` is supplied and `run.run_id` is in it, that category wins
    first — this is the bench-results join (see `loader.build_run_class_map`)
    that rescues real runtime runs, whose ULID task_id and absent fixture.json
    would otherwise always degrade to `"unknown"`.

    Otherwise reads `category` from a `fixture.json` — checked inside the run dir
    first, then as a sibling of it (the spec describes both layouts). Falls back
    to the leading letter of the task id, then `"unknown"`. A missing or
    malformed fixture.json degrades to the fallback rather than propagating an
    error.
    """
    if class_map is not None:
        mapped = class_map.get(run.run_id)
        if mapped:
            return mapped
    for candidate in (run.path / "fixture.json", run.path.parent / "fixture.json"):
        try:
            with candidate.open("r", encoding="utf-8-sig") as f:
                data = json.load(f)
        except (OSError, ValueError):  # FileNotFoundError/NotADirectory/JSON errors
            continue
        category = data.get("category") if isinstance(data, dict) else None
        if isinstance(category, str) and category.strip():
            return category.strip()
    m = re.match(r"^([A-Za-z])", run.outcome.task_id or "")
    return m.group(1).upper() if m else "unknown"


def _class_cost(runs: list[Run], params: GovernanceParams) -> float:
    token_cost = float(sum((r.outcome.total_usage.cost.amount for r in runs), Decimal("0")))
    duration_ms = sum(r.outcome.total_duration_ms for r in runs)
    time_cost = (duration_ms / _MS_PER_HOUR) * params.value_of_time_usd_per_hour
    infra_cost = params.infra_cost_per_run_usd * len(runs)
    return token_cost + time_cost + infra_cost


def _per_false_completion_cost(params: GovernanceParams) -> float:
    """Modelled dollar cost of one false completion that escapes to ship:
    rework labour + non-labour incident blast-radius."""
    return (
        params.rework_hours_per_false_completion * params.value_of_time_usd_per_hour
        + params.incident_cost_usd_per_false_completion
    )


def _class_benefit(runs: list[Run], params: GovernanceParams) -> float:
    """Legacy proxy benefit: within-config suspect-passes the governed arm
    flagged. Reads ~0 on the governed arm by construction — kept only as the
    fallback when no baseline / no verifier signal is available (AB#711)."""
    caught = sum(1 for r in runs if _is_caught_false_completion(r))
    return caught * _per_false_completion_cost(params)


def _false_pass_count(runs: list[Run], meta_map: dict[str, RunMeta]) -> int:
    """How many of `runs` the verifier flagged as a false completion
    (`falsePass`), joined on runId. Runs absent from the meta map count 0."""
    return sum(1 for r in runs if (m := meta_map.get(r.run_id)) is not None and m.false_pass)


def _class_benefit_baseline_relative(
    governed: list[Run],
    baseline: list[Run],
    params: GovernanceParams,
    meta_map: dict[str, RunMeta],
) -> float:
    """AB#711 benefit: the false completions the governed arm PREVENTED relative
    to the ungoverned baseline, valued at `_per_false_completion_cost`. Floored
    at 0 — the governed arm doing WORSE than baseline is not a negative benefit,
    it is no governance value (and the dominance check flags it separately)."""
    prevented = max(0, _false_pass_count(baseline, meta_map) - _false_pass_count(governed, meta_map))
    return prevented * _per_false_completion_cost(params)


def _false_completion_rate(
    runs: list[Run], meta_map: dict[str, RunMeta] | None = None
) -> float:
    """Per-class false-completion rate for the dominance check.

    When a `meta_map` is supplied, the rate is the verifier `falsePass` signal
    (AB#711) — the SAME signal the baseline-relative benefit uses — so the
    "governed not worse than baseline" gate reflects real false completions.
    Falls back to the within-config suspect-pass proxy only when no meta is
    available."""
    if not runs:
        return 0.0
    if meta_map is not None:
        return _false_pass_count(runs, meta_map) / len(runs)
    return sum(1 for r in runs if _is_caught_false_completion(r)) / len(runs)


def _mean_cost(runs: list[Run]) -> float:
    return _safe_mean([float(r.outcome.total_usage.cost.amount) for r in runs])


def _mean_latency(runs: list[Run]) -> float:
    return _safe_mean([float(r.outcome.total_duration_ms) for r in runs])


def _within_envelope(governed: float, baseline: float) -> bool:
    # Baseline with no signal (<=0) can't anchor a ratio — don't fail the
    # guardrail on it; the false-completion-rate gate carries the decision.
    if baseline <= 0:
        return True
    return governed <= baseline * _DOMINANCE_ENVELOPE


def _dominance(
    governed: list[Run],
    baseline: list[Run] | None,
    meta_map: dict[str, RunMeta] | None = None,
) -> tuple[bool | None, str]:
    if not baseline:
        return None, "no baseline"
    gov_fcr = _false_completion_rate(governed, meta_map)
    base_fcr = _false_completion_rate(baseline, meta_map)
    fcr_ok = gov_fcr <= base_fcr
    cost_ok = _within_envelope(_mean_cost(governed), _mean_cost(baseline))
    lat_ok = _within_envelope(_mean_latency(governed), _mean_latency(baseline))
    passed = fcr_ok and cost_ok and lat_ok
    note = (
        f"fcr {gov_fcr:.2f} vs baseline {base_fcr:.2f}"
        f"; cost {'ok' if cost_ok else 'over'}, latency {'ok' if lat_ok else 'over'}"
    )
    return passed, note


def compute_overhead_ratio(
    runs: list[Run],
    params: GovernanceParams,
    baseline_runs: list[Run] | None = None,
    class_map: dict[str, str] | None = None,
    meta_map: dict[str, RunMeta] | None = None,
) -> dict[str, OverheadRatioStat]:
    """Per-task-class governance cost-vs-benefit (spec §13.3, risk R9).

    The dollar `ratio` is estimate-driven (it depends entirely on `params`); the
    `dominance_pass` field is the param-free signal — supply `baseline_runs` (the
    ungoverned A-prime arm) to populate it.

    Benefit model (AB#711): when BOTH `meta_map` (runId -> RunMeta, from
    `loader.build_run_meta_map`) and `baseline_runs` are supplied, benefit is
    baseline-relative — the verifier-flagged false completions (`falsePass`) the
    governed arm PREVENTED versus the baseline arm, per class. Otherwise it falls
    back to the legacy within-config suspect-pass proxy. `OverheadRatioStat.
    benefit_model` records which model produced each number ("baseline-relative"
    vs "proxy") — they are not comparable.

    `class_map` (runId -> A/B/C/misc) is threaded into classification so real
    runtime runs group by their bench task class instead of collapsing into a
    single `"unknown"` bucket. When omitted but `meta_map` is given, it is derived
    from the meta categories. None on both preserves the prior fixture.json /
    task-id fallback behaviour exactly.
    """
    if class_map is None and meta_map is not None:
        class_map = {run_id: m.category for run_id, m in meta_map.items()}

    use_baseline = meta_map is not None and baseline_runs is not None
    benefit_model = "baseline-relative" if use_baseline else "proxy"

    grouped: dict[str, list[Run]] = defaultdict(list)
    for r in runs:
        grouped[task_class_of(r, class_map)].append(r)

    baseline_grouped: dict[str, list[Run]] = defaultdict(list)
    for r in baseline_runs or []:
        baseline_grouped[task_class_of(r, class_map)].append(r)

    out: dict[str, OverheadRatioStat] = {}
    for task_class, group in sorted(grouped.items()):
        cost = _class_cost(group, params)
        base_group = baseline_grouped.get(task_class, [])
        if use_baseline:
            benefit = _class_benefit_baseline_relative(group, base_group, params, meta_map)
        else:
            benefit = _class_benefit(group, params)
        ratio = benefit / cost if cost else 0.0
        dominance_pass, dominance_note = _dominance(
            group,
            base_group if baseline_runs is not None else None,
            meta_map if use_baseline else None,
        )
        out[task_class] = OverheadRatioStat(
            task_class=task_class,
            runs=len(group),
            cost_usd=cost,
            benefit_usd=benefit,
            ratio=ratio,
            meets_threshold=ratio >= 1.0,
            dominance_pass=dominance_pass,
            dominance_note=dominance_note,
            benefit_model=benefit_model,
        )
    return out
