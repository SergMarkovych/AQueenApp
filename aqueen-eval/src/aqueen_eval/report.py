"""Render a `Summary` as a markdown report."""

from __future__ import annotations

from io import StringIO

from aqueen_eval.analyzer import Summary


def _fmt_ms(ms: float) -> str:
    if ms >= 1000:
        return f"{ms / 1000:.2f} s"
    return f"{ms:.0f} ms"


def _pct(n: int, total: int) -> str:
    return f"{(100 * n / total):.1f}%" if total else "n/a"


def render_markdown(s: Summary, *, runs_dir: str = "runs/") -> str:
    out = StringIO()
    w = out.write

    w(f"# AQueen run eval — `{runs_dir}`\n\n")
    w(f"Total runs: **{s.total_runs}**\n\n")

    if s.total_runs == 0:
        w("_No runs found._\n")
        return out.getvalue()

    w("## Outcome\n\n")
    for result, count in s.by_result.most_common():
        w(f"- `{result}`: {count} ({_pct(count, s.total_runs)})\n")
    w("\n")

    w("## Critic verdict\n\n")
    for verdict, count in s.by_critic_verdict.most_common():
        w(f"- `{verdict}`: {count} ({_pct(count, s.total_runs)})\n")
    w("\n")

    w("## Semantic grade\n\n")
    if not s.by_semantic_grade or all(k == "(none)" for k in s.by_semantic_grade):
        w("_No SemanticGrade data — runs predate AB#22 or grader was skipped (empty diff / non-success)._\n\n")
    else:
        for grade, count in s.by_semantic_grade.most_common():
            w(f"- `{grade}`: {count} ({_pct(count, s.total_runs)})\n")
        if s.suspect_pass_count > 0:
            w(f"\n**Suspect passes:** {s.suspect_pass_count} run(s) had mechanical Success but SemanticGrade Concerns — the bucket ADR-0009 was built to surface.\n")
        w("\n")

    w("## Run averages\n\n")
    w(f"- steps (mean): **{s.avg_steps:.2f}**\n")
    w(f"- duration (mean): **{_fmt_ms(s.avg_duration_ms)}**\n")
    w(f"- duration (p50): **{_fmt_ms(s.p50_duration_ms)}**\n")
    w(f"- input tokens (sum): **{s.total_input_tokens:,}**\n")
    w(f"- output tokens (sum): **{s.total_output_tokens:,}**\n")
    w(f"- cost (sum): **{s.total_cost} {s.cost_currency}**\n\n")

    w("## Action kinds (ledger)\n\n")
    if s.action_kinds:
        for kind, count in s.action_kinds.most_common():
            err = s.action_errors.get(kind, 0)
            err_note = f" — {err} error(s)" if err else ""
            w(f"- `{kind}`: {count}{err_note}\n")
    else:
        w("_No ledger entries._\n")
    w("\n")

    w("## Verification statuses\n\n")
    if s.verification_statuses:
        for status, count in s.verification_statuses.most_common():
            w(f"- `{status}`: {count}\n")
    else:
        w("_No verifications._\n")
    w("\n")

    w("## Per-model statistics\n\n")
    if s.per_model:
        w("| model | calls | input | output | cost | avg duration | p50 duration |\n")
        w("|---|---:|---:|---:|---:|---:|---:|\n")
        for m in s.per_model:
            w(
                f"| `{m.model_id}` "
                f"| {m.call_count} "
                f"| {m.total_input_tokens:,} "
                f"| {m.total_output_tokens:,} "
                f"| {m.total_cost} "
                f"| {_fmt_ms(m.avg_duration_ms)} "
                f"| {_fmt_ms(m.p50_duration_ms)} |\n"
            )
    else:
        w("_No model calls recorded._\n")
    w("\n")

    _render_overhead_ratio(w, s)

    return out.getvalue()


def _dominance_cell(pass_: bool | None, note: str) -> str:
    label = "n/a" if pass_ is None else ("PASS" if pass_ else "FAIL")
    return f"{label} ({note})"


def _render_overhead_ratio(w, s: Summary) -> None:
    w("## Governance overhead-ratio\n\n")
    stats = s.overhead_ratio_by_task_class
    if not stats:
        w("_No task-class data._\n\n")
        return
    models = {st.benefit_model for st in stats.values()}
    w(
        "> Caveat: the USD **ratio** below is estimate-driven — it depends entirely "
        "on `GovernanceParams` (value-of-time, rework hours, incident cost, infra). "
        "Treat it as directional, not authoritative. The **dominance** column is the "
        "param-free signal (governed arm vs an ungoverned baseline on "
        "false-completion-rate + cost/latency guardrails); read it first.\n\n"
    )
    if "baseline-relative" in models:
        w(
            "> Benefit model: **baseline-relative** — benefit is the verifier-flagged "
            "false completions (`falsePass`) the governed arm PREVENTED versus the "
            "ungoverned baseline arm, per class. This is the AB#711 model.\n\n"
        )
    if "proxy" in models:
        w(
            "> Benefit model: **proxy** — benefit is the legacy within-config "
            "suspect-pass count (mechanical Success + SemanticGrade Concerns). No "
            "baseline / verifier signal was available, so this reads ~0 on a clean "
            "governed arm by construction; it is NOT comparable to the "
            "baseline-relative number.\n\n"
        )
    w("| task class | runs | cost (USD) | benefit (USD) | benefit model | ratio | meets >=1 | dominance |\n")
    w("|---|---:|---:|---:|---|---:|:--:|---|\n")
    for tc in sorted(stats):
        st = stats[tc]
        w(
            f"| `{st.task_class}` "
            f"| {st.runs} "
            f"| {st.cost_usd:.2f} "
            f"| {st.benefit_usd:.2f} "
            f"| {st.benefit_model} "
            f"| {st.ratio:.2f} "
            f"| {'yes' if st.meets_threshold else 'no'} "
            f"| {_dominance_cell(st.dominance_pass, st.dominance_note)} |\n"
        )
    w("\n")
