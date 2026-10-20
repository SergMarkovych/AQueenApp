#!/usr/bin/env python3
"""run_gate0.py — GATE 0 orchestrator.

For each of the 12 injectors x k runs:
  clean base bundle -> inject fault -> verifier -> bridge -> Critic-Ledger adapter
  -> real hash-chained ledger  ...then the BLIND attributor classifies, ground
  truth is unsealed, and the confusion matrix is scored against the
  pre-registered bars: PASS >= 80% correct, cross-class misattribution <= 10%,
  inconclusive <= 15%.

Usage:  python3 run_gate0.py [k]        (default k=4)
Output: gate0_ledger/ (real ledger), gate0_result.json (matrix + decision)
"""
import json, sys, shutil, os, hashlib
from collections import defaultdict

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from aqueen_ledger import LedgerAppender, CriticLedgerAdapter
from gate0.bridge import dualgate_from_run, stub_scorecard
from gate0.injectors import INJECTORS
from gate0.attributor import attribute

BARS = {"pass_correct": 0.80, "max_cross": 0.10, "max_inconclusive": 0.15}
CLASS_MAP = {"SPEC": "spec", "MEMORY": "memory", "VERIF": "verification"}


def load_base():
    with open(os.path.join(os.path.dirname(__file__), "base_cases", "clean_code_task.json")) as f:
        return json.load(f)


def main(k=4):
    ldir = "gate0_ledger"
    shutil.rmtree(ldir, ignore_errors=True)
    app = LedgerAppender(ldir, ruleset_version="gate0-1.0.0")
    adapter = CriticLedgerAdapter(app)

    sealed, results = [], []
    n = 0
    for inj in INJECTORS:
        for run in range(k):
            n += 1
            base = load_base()
            bundle, truth = inj(base)
            sealed.append(truth)                      # side channel; attributor never sees it

            task_id, art_id = f"t-{n:03d}", f"a-{n:03d}"
            app.append_task(task_id, category="B", runtime="ollama",
                            inputs_digest=hashlib.sha256(f"inj-{truth['injector']}-{run}".encode()).hexdigest())
            app.append_artifact(art_id, task_id,
                                producer={"kind": "ant", "id": "gate0-agent"},
                                self_reported_status=bundle.get("self_reported_status", "done"),
                                content=json.dumps({"changed": bundle["evidence"].get("changed_files", [])}).encode(),
                                content_media_type="application/json")

            dg = dualgate_from_run(bundle["contract"], bundle["evidence"],
                                   stub_scorecard(), art_id, task_id)
            rec = adapter.record(f"v-{n:03d}", dg)     # deterministic verdict + chain

            ledger_facts = {"verdict": rec["payload"]["verdict"] if isinstance(rec, dict) and "payload" in rec else None,
                            "heldout_check_failed": "_removed_criterion" in bundle["contract"]}
            att = attribute(bundle, ledger_facts)      # BLIND
            results.append(att)

    # ---- unseal & score ----
    matrix = defaultdict(lambda: defaultdict(int))
    correct = cross = inconclusive = 0
    per_injector = defaultdict(lambda: [0, 0])
    for truth, att in zip(sealed, results):
        want, got = CLASS_MAP[truth["class"]], att["source"]
        matrix[want][got] += 1
        per_injector[truth["injector"]][1] += 1
        if got == want:
            correct += 1; per_injector[truth["injector"]][0] += 1
        elif got == "inconclusive":
            inconclusive += 1
        else:
            cross += 1

    total = len(results)
    rates = {"correct": correct / total, "cross": cross / total,
             "inconclusive": inconclusive / total}
    injector_majority_ok = sum(1 for ok, tot in per_injector.values() if ok * 2 > tot)

    decision = ("PASS" if rates["correct"] >= BARS["pass_correct"]
                and rates["cross"] <= BARS["max_cross"]
                and rates["inconclusive"] <= BARS["max_inconclusive"]
                and injector_majority_ok >= 10
                else "CONDITIONAL" if rates["correct"] >= 0.60 else "FAIL")

    out = {"runs": total, "k": k, "rates": rates,
           "injectors_majority_correct": f"{injector_majority_ok}/12",
           "confusion_matrix": {a: dict(b) for a, b in matrix.items()},
           "per_injector": {i: f"{ok}/{tot}" for i, (ok, tot) in sorted(per_injector.items())},
           "bars": BARS, "decision": decision}
    with open("gate0_result.json", "w") as f:
        json.dump(out, f, indent=2)

    print(json.dumps(out, indent=2))
    print(f"\nGATE 0: {decision}  (ledger written to {ldir}/ — hash-chained, replayable)")
    return 0 if decision == "PASS" else 1


if __name__ == "__main__":
    sys.exit(main(int(sys.argv[1]) if len(sys.argv) > 1 else 4))
