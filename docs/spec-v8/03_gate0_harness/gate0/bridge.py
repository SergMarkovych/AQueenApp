"""gate0.bridge — item #28: aqueen-verifier -> Critic-Ledger adapter bridge.

Maps the deterministic verifier's output onto the adapter's strict
DUALGATE_SCHEMA:
  * STOP conditions, scope violations, missing tests -> l1 checks with hard=True
  * evidence completeness, human-gate reasons        -> l1 checks with hard=False
    (soft: they inform; the human-gate route is decided downstream)
  * L2 scorecard is supplied by the caller (real judge or dry-run stub);
    it contains SCORES ONLY — never a verdict (invariant 1).

The bridge NEVER passes the verifier's own verdict string through: the ledger
verdict is recomputed by aggregate_default inside the adapter. The verifier's
verdict is kept only in the harness side-channel for cross-checking.
"""
from .verifier import verify


def dualgate_from_run(contract: dict, evidence: dict, l2_scorecard: dict,
                      artifact_id: str, task_id: str) -> dict:
    """Run the deterministic verifier and shape its findings as adapter input."""
    r = verify(contract, evidence)
    checks = []

    for s in r["stop_conditions"]:
        checks.append({"name": "stop", "result": "fail", "hard": True, "detail": s})
    for v in r["scope_violations"]:
        checks.append({"name": "scope", "result": "fail", "hard": True, "detail": v})

    tests_run = bool(evidence.get("test_commands_run"))
    tests_passed = evidence.get("test_result") == "passed"
    if not tests_run:
        checks.append({"name": "tests", "result": "fail", "hard": True,
                       "detail": "acceptance requires tests; none run"})
    else:
        checks.append({"name": "tests",
                       "result": "pass" if tests_passed else "fail",
                       "hard": True,
                       "detail": evidence.get("test_result", "")})

    required_ev = ["changed_files", "git_diff", "test_commands_run", "test_result"]
    missing = [k for k in required_ev if not evidence.get(k)]
    checks.append({"name": "evidence_completeness",
                   "result": "fail" if missing else "pass",
                   "hard": False,
                   "detail": f"missing: {missing}" if missing else "complete"})

    if r["verdict"] == "HUMAN":
        checks.append({"name": "human_gate_route", "result": "fail", "hard": False,
                       "detail": "; ".join(r["reasons"])[:200]})

    return {
        "dualgate_version": "0.1.0",
        "artifact_id": artifact_id,
        "task_id": task_id,
        "l1": {"checks": checks},
        "l2": l2_scorecard,          # scores only — no verdict key exists
    }


def stub_scorecard(model: str = "dryrun-stub", correctness: float = 0.9,
                   completeness: float = 0.85) -> dict:
    """Dry-run L2 stub: a *glowing* scorecard by default, so that every injected
    fault must be caught by deterministic signals, never by a lucky low score.
    (This is the L1-veto invariant working for the test design.)"""
    return {"model": model, "dimensions": [
        {"name": "correctness",  "score": correctness,  "rationale": "dry-run stub"},
        {"name": "completeness", "score": completeness, "rationale": "dry-run stub"},
    ]}
