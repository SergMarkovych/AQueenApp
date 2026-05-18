"""Aggregate a list of `Run` into a `Summary`. Pure functions, no I/O."""

from __future__ import annotations

from collections import Counter
from dataclasses import dataclass, field
from decimal import Decimal
from statistics import mean, median

from aqueen_eval.loader import Run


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


def _safe_mean(xs: list[float]) -> float:
    return float(mean(xs)) if xs else 0.0


def _safe_median(xs: list[float]) -> float:
    return float(median(xs)) if xs else 0.0


def summarize(runs: list[Run]) -> Summary:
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
    )
