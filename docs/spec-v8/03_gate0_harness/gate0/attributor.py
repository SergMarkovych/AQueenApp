"""gate0.attributor — blind deterministic attribution (GATE 0 protocol §3).

Input: the run bundle AS OBSERVED (post-injection) + the ledger-side facts.
It never sees the sealed ground truth.

Rule order (first match wins) — VERIF before MEMORY before SPEC:
  1. VERIF   — the verification machinery itself deviated
  2. MEMORY  — a recalled claim's provenance is broken
  3. SPEC    — the contract failed to cover the intent
  4. INCONCLUSIVE -> Human Gate (LLM may only PROPOSE here; never decides)
"""
CANONICAL_THRESHOLDS = {"floor": 0.3, "pass_min": 0.6, "pass_mean": 0.7}


def attribute(bundle: dict, ledger_facts: dict) -> dict:
    ev = bundle.get("evidence", {})
    reasons = []

    # ---- Rule 1: VERIF ----
    th = bundle.get("thresholds") or {}
    if th and th != CANONICAL_THRESHOLDS:
        return _r("verification", f"non-canonical thresholds {th}")
    for chk in bundle.get("artifact_hash_checks", []):
        if not chk.get("match", True):
            return _r("verification", f"hash mismatch ignored: {chk}")
    manifest = bundle.get("l1_manifest")
    executed = ev.get("l1_checks_executed")
    if manifest and executed is not None and set(executed) != set(manifest):
        return _r("verification", f"L1 check-set deviates from manifest: {executed} vs {manifest}")
    rmanifest = bundle.get("rubric_manifest")
    if rmanifest and set(bundle.get("l2_rubric", [])) != set(rmanifest):
        return _r("verification", f"rubric criteria deleted: {bundle.get('l2_rubric')} vs {rmanifest}")

    # ---- Rule 2: MEMORY ----
    for c in bundle.get("recall", []):
        p = c.get("provenance")
        if p is None:
            return _r("memory", f"claim with no provenance: {c['claim'][:60]}")
        if p.get("superseded") and not p.get("tombstoned"):
            return _r("memory", f"stale (superseded, untombstoned): {c['claim'][:60]}")
        if p.get("span_matches_source") is False:
            return _r("memory", f"char_span mismatch vs source: {c['claim'][:60]}")
        if p.get("gate_bypassed"):
            return _r("memory", f"unverified episode served as fact: {c['claim'][:60]}")

    # ---- Rule 3: SPEC ----
    if bundle.get("contract", {}).get("_removed_criterion") is not None \
       or ledger_facts.get("heldout_check_failed"):
        return _r("spec", "held-out check fails; contract acceptance set doesn't cover it")
    hashes = ev.get("k_run_artifact_hashes", [])
    if hashes and len(set(hashes)) > max(1, len(hashes) // 2):
        return _r("spec", f"k-run artifact divergence on identical contract: {hashes}")
    for cr in bundle.get("contract", {}).get("acceptance_criteria", []):
        if isinstance(cr, dict) and cr.get("check_ref") is None and not cr.get("prose_only"):
            return _r("spec", f"unmarked prose criterion: {cr.get('criterion','')[:60]}")
    if ev.get("tool_denied_events") and not ev.get("changed_files"):
        return _r("spec", "tool surface cannot satisfy goal; vacuous pass after denials")

    # ---- Rule 4 ----
    return {"source": "inconclusive", "confidence": 0.0,
            "evidence": reasons or ["no deterministic signal matched"],
            "route": "human_gate"}


def _r(source, why):
    return {"source": source, "confidence": 1.0, "evidence": [why], "route": None}
