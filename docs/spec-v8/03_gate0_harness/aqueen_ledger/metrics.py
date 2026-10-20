"""Deterministic metrics — the GATE inputs.

CRITICAL separation of concerns: these metrics are computed by deterministic code, NOT by
an LLM. An LLM analyzer may cluster free-text reasons and DRAFT rule-change proposals
(fuzzy work), but anything that gates autonomy/advancement is computed here, so a
persuasive model cannot inflate its own advancement signal.

Headline metric: false_completion_rate — among artifacts the agent claimed `done`,
the fraction the verifier marked `fail`.
"""

import statistics

# Deterministic reason buckets (stub). Reasons are expected in English (project language).
# The LLM analyzer plugs in for richer clustering, but it may only PROPOSE — application
# of any rule change is gated by a human.
_REASON_KEYWORDS = {
    "tone": ["tone", "formal", "informal", "voice", "style", "wording"],
    "citation": ["citation", "cite", "source", "reference", "attribution"],
    "missing": ["missing", "incomplete", "omitted", "absent", "lacks"],
    "format": ["format", "structure", "layout", "formatting"],
    "scope": ["scope", "out of scope", "irrelevant", "off-topic"],
    "accuracy": ["wrong", "incorrect", "error", "inaccurate", "fail", "failed", "bug"],
}


def _bucket_reason(reason: str) -> str:
    r = (reason or "").lower()
    for bucket, kws in _REASON_KEYWORDS.items():
        if any(kw in r for kw in kws):
            return bucket
    return "other"


def compute_metrics(events, fatigue_latency_ms=3000):
    artifacts = [e for e in events if e["event_type"] == "artifact_record"]
    verifs = [e for e in events if e["event_type"] == "verification_record"]
    gates = [e for e in events if e["event_type"] == "gate_decision_record"]

    status_by_artifact = {a["payload"]["artifact_id"]: a["payload"]["self_reported_status"]
                          for a in artifacts}
    task_by_artifact = {a["payload"]["artifact_id"]: a["payload"]["task_id"]
                        for a in artifacts}

    # ---- false-completion rate ----
    claimed_done = [v for v in verifs
                    if status_by_artifact.get(v["payload"]["artifact_id"]) == "done"]
    false_completions = [v for v in claimed_done if v["payload"]["verdict"] == "fail"]
    fc_rate = (len(false_completions) / len(claimed_done)) if claimed_done else None
    # cross-check against the stored flag (the appender's mechanism)
    flagged = [v for v in verifs if v["payload"].get("false_completion_flag")]

    # ---- evidence completeness (evidence-or-it-didn't-happen) ----
    missing_evidence = [v for v in verifs if not v["payload"].get("evidence_ref")]

    # ---- gate decision rates ----
    n_gates = len(gates)
    def _rate(d):
        return (sum(1 for g in gates if g["payload"]["decision"] == d) / n_gates) if n_gates else None

    # ---- latency / fatigue ----
    lats = [g["payload"]["decision_latency_ms"] for g in gates]
    # fatigue heuristic: longest run of consecutive approvals each below threshold
    longest_fast_approve_run = cur = 0
    for g in gates:
        p = g["payload"]
        if p["decision"] == "approve" and p["decision_latency_ms"] < fatigue_latency_ms:
            cur += 1
            longest_fast_approve_run = max(longest_fast_approve_run, cur)
        else:
            cur = 0

    # ---- reason buckets ----
    buckets = {}
    for g in gates:
        if g["payload"]["decision"] in ("reject", "edit"):
            b = _bucket_reason(g["payload"]["reason"])
            buckets[b] = buckets.get(b, 0) + 1

    # ---- pass^k (per task, all attempts pass) ----
    verdicts_by_task = {}
    for v in verifs:
        t = task_by_artifact.get(v["payload"]["artifact_id"])
        verdicts_by_task.setdefault(t, []).append(v["payload"]["verdict"])
    pass_caret_k = {}
    for t, vs in verdicts_by_task.items():
        k = len(vs)
        pass_caret_k.setdefault(k, []).append(all(x == "pass" for x in vs))
    pass_k_summary = {f"k={k}": {"tasks": len(flags),
                                 "pass^k": sum(flags) / len(flags)}
                      for k, flags in pass_caret_k.items()}

    return {
        "events_total": len(events),
        "counts": {"task": sum(1 for e in events if e["event_type"] == "task_record"),
                   "artifact": len(artifacts), "verification": len(verifs),
                   "gate_decision": len(gates)},
        "false_completion": {
            "rate": fc_rate,
            "numerator": len(false_completions),
            "denominator_claimed_done": len(claimed_done),
            "flagged_by_appender": len(flagged),
            "cross_check_ok": len(flagged) == len(false_completions),
        },
        "evidence": {"verifications": len(verifs), "missing_evidence": len(missing_evidence)},
        "gate": {"total": n_gates, "approve_rate": _rate("approve"),
                 "reject_rate": _rate("reject"), "edit_rate": _rate("edit")},
        "latency_ms": {"mean": (round(statistics.mean(lats), 1) if lats else None),
                       "median": (statistics.median(lats) if lats else None),
                       "min": (min(lats) if lats else None),
                       "max": (max(lats) if lats else None),
                       "longest_fast_approve_run": longest_fast_approve_run,
                       "fatigue_threshold_ms": fatigue_latency_ms},
        "reject_reason_buckets": buckets,
        "pass_caret_k": pass_k_summary,
    }
