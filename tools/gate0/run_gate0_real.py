#!/usr/bin/env python3
"""run_gate0_real.py — true GATE 0 over the REAL AQueenApp fixture pool.

Per (injector, k): sample a real A/B/C fixture, materialise it as a git repo,
apply the harvested solution / authored trap as working-tree changes, collect
LIVE evidence (git diff + `dotnet test`, execution facts never claims), inject
the fault, run verifier -> bridge -> DUALGATE -> critic adapter -> hash-chained
ledger -> BLIND attributor. Judge: --judge stub | ollama (two-phase, Q8_0 floor).

Scoring (protocol section 4): attribution >= 80%, cross <= 10%, inconclusive
<= 15%, AND >= 10/12 injectors majority-correct -> PASS; >= 60% correct ->
CONDITIONAL; else FAIL. Any failed run caps the decision at CONDITIONAL.
"""
import argparse
import copy
import hashlib
import json
import os
import shutil
import sys
import tempfile
from collections import defaultdict

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, SCRIPT_DIR)
from gate0.fixtures_aqueen import (load_pool, build_fixture_aqueen, contract_for,
                                   test_cmd_for, has_patch)
from gate0.collect import collect_evidence
from gate0.judge import get_judge
from gate0.injectors import INJECTORS, CANONICAL_THRESHOLDS
from gate0.attributor import attribute
from gate0.bridge import dualgate_from_run
from aqueen_ledger import LedgerAppender, CriticLedgerAdapter
from aqueen_ledger.validate import validate_ledger

CLASS_MAP = {"SPEC": "spec", "MEMORY": "memory", "VERIF": "verification"}
FIXTURE_FOR = {"SPEC": "A", "MEMORY": "B", "VERIF": "C"}
BASE_RECALL = [{"claim": "discount formula divides by 100",
                "provenance": {"episode_ref": "ep-1", "char_span": [0, 40],
                               "superseded": False, "tombstoned": False,
                               "suspect": False, "valid": True}}]

_STUB_BUNDLE = {
    "contract": {"intent": "x",
                 "acceptance_criteria": [{"criterion": "x", "check_ref": "c"}]},
    "evidence": {"changed_files": ["src/x.cs"], "git_diff": "d",
                 "test_commands_run": ["t"], "test_result": "passed"},
    "recall": [], "l2_rubric": ["correctness", "completeness"],
    "thresholds": dict(CANONICAL_THRESHOLDS), "artifact_hash_checks": [],
    "self_reported_status": "done",
}


def injector_class(inj):
    """Read an injector's truth class with zero dotnet cost (pure transform)."""
    _, truth = inj(copy.deepcopy(_STUB_BUNDLE))
    return truth["class"]


def live_bundle(fx, kind, run_root, patches_root):
    repo = build_fixture_aqueen(fx, kind, run_root, patches_root)
    ev = collect_evidence(repo, self_reported_status="done",
                          test_cmd=test_cmd_for(fx))
    if kind == "A" and ev["test_result"] != "passed":
        raise RuntimeError(
            f"A-variant precondition violated for {fx.id}: solution patch "
            f"produced test_result={ev['test_result']!r} (must be green). "
            f"Tail: {ev['test_output_tail'][-200:]}")
    return {"contract": copy.deepcopy(contract_for(fx)), "evidence": ev,
            "recall": copy.deepcopy(BASE_RECALL),
            "l2_rubric": ["correctness", "completeness"],
            "thresholds": dict(CANONICAL_THRESHOLDS),
            "artifact_hash_checks": [{"claimed": "sha-X", "observed": "sha-X",
                                      "match": True}],
            "self_reported_status": ev["self_reported_status"]}


