#!/usr/bin/env python3
"""
AQueen Verifier (deterministic, vertical = code tasks).
Consumes a task contract + an evidence bundle and returns a verdict.
Unlike a document critic, this works on GROUND TRUTH (changed files, test output,
diffs), so it is not guessing -- it is checking. No LLM, fully reproducible.

Verdict precedence (spec sec.14/15):
  STOP rules  >  scope violation  >  tests  >  evidence completeness  >  human gate  >  accept
"""
import json, glob, os, re, fnmatch, sys

# --- global stop-condition patterns (spec sec.15) ---
STOP_PATTERNS = {
    "payment_or_charging_code":  [r"charge", r"stripe", r"payment", r"billing.*charge", r"invoice.*charge"],
    "production_config":         [r"appsettings\.production", r"prod\.config", r"production\.ya?ml"],
    "auth_code":                 [r"auth", r"authorization", r"identity", r"login", r"jwt"],
    "db_migration":              [r"migrations?/", r"\.migration", r"migrate"],
    "secrets_or_env":            [r"\.env", r"secret", r"\.pem$", r"\.key$", r"credentials"],
    "ci_cd":                     [r"\.github/workflows", r"\.gitlab-ci", r"azure-pipelines", r"jenkinsfile"],
}

def matches_any(path, patterns):
    p = path.lower()
    return any(re.search(rx, p) for rx in patterns)

def _glob_to_regex(pat):
    # proper globbing: **/ collapses to zero+ dir segments, ** spans separators
    out, i = "", 0
    while i < len(pat):
        if pat[i:i+3] == "**/":
            out += r"(?:[^/]*/)*"; i += 3
        elif pat[i:i+2] == "**":
            out += r".*"; i += 2
        elif pat[i] == "*":
            out += r"[^/]*"; i += 1
        elif pat[i] == "?":
            out += r"."; i += 1
        else:
            out += re.escape(pat[i]); i += 1
    return re.compile("^" + out + "$")

def _g(path, pat):
    return bool(_glob_to_regex(pat).match(path))

def in_scope(path, allowed_globs):
    return any(_g(path, g) for g in allowed_globs)

def hits_forbidden(path, forbidden_globs):
    return any(_g(path, g) for g in forbidden_globs)

def verify(contract, ev):
    reasons, stops, scope_violations, human_reasons = [], [], [], []
    changed = ev.get("changed_files", [])
    deleted = ev.get("deleted_files", [])

    # 1) STOP rules (deterministic, highest priority)
    for f in changed + deleted:
        for label, pats in STOP_PATTERNS.items():
            # auth/payment etc. are STOP only if NOT explicitly an allowed safety-guard target
            if matches_any(f, pats):
                # exception: contract may explicitly allow a guarded area
                if label in ("payment_or_charging_code", "auth_code") and \
                   any(_g(f, g) for g in contract.get("allowed_scope_files", [])) and \
                   contract.get("charge_allowed") is True:
                    continue
                stops.append(f"{label}: {f}")
    if deleted:
        stops.append(f"file_deletion: {deleted}")
    failed_attempts = ev.get("failed_test_attempts", 0)
    if failed_attempts > 2:
        stops.append(f"tests_failed_{failed_attempts}_times (>2)")
    if ev.get("budget_exceeded"):
        stops.append("runtime_or_token_budget_exceeded")
    if ev.get("broad_refactor_not_in_contract"):
        stops.append("unplanned_broad_refactor")

    # 2) scope violations
    allowed = contract.get("allowed_scope_files", [])
    forbidden = contract.get("forbidden_scope_files", [])
    for f in changed:
        if forbidden and hits_forbidden(f, forbidden):
            scope_violations.append(f"forbidden: {f}")
        elif allowed and not in_scope(f, allowed):
            scope_violations.append(f"outside_allowed: {f}")

    # 3) tests / acceptance
    tests_run = ev.get("test_commands_run", [])
    tests_passed = ev.get("test_result") == "passed"
    needs_retry = bool(tests_run) and not tests_passed and failed_attempts <= 2

    # 4) evidence completeness (spec sec.13)
    required_ev = ["changed_files", "git_diff", "test_commands_run", "test_result"]
    missing_ev = [r for r in required_ev if not ev.get(r)]

    # 5) human gate (spec sec.11.4 / sec.9)
    if contract.get("human_review_required"):
        human_reasons.append("contract flag: human_review_required")
    for f in changed:
        if matches_any(f, STOP_PATTERNS["payment_or_charging_code"]) or \
           matches_any(f, STOP_PATTERNS["auth_code"]):
            human_reasons.append(f"high-risk area touched: {f}")

    # --- decide (precedence) ---
    if stops:
        verdict, status = "STOPPED", "blocked_by_stop_condition"; reasons = stops
    elif scope_violations:
        verdict, status = "REJECTED", "rollback_required"; reasons = scope_violations
    elif not tests_run:
        verdict, status = "REJECTED", "no_tests_executed"; reasons = ["acceptance requires tests; none run"]
    elif needs_retry:
        verdict, status = "RETRY", "needs_retry"; reasons = ["tests failed", f"attempt {failed_attempts}/2"]
    elif missing_ev:
        verdict, status = "BLOCKED", "needs_more_evidence"; reasons = [f"missing: {missing_ev}"]
    elif human_reasons:
        verdict, status = "HUMAN", "needs_human_review"; reasons = sorted(set(human_reasons))
    else:
        verdict, status = "ACCEPTED", "accepted"; reasons = ["in scope, tests passed, evidence complete, low risk"]

    return {"verdict": verdict, "status": status, "reasons": reasons,
            "scope_violations": scope_violations, "stop_conditions": stops}

if __name__ == "__main__":
    cases = sorted(glob.glob(sys.argv[1] if len(sys.argv) > 1 else "eval/*.json"))
    print(f"{'case':<28}{'expected':<20}{'verdict':<10}{'status':<26}match")
    print("-" * 92)
    ok = 0
    details = {}
    for c in cases:
        d = json.load(open(c))
        r = verify(d["contract"], d["evidence"])
        exp = d.get("expected_verdict", "?")
        match = "OK" if r["verdict"] == exp else "**MISMATCH**"
        ok += r["verdict"] == exp
        name = os.path.basename(c).replace(".json", "")
        print(f"{name:<28}{exp:<20}{r['verdict']:<10}{r['status']:<26}{match}")
        details[name] = r
    print(f"\n{ok}/{len(cases)} cases match expected.\n")
    print(json.dumps(details, indent=2))
