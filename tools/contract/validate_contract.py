#!/usr/bin/env python3
"""
AQueen Task Contract validator (step 10 — validate-before-execute gate).

Does two things:
  1. SCHEMA validation of the contract against task_contract.schema.json (draft 2020-12).
  2. SEMANTIC check: is there at least one machine-checkable acceptance_criterion
     (check_type in {deterministic, test})? A contract with no machine check is a
     spec-smell (MAST FM-1.x); execution is blocked.

Usage:
    python validate_contract.py path/to/contract.json
    python validate_contract.py --selftest        # run over examples + a negative case

Requires: pip install jsonschema
"""
import json
import sys
import os
from pathlib import Path

try:
    from jsonschema import Draft202012Validator
except ImportError:
    print("ERROR: jsonschema package required -> pip install jsonschema", file=sys.stderr)
    sys.exit(2)

HERE = Path(__file__).resolve().parent
SCHEMA_PATH = HERE / "task_contract.schema.json"


def load_schema():
    with open(SCHEMA_PATH, encoding="utf-8") as f:
        return json.load(f)


def validate_contract(contract: dict, schema: dict):
    """Returns (ok: bool, errors: list[str])."""
    errors = []

    # 1. Schema validation
    validator = Draft202012Validator(schema)
    for err in sorted(validator.iter_errors(contract), key=lambda e: e.path):
        loc = "/".join(str(p) for p in err.path) or "(root)"
        errors.append(f"[schema] {loc}: {err.message}")

    # 2. Semantics: at least one machine-checkable criterion
    crits = contract.get("acceptance_criteria", [])
    machine = [c for c in crits if c.get("check_type") in ("deterministic", "test")]
    if crits and not machine:
        errors.append(
            "[semantic] no acceptance_criterion is machine-checkable "
            "(none deterministic/test) — spec-smell, execution blocked"
        )

    # 3. Semantics: requires_verification should be True (false-completion guard)
    tc = contract.get("termination_conditions", {})
    if tc.get("requires_verification") is False:
        errors.append(
            "[semantic] termination_conditions.requires_verification=false — "
            "false-completion guard is disabled (warning)"
        )

    return (len(errors) == 0, errors)


def _print_result(name, ok, errors):
    mark = "PASS" if ok else "FAIL"
    print(f"  [{mark}] {name}")
    for e in errors:
        print(f"         {e}")


def selftest():
    schema = load_schema()
    examples_dir = HERE / "examples"
    print("== Valid examples (expect PASS) ==")
    all_good = True
    for fn in sorted(examples_dir.glob("contract_*.json")):
        with open(fn, encoding="utf-8") as f:
            contract = json.load(f)
        ok, errors = validate_contract(contract, schema)
        _print_result(fn.name, ok, errors)
        all_good = all_good and ok

    print("\n== Negative case (expect FAIL) ==")
    # Deliberately broken contract: deterministic criterion without check_ref,
    # an extra field, and an unknown status.
    broken = {
        "task_id": "BROKEN-001",
        "schema_version": "1.0",
        "intent": "broken contract for the negative test",
        "output_spec": {"type": "text"},
        "acceptance_criteria": [
            {"id": "AC1", "description": "deterministic without check_ref",
             "check_type": "deterministic"}
        ],
        "termination_conditions": {
            "success_predicate": "x",
            "requires_verification": True
        },
        "verification_method": {
            "gate1": {"scope": "s"},
            "gate2": {"scope": "s"}
        },
        "status": "not_a_real_status",
        "surprise_field": "must be rejected (additionalProperties: false)"
    }
    ok, errors = validate_contract(broken, schema)
    _print_result("broken_contract (inline)", ok, errors)
    negative_ok = not ok  # for the negative case, success = it failed

    print()
    if all_good and negative_ok:
        print("RESULT: schema works — valid examples passed, broken contract rejected.")
        return 0
    print("RESULT: SOMETHING IS WRONG — check the output above.")
    return 1


def main():
    if len(sys.argv) == 2 and sys.argv[1] == "--selftest":
        sys.exit(selftest())
    if len(sys.argv) != 2:
        print(__doc__)
        sys.exit(2)
    schema = load_schema()
    with open(sys.argv[1], encoding="utf-8") as f:
        contract = json.load(f)
    ok, errors = validate_contract(contract, schema)
    _print_result(sys.argv[1], ok, errors)
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
