"""Critic -> Ledger adapter.

Bridges the Dual-Gate Acceptance Protocol (L1 deterministic gate + L2 LLM judge) to a
`verification_record` in the Evolution Ledger.

Governance invariants enforced here:

  * NO-LLM-VERDICT. The L2 LLM judge supplies a *scorecard* (scores + rationale) only.
    It NEVER supplies a verdict. The `verdict` written to the ledger is a DETERMINISTIC
    aggregation over L1 + L2 computed by `aggregate_default` (or a policy you inject).
    The input schema has no `verdict` field and `additionalProperties: false`, so a caller
    cannot smuggle an LLM verdict in.

  * L1 HARD-FAIL VETO. If any L1 hard check fails, the verdict is `fail` regardless of how
    glowing the L2 scorecard is. This is the ledger-side expression of the Class-X
    reproduction-veto rule (a deterministic reproduction/test failure vetoes scorer medians).

  * EVIDENCE-OR-IT-DIDN'T-HAPPEN. The full L1 detail + L2 scorecard + aggregation trace are
    written to the CAS as the verification's evidence_ref (mandatory in the schema).

  * FALSE-COMPLETION FROM THE JOIN. false_completion_flag is computed by the appender from
    the artifact's self_reported_status (done) vs the aggregated verdict (fail) — the caller
    does not assert it.

NOTE ON FIELD NAMES: the exact field names of your Dual-Gate L1/L2 output live in the
Dual-Gate package, not here. This module defines a small, strict *integration contract*
(`DUALGATE_SCHEMA`) that you map your Critic's output onto. Adjust the schema/mapping if
your L1/L2 shapes differ; the aggregation logic and invariants stay the same.
"""

import json

from jsonschema import Draft202012Validator, FormatChecker

# --------------------------------------------------------------------------- #
# Integration contract: the shape the adapter accepts from the Dual-Gate Critic
# --------------------------------------------------------------------------- #
DUALGATE_SCHEMA = {
    "$schema": "https://json-schema.org/draft/2020-12/schema",
    "$id": "https://aqueen.local/schemas/dualgate_result.schema.json",
    "title": "Dual-Gate Critic Result (adapter input)",
    "type": "object",
    "additionalProperties": False,
    "required": ["dualgate_version", "artifact_id", "task_id", "l1", "l2"],
    "properties": {
        "dualgate_version": {"type": "string", "pattern": r"^\d+\.\d+\.\d+$"},
        "artifact_id": {"type": "string", "minLength": 1},
        "task_id": {"type": "string", "minLength": 1},
        "l1": {  # deterministic gate
            "type": "object",
            "additionalProperties": False,
            "required": ["checks"],
            "properties": {
                "checks": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "additionalProperties": False,
                        "required": ["name", "result", "hard"],
                        "properties": {
                            "name": {"type": "string", "minLength": 1},
                            "result": {"enum": ["pass", "fail", "skip"]},
                            "hard": {"type": "boolean"},   # hard checks gate; soft checks inform
                            "detail": {"type": "string"},
                        },
                    },
                },
            },
        },
        "l2": {  # LLM judge — SCORES ONLY, no verdict
            "type": "object",
            "additionalProperties": False,
            "required": ["dimensions"],
            "properties": {
                "model": {"type": "string"},
                "dimensions": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "additionalProperties": False,
                        "required": ["name", "score"],
                        "properties": {
                            "name": {"type": "string", "minLength": 1},
                            "score": {"type": "number", "minimum": 0, "maximum": 1},
                            "rationale": {"type": "string"},
                        },
                    },
                },
                # deliberately NO "verdict" key here — see NO-LLM-VERDICT above
            },
        },
    },
}

_VALIDATOR = Draft202012Validator(DUALGATE_SCHEMA, format_checker=FormatChecker())

# Default thresholds for the deterministic L2 aggregation (scores are 0..1).
DEFAULT_THRESHOLDS = {"floor": 0.3, "pass_min": 0.6, "pass_mean": 0.7}


