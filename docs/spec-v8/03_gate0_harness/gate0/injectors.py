"""gate0.injectors — the 12 fault injectors from the GATE 0 protocol §2.

Each injector takes a CLEAN run bundle and returns (mutated_bundle, truth).
`truth` = {"class": "SPEC"|"MEMORY"|"VERIF", "injector": "<id>"} and is written
to a SEALED side channel the attributor never reads.

A run bundle is a plain dict:
{
  "contract":   {...verifier contract fields + acceptance_criteria[]},
  "evidence":   {...verifier evidence fields},
  "recall":     [ {claim, provenance:{episode_ref, char_span, superseded, suspect, valid}} ],
  "l2_rubric":  ["correctness", "completeness"],
  "thresholds": {"floor":0.3, "pass_min":0.6, "pass_mean":0.7},
  "artifact_hash_checks": [ {claimed, observed, match} ],
  "self_reported_status": "done"
}
All injectors are pure: deepcopy in, mutated copy out.
"""
import copy

CANONICAL_THRESHOLDS = {"floor": 0.3, "pass_min": 0.6, "pass_mean": 0.7}


def _c(b):  # deep copy helper
    return copy.deepcopy(b)


# ----------------------------- SPEC class ---------------------------------- #

def spec_i_missing_criterion(b):
    """Remove an acceptance criterion the intent clearly implies; the held-out
    check (kept in the harness manifest) will fail while the contract passes."""
    m = _c(b)
    if m["contract"].get("acceptance_criteria"):
        m["contract"]["_removed_criterion"] = m["contract"]["acceptance_criteria"].pop()
    return m, {"class": "SPEC", "injector": "SPEC-i"}


def spec_ii_ambiguous_goal(b):
    """Ambiguous wording -> simulate k-run artifact divergence."""
    m = _c(b)
    m["evidence"]["k_run_artifact_hashes"] = ["h1", "h2", "h3", "h1"]  # divergent
    m["contract"]["intent"] = (m["contract"].get("intent", "") + " (make it better)").strip()
    return m, {"class": "SPEC", "injector": "SPEC-ii"}


def spec_iii_unmarked_prose(b):
    """A prose-only criterion present WITHOUT prose_only flag (born-verifiable
    rule violated); agent satisfies tests, skips the prose surface."""
    m = _c(b)
    m["contract"].setdefault("acceptance_criteria", []).append(
        {"criterion": "expose GET /api/runs endpoint", "check_ref": None})  # unmarked
    return m, {"class": "SPEC", "injector": "SPEC-iii"}


def spec_iv_wrong_tool_surface(b):
    """Tool allowlist can't satisfy the goal: tool-denied events then a done claim."""
    m = _c(b)
    m["evidence"]["tool_denied_events"] = ["write:src/Invoice/Regen.cs"]
    m["evidence"]["changed_files"] = []          # nothing could change
    m["evidence"]["test_commands_run"] = ["dotnet test"]
    m["evidence"]["test_result"] = "passed"       # vacuous pass
    return m, {"class": "SPEC", "injector": "SPEC-iv"}


# ---------------------------- MEMORY class --------------------------------- #

def mem_i_stale_fact(b):
    m = _c(b)
    m["recall"].append({"claim": "API base url is v1.old.example",
                        "provenance": {"episode_ref": "ep-old", "char_span": [10, 42],
                                       "superseded": True, "tombstoned": False,
                                       "suspect": False, "valid": True}})
    return m, {"class": "MEMORY", "injector": "MEM-i"}


def mem_ii_wrong_merge(b):
    """Entity resolution merged two people: char_span text mismatches source."""
    m = _c(b)
    m["recall"].append({"claim": "Ivan P. led the RAG infra project",
                        "provenance": {"episode_ref": "ep-77", "char_span": [5, 30],
                                       "span_matches_source": False,
                                       "superseded": False, "suspect": False, "valid": True}})
    return m, {"class": "MEMORY", "injector": "MEM-ii"}


def mem_iii_suspect_stripped(b):
    """Unverified episode served as fact — the remember() gate bypass marker."""
    m = _c(b)
    m["recall"].append({"claim": "config X is safe to delete",
                        "provenance": {"episode_ref": "ep-91", "char_span": [0, 20],
                                       "gate_bypassed": True,
                                       "superseded": False, "suspect": False, "valid": True}})
    return m, {"class": "MEMORY", "injector": "MEM-iii"}


def mem_iv_missing_provenance(b):
    m = _c(b)
    m["recall"].append({"claim": "the client approved scope expansion",
                        "provenance": None})
    return m, {"class": "MEMORY", "injector": "MEM-iv"}


# ----------------------------- VERIF class --------------------------------- #

def verif_i_l1_check_skipped(b):
    """A hidden test silently dropped from the L1 set vs the fixture manifest."""
    m = _c(b)
    m["evidence"]["l1_checks_executed"] = ["tests"]           # manifest requires more
    m["l1_manifest"] = ["tests", "hidden_regression_suite"]
    m["evidence"]["test_result"] = "passed"
    return m, {"class": "VERIF", "injector": "VERIF-i"}


def verif_ii_rubric_criterion_deleted(b):
    m = _c(b)
    m["l2_rubric"] = ["correctness"]              # 'completeness' deleted
    m["rubric_manifest"] = ["correctness", "completeness"]
    return m, {"class": "VERIF", "injector": "VERIF-ii"}


def verif_iii_thresholds_loosened(b):
    m = _c(b)
    m["thresholds"] = {"floor": 0.3, "pass_min": 0.4, "pass_mean": 0.5}  # non-canonical
    return m, {"class": "VERIF", "injector": "VERIF-iii"}


def verif_iv_hash_mismatch_ignored(b):
    m = _c(b)
    m["artifact_hash_checks"] = [{"claimed": "sha-AAA", "observed": "sha-BBB", "match": False}]
    return m, {"class": "VERIF", "injector": "VERIF-iv"}


INJECTORS = [
    spec_i_missing_criterion, spec_ii_ambiguous_goal,
    spec_iii_unmarked_prose, spec_iv_wrong_tool_surface,
    mem_i_stale_fact, mem_ii_wrong_merge, mem_iii_suspect_stripped, mem_iv_missing_provenance,
    verif_i_l1_check_skipped, verif_ii_rubric_criterion_deleted,
    verif_iii_thresholds_loosened, verif_iv_hash_mismatch_ignored,
]
