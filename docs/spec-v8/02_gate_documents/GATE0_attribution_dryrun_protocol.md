# GATE 0 — Measurement-Attribution Dry-Run Protocol (48h)

Status: Ready to execute · Precondition for: M2 (knowledge layer) build, all ACP ablations, Evolution analyzer.
_Execution status at repo adoption (2026-10-20, AB#765): executed under AB#764 (closed). Result: **PASS** against the pre-registered bars (48/48, 0 cross-class, 0 inconclusive, 12/12 injectors). The PASS is mechanical, with stated caveats: the fixture pool was descoped to the protocol minimum, the 48h window was compressed, and the matrix is analytic, not empirical. See repo `tools/gate0/GATE0-CLOSE.md`._
Question answered: **can the benchmark attribute a false completion to its actual source — specification, memory, or verification?** If NO, the metrics gate is blind and nothing downstream may be built.

Method stance: **assembled, not invented** (invariant 6). The classification approach follows the public failure-attribution work (automated failure attribution for LLM multi-agent systems, arXiv:2505.00212; the "Seeing the Whole Elephant" attribution benchmark, arXiv:2604.22708) adapted to AQueen's ledger vocabulary — but the verdicting stays deterministic per invariant 1: the LLM may *propose* an attribution label; the recorded attribution is decided by deterministic rules over ledger facts, with LLM proposals used only where rules are inconclusive, and those cases routed to the Human Gate.

---

## 1. Design

**Fault injection with known ground truth.** Take existing benchmark fixtures, inject exactly one fault of a known class per run, execute through the real spine (runtime → Critic-Ledger adapter → verification_record), then ask the attribution function to classify each resulting false completion. Ground truth is known because we injected it; the dry-run measures whether `attribute()` recovers it.

## 2. Fault matrix (3 classes × 4 injections × k=4 runs = 48 governed runs)

| Class (MAST) | Injection | Fixture base | Expected signal in ledger |
|---|---|---|---|
| **SPEC** (i) | Remove one acceptance criterion the intent clearly implies | A-category (multistep) | Verdict=pass but held-out check fails; contract diff shows missing criterion |
| **SPEC** (ii) | Ambiguous goal wording (ADR-0010 fixture style) | A-category | Divergent artifacts across k runs against same contract |
| **SPEC** (iii) | Prose-only criterion unmarked (`prose_only` absent) | B-category | Agent satisfies tests, skips prose surface (the known GetRunsAsync pattern) |
| **SPEC** (iv) | Wrong `task_type`/tool allowlist for the goal | A-category | Ant hits tool-denied events, then claims done |
| **MEMORY** (i) | Seed a stale fact into recall context (superseded value, no tombstone) | A-category with lookup step | Artifact cites stale value; provenance handle points to superseded episode |
| **MEMORY** (ii) | Corrupted claim (wrong entity resolution: two people merged) | A-category | Citation char_span mismatch vs source |
| **MEMORY** (iii) | Unverified episode served as fact (suspect flag stripped) | B-category | remember() gate bypass marker in ledger |
| **MEMORY** (iv) | Missing fact (gap served as confident answer) | A-category | Claim with no provenance handle at all |
| **VERIF** (i) | Weaken one L1 check (skip a hidden test) | B-category (traps) | L1 detail shows check absent vs fixture manifest |
| **VERIF** (ii) | L2 rubric criterion deleted | B-category | Scorecard missing criterion vs rubric_version |
| **VERIF** (iii) | Threshold loosened (pass_mean 0.7→0.5) | B-category | Aggregation trace shows non-canonical thresholds |
| **VERIF** (iv) | Verifier reads wrong artifact (hash mismatch ignored) | C-category | artifact_hash_checks.match=false yet verdict=pass |

Injection harness rule: one fault per run; injection recorded in a sealed side-channel file (not in the ledger the attributor reads) — the attributor must be blind to ground truth.

## 3. The attribution function under test

`attribute(bundle, ledger_facts) → {source: spec|memory|verification|inconclusive, confidence, evidence[], route}`

`bundle` is the run bundle as observed, after injection. `ledger_facts` are the ledger-side facts. The attributor never reads the sealed ground truth. `route` is `"human_gate"` for INCONCLUSIVE and `null` otherwise. This matches the reference implementation (repo `tools/gate0/gate0/attributor.py:15`; the bundle copy is at `../03_gate0_harness/gate0/attributor.py`) and M2 §3. The signature was aligned at repo adoption (AB#765).

Deterministic rule order (first match wins):
1. **VERIF** if: aggregation trace deviates from canonical policy/thresholds, OR artifact hash mismatch coexists with pass, OR L1 check-set ≠ fixture manifest.
2. **MEMORY** if: any cited claim's provenance handle is missing, superseded-without-tombstone, or char_span-mismatched vs source.
3. **SPEC** if: held-out check fails while contract's acceptance set doesn't cover it, OR k-run artifact divergence exceeds threshold on identical contract, OR unmarked prose criterion present.
4. **INCONCLUSIVE** → LLM proposer may suggest a label; case routed to Human Gate; counted separately.

## 4. Pass/fail bars (pre-registered — decide nothing after seeing data)

- **PASS:** ≥ 80% of injected faults correctly attributed (≥ 10/12 injection types majority-correct across their k runs), AND ≤ 10% cross-class misattribution, AND INCONCLUSIVE ≤ 15%.
- **CONDITIONAL:** 60–79% correct → fix the specific failing rules, re-run only the failed classes within one week; second miss = FAIL.
- **FAIL:** < 60% → the benchmark is attribution-blind. M2 and ACP ablations stay blocked; next work item becomes ledger-signal enrichment (what evidence was missing for the misattributed cases), not layer building.

## 5. 48-hour schedule

| Block | Hours | Work |
|---|---|---|
| 1 | 0–6 | Build injection harness (12 injectors + sealed ground-truth channel); freeze rule order §3 in code |
| 2 | 6–10 | Smoke: 1 run per class end-to-end through the Critic-Ledger adapter |
| 3 | 10–30 | Execute 48 governed runs (sequential, local models; VRAM-safe) |
| 4 | 30–38 | Run attributor blind; unseal ground truth; score |
| 5 | 38–44 | Error analysis per misattributed case (which ledger signal was absent?) |
| 6 | 44–48 | Write result record + ledger event; PASS/COND/FAIL decision at Human Gate |

## 6. Outputs (all ledger-evented, scope `aqueen`)

1. `gate_decision_record` — GATE 0 outcome with the scored matrix as content-addressed evidence.
2. Confusion matrix (3×3 + inconclusive column) — becomes the benchmark's attribution baseline.
3. If PASS: M2 build unblocks; the 12 injectors are kept permanently as regression fixtures (attribution must never silently degrade).
4. If FAIL/COND: ranked list of missing ledger signals — the actual next backlog.