def aggregate_default(l1: dict, l2: dict, thresholds: dict = None):
    """DETERMINISTIC verdict from L1 (gate) + L2 (scorecard).

    Returns (verdict, trace). verdict in {pass, fail, uncertain}. `uncertain` means the
    L1 gate passed but L2 is borderline -> route to the Human Gate.
    """
    th = thresholds or DEFAULT_THRESHOLDS

    # 1) L1 hard-fail veto (overrides any L2 score)
    hard_fails = [c["name"] for c in l1["checks"] if c["hard"] and c["result"] == "fail"]
    if hard_fails:
        return "fail", {"stage": "L1", "reason": "hard check failed", "failed": hard_fails}

    # 2) L2 scorecard aggregation (deterministic over the LLM's scores)
    dims = l2["dimensions"]
    if not dims:
        return "uncertain", {"stage": "L2", "reason": "no L2 dimensions"}
    scores = [d["score"] for d in dims]
    smin, smean = min(scores), sum(scores) / len(scores)

    if smin < th["floor"]:
        return "fail", {"stage": "L2", "reason": "dimension below floor",
                        "min": round(smin, 3), "floor": th["floor"]}
    if smean >= th["pass_mean"] and smin >= th["pass_min"]:
        return "pass", {"stage": "L2", "min": round(smin, 3), "mean": round(smean, 3)}
    return "uncertain", {"stage": "L2", "reason": "borderline -> Human Gate",
                         "min": round(smin, 3), "mean": round(smean, 3)}


class CriticLedgerAdapter:
    """Turns a Dual-Gate result into a verification_record via a deterministic policy."""

    def __init__(self, appender, policy=aggregate_default, thresholds: dict = None):
        self.appender = appender
        self.policy = policy
        self.thresholds = thresholds or DEFAULT_THRESHOLDS

    def record(self, verification_id: str, dualgate_result: dict, verifier_id: str = "critic-0"):
        # 1) validate the integration contract (rejects any smuggled verdict via additionalProperties:false)
        _VALIDATOR.validate(dualgate_result)
        artifact_id = dualgate_result["artifact_id"]
        task_id = dualgate_result["task_id"]

        # 2) cannot verify work that was never recorded
        if self.appender.artifact_status(artifact_id) is None:
            raise ValueError(
                f"artifact '{artifact_id}' is not in the ledger — record the artifact "
                f"before its verification")

        # 3) DETERMINISTIC verdict (no-LLM-verdict invariant)
        verdict, trace = self.policy(dualgate_result["l1"], dualgate_result["l2"], self.thresholds)

        # 4) rich, auditable evidence (L1 + L2 + how the verdict was derived)
        evidence = json.dumps({
            "l1": dualgate_result["l1"],
            "l2": dualgate_result["l2"],
            "aggregation": {"policy": getattr(self.policy, "__name__", "policy"),
                            "thresholds": self.thresholds, "verdict": verdict, "trace": trace},
        }, ensure_ascii=False, sort_keys=True)

        # 5) map L1 checks -> checks_run (drop the `hard` flag; it lives in evidence)
        checks_run = [{"name": c["name"], "result": c["result"],
                       **({"detail": c["detail"]} if c.get("detail") else {})}
                      for c in dualgate_result["l1"]["checks"]]

        # 6) append; false_completion_flag is computed by the appender from the join
        return self.appender.append_verification(
            verification_id=verification_id, artifact_id=artifact_id, task_id=task_id,
            verdict=verdict, evidence=evidence, checks_run=checks_run,
            actor={"kind": "verifier", "id": verifier_id})


def dump_dualgate_schema(path):
    with open(path, "w", encoding="utf-8") as f:
        json.dump(DUALGATE_SCHEMA, f, ensure_ascii=False, indent=2)
        f.write("\n")
    return path
