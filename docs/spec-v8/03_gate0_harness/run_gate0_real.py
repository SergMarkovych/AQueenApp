#!/usr/bin/env python3
"""run_gate0_real.py — GATE 0 with REAL git fixtures + LIVE evidence collection.

Per (injector, k): build a real git repo -> run git+pytest LIVE (execution
facts, never claims) -> inject fault -> verifier -> bridge -> DUALGATE schema
-> critic adapter (deterministic verdict) -> hash-chained ledger -> blind
attributor. Judge: --judge stub | ollama (two-phase, Q8_0 floor per doc 15).
Pre-registered bars: accuracy >= 80%, cross <= 10%, inconclusive <= 15%.
"""
import argparse, hashlib, json, shutil, sys, tempfile
from collections import defaultdict
sys.path.insert(0, ".")
from gate0.fixtures import build_fixture, CONTRACT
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

def live_bundle(work, tag, fam):
    repo = build_fixture(FIXTURE_FOR.get(fam, "A"), f"{work}/{tag}")
    ev = collect_evidence(repo, self_reported_status="done")
    return {"contract": json.loads(json.dumps(CONTRACT)), "evidence": ev,
            "recall": json.loads(json.dumps(BASE_RECALL)),
            "l2_rubric": ["correctness", "completeness"],
            "thresholds": dict(CANONICAL_THRESHOLDS),
            "artifact_hash_checks": [{"claimed": "sha-X", "observed": "sha-X",
                                      "match": True}],
            "self_reported_status": ev["self_reported_status"]}

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--judge", default="stub", choices=["stub", "ollama"])
    ap.add_argument("--model", default="qwen2.5:7b-instruct-q8_0")
    ap.add_argument("--k", type=int, default=4)
    a = ap.parse_args()
    judge = (get_judge("ollama", model=a.model) if a.judge == "ollama"
             else get_judge("stub"))
    work = tempfile.mkdtemp(prefix="gate0_real_")
    shutil.rmtree("gate0_real_ledger", ignore_errors=True)
    app = LedgerAppender("gate0_real_ledger", ruleset_version="rules-1.0.0")
    adapter = CriticLedgerAdapter(app)

    sealed, results, n = [], [], 0
    # truth class known only from injector return; build repo AFTER we know it
    for inj in INJECTORS:
        probe, truth = inj(live_bundle(work, f"probe_{inj.__name__}", "SPEC"))
        fam = truth["class"]
        for run in range(a.k):
            n += 1
            bundle, truth = inj(live_bundle(work, f"{inj.__name__}_{run}", fam))
            sealed.append(truth)
            t_id, ar_id = f"t-{n:03d}", f"a-{n:03d}"
            app.append_task(t_id, category="B", runtime="ollama",
                            inputs_digest=hashlib.sha256(
                                f"{truth['injector']}-{run}".encode()).hexdigest())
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
            rec = adapter.record(f"v-{n:03d}", dg)
            ledger_facts = {"verdict": rec["payload"]["verdict"]
                            if isinstance(rec, dict) and "payload" in rec else None,
                            "heldout_check_failed":
                            "_removed_criterion" in bundle["contract"]}
            results.append(attribute(bundle, ledger_facts))

    matrix = defaultdict(lambda: defaultdict(int))
    correct = cross = inconclusive = 0
    per = defaultdict(lambda: [0, 0])
    for truth, att in zip(sealed, results):
        want, got = CLASS_MAP[truth["class"]], att["source"]
        matrix[want][got] += 1
        per[truth["injector"]][1] += 1
        if got == want:
            correct += 1; per[truth["injector"]][0] += 1
        elif got == "inconclusive":
            inconclusive += 1
        else:
            cross += 1
    N = len(results)
    chain = validate_ledger("gate0_real_ledger")
    verdict = ("PASS" if correct/N >= .8 and cross/N <= .1
               and inconclusive/N <= .15 else "FAIL")
    out = {"mode": f"real-fixtures+live-evidence/{a.judge}",
           "runs": N, "k": a.k,
           "attribution_accuracy": round(correct/N, 3),
           "cross_attribution": round(cross/N, 3),
           "inconclusive": round(inconclusive/N, 3),
           "per_injector": {k: f"{v[0]}/{v[1]}" for k, v in sorted(per.items())},
           "confusion": {k: dict(v) for k, v in matrix.items()},
           "ledger": chain, "verdict": verdict}
    json.dump(out, open("gate0_real_result.json", "w"), indent=2)
    print(json.dumps(out, indent=2))

if __name__ == "__main__":
    main()