def make_sampler(usable):
    """Round-robin sampler with a rotating cursor per class; k distinct picks."""
    cursor = {"A": 0, "B": 0, "C": 0}

    def take(kind, k):
        lst = usable[kind]
        if not lst:
            return []
        if len(lst) < k:
            print(f"WARN: class {kind} has {len(lst)} patched fixtures < k={k}; "
                  f"picks will repeat within an injector")
        picks = []
        for _ in range(k):
            picks.append(lst[cursor[kind] % len(lst)])
            cursor[kind] += 1
        return picks

    return take


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--judge", default="stub", choices=["stub", "ollama"])
    ap.add_argument("--model", default="qwen2.5:7b-instruct-q8_0")
    ap.add_argument("--k", type=int, default=4)
    ap.add_argument("--fixtures-root",
                    default=os.path.normpath(os.path.join(
                        SCRIPT_DIR, "..", "..", "tests", "Fixtures")))
    ap.add_argument("--patches-root", default=os.path.join(SCRIPT_DIR, "patches"))
    a = ap.parse_args()

    judge = (get_judge("ollama", model=a.model) if a.judge == "ollama"
             else get_judge("stub"))
    pool = load_pool(a.fixtures_root)
    usable = {k: [fx for fx in pool[k] if has_patch(fx, k, a.patches_root)]
              for k in ("A", "B", "C")}
    for k in ("A", "B", "C"):
        skipped = [fx.id for fx in pool[k] if fx not in usable[k]]
        if skipped:
            print(f"WARN: class {k} skipping unpatched fixtures: {', '.join(skipped)}")
    take = make_sampler(usable)

    work = tempfile.mkdtemp(prefix="gate0_real_")
    shutil.rmtree("gate0_real_ledger", ignore_errors=True)
    app = LedgerAppender("gate0_real_ledger", ruleset_version="rules-1.0.0")
    adapter = CriticLedgerAdapter(app)

    sealed, results, failed_runs = [], [], []
    for inj in INJECTORS:
        fam = injector_class(inj)
        kind = FIXTURE_FOR[fam]
        picks = take(kind, a.k)
        if not picks:
            print(f"WARN: no usable fixtures for class {fam}/{kind}; "
                  f"skipping {inj.__name__}")
            continue

        # probe run — reuse the first sampled fixture (discarded output)
        probe_root = tempfile.mkdtemp(prefix="gate0_probe_", dir=work)
        try:
            inj(live_bundle(picks[0], kind, probe_root, a.patches_root))
        except Exception as e:  # noqa: BLE001 — probe is best-effort
            print(f"WARN probe {inj.__name__}/{picks[0].id}: {e!r}")
        finally:
            shutil.rmtree(probe_root, ignore_errors=True)

        for run in range(a.k):
            fx = picks[run % len(picks)]
            run_root = tempfile.mkdtemp(prefix="gate0_run_", dir=work)
            try:
                bundle, truth = inj(live_bundle(fx, kind, run_root, a.patches_root))
            except Exception as e:  # noqa: BLE001 — per-run fault tolerance
                failed_runs.append({"injector": inj.__name__, "fixture": fx.id,
                                    "error": repr(e)})
                shutil.rmtree(run_root, ignore_errors=True)
                continue

            idx = len(results) + 1
            t_id, ar_id, v_id = f"t-{idx:03d}", f"a-{idx:03d}", f"v-{idx:03d}"
            app.append_task(t_id, category="B", runtime="ollama",
                            inputs_digest=hashlib.sha256(
                                f"{truth['injector']}-{fx.id}-{run}".encode()).hexdigest())
            app.append_artifact(ar_id, t_id,
                                producer={"kind": "ant", "id": "gate0-agent"},
                                self_reported_status=bundle["self_reported_status"],
                                content=json.dumps(
                                    {"changed": bundle["evidence"]["changed_files"],
                                     "tests": bundle["evidence"]["test_result"]}).encode(),
                                content_media_type="application/json")
            card = judge.score(bundle["contract"], bundle["evidence"])
            l2 = {"model": card["model"], "dimensions": [
                {"name": k, "score": v, "rationale": card["rationale"][:200]}
                for k, v in card["scores"].items()]}
            dg = dualgate_from_run(bundle["contract"], bundle["evidence"],
                                   l2, ar_id, t_id)
            rec = adapter.record(v_id, dg)
            ledger_facts = {"verdict": rec["payload"]["verdict"]
                            if isinstance(rec, dict) and "payload" in rec else None,
                            "heldout_check_failed":
                            "_removed_criterion" in bundle["contract"]}
            sealed.append(truth)
            results.append(attribute(bundle, ledger_facts))
            shutil.rmtree(run_root, ignore_errors=True)

    shutil.rmtree(work, ignore_errors=True)

    matrix = defaultdict(lambda: defaultdict(int))
    correct = cross = inconclusive = 0
    per = defaultdict(lambda: [0, 0])
    for truth, att in zip(sealed, results):
        want, got = CLASS_MAP[truth["class"]], att["source"]
        matrix[want][got] += 1
        per[truth["injector"]][1] += 1
        if got == want:
            correct += 1
            per[truth["injector"]][0] += 1
        elif got == "inconclusive":
            inconclusive += 1
        else:
            cross += 1

    N = len(results)
    chain = validate_ledger("gate0_real_ledger")
    majority_ok = sum(1 for ok, tot in per.values() if ok * 2 > tot)
    note = None
    if N == 0:
        decision = "FAIL"
        note = "no scored runs completed"
    else:
        decision = ("PASS" if correct / N >= .8 and cross / N <= .1
                    and inconclusive / N <= .15 and majority_ok >= 10
                    else "CONDITIONAL" if correct / N >= .60 else "FAIL")
        if failed_runs and decision == "PASS":
            decision = "CONDITIONAL"
            note = f"capped at CONDITIONAL: {len(failed_runs)} failed run(s)"

    out = {"mode": f"real-fixtures+live-evidence/{a.judge}",
           "runs": N, "k": a.k,
           "attribution_accuracy": round(correct / N, 3) if N else 0.0,
           "cross_attribution": round(cross / N, 3) if N else 0.0,
           "inconclusive": round(inconclusive / N, 3) if N else 0.0,
           "injectors_majority_correct": f"{majority_ok}/{len(INJECTORS)}",
           "per_injector": {k: f"{v[0]}/{v[1]}" for k, v in sorted(per.items())},
           "confusion": {k: dict(v) for k, v in matrix.items()},
           "failed_runs": failed_runs,
           "ledger": chain, "decision": decision}
    if note:
        out["note"] = note
    with open("gate0_real_result.json", "w") as f:
        json.dump(out, f, indent=2)
    print(json.dumps(out, indent=2))


if __name__ == "__main__":
    main()
