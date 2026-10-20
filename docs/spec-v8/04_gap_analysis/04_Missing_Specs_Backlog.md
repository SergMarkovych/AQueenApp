# AQueen — Missing Specifications Backlog (v1.0, 2026-07-06)

Ordered list of documents still to write, each with acceptance criteria ("done when"). Order respects: decisions before specs, measurement before building, spine before organs. Items marked ⛔ are blocked by an open decision (see `03_Open_Decisions.md`).

---

## Tier 0 — before any new spec (decisions + measurement)

**0.1 — Identity Charter (1 page).** ⛔ D-01, D-02, D-04.
*Done when:* one page stating which AQueen, the business intent, and the recorded GATE-A/ADR-0012 outcome; committed to canon; supersedes contradictory framing in all three tracks.

**0.2 — Attribution dry-run protocol + result.** ⛔ D-07 (methodology choice only).
*Done when:* a written protocol (assembled from public attribution work where possible), 48 hours of execution using the Critic-Ledger adapter's real verification records, and a recorded PASS/FAIL: "the benchmark can/cannot attribute a false completion to {spec | memory | verification} source." A FAIL blocks the knowledge layer and all ACP ablations by standing rule.

**0.3 — Gold set expansion plan.**
*Done when:* powered gold set (n ≥ 50) with pre-registered κ target and disagreement-adjudication procedure; the n=7 set retired from any headline claim.

## Tier 1 — spine-completing specs

**1.1 — Intent → Contract Compiler spec.** (GAP-B01)
*Done when:* defines input forms, ambiguity-detection rules (reusing ADR-0010 ambiguous-goal fixtures as tests), refusal criteria, and the round-trip property (paraphrased intent compiles to a semantically identical contract). Every acceptance criterion emitted must be machine-checkable or flagged `prose_only` (closes GAP-F01 by construction).

**1.2 — Human Gate protocol spec.** (GAP-B02)
*Done when:* queue schema, decision semantics, timeout behavior (default: timeout = reject, never auto-accept), audit binding to `gate_decision_record`, and the SLA metric added to the metrics contract.

**1.3 — Termination / Progress Contract spec.** (GAP-B03)
*Done when:* ledger-observable definition of "no progress," guard-firing ownership, and interaction with Saga compensation; each rule tied to a ledger event type; tested on the C-category fixtures.

**1.4 — Boundary ADR (.NET ↔ Python).** ⛔ D-03, D-05. (GAP-A03, F02, F03)
*Done when:* who-owns-what table (contract instance / ledger of record / verifier), one event-envelope schema bridging both ledgers, and explicit supersession between ADR-0014 and Control-Plane ADR-002.

## Tier 2 — governance & security specs (gate ACP enablement)

**2.1 — Council Threat Model.** (GAP-D01, D03)
*Done when:* adversarial-evidence analysis (prompt injection into Class-S judges), Class-X sandbox escape analysis, mitigations specified (evidence quoting rules, injection canaries, {S,S,S}-never-auto-accept rule for gate-critical tasks with free agent prose), and at least 3 injection fixtures added to the benchmark's B category.

**2.2 — HMAC key management + tamper boundary note.** (GAP-D02)
*Done when:* key storage/rotation defined; explicit statement of what the chain proves under same-host compromise; external checkpoint anchoring (e.g., git remote) specified.

**2.3 — Local scorer bake-off protocol + result.** (GAP-E01, E05)
*Done when:* ≥3 local models evaluated *as scorers* against the gold set; heterogeneity feasibility recorded; constrained-decoding requirement (grammar-enforced JSON) confirmed per provider; degraded-panel policy confirmed.

**2.4 — Model Gateway v2 spec.** (GAP-B05, E03, E04)
*Done when:* unifies the 4-provider gateway with ACP §6's five requirements; adds model-artifact identity (file hash + quantization + sampling params in `judge_ref`); VRAM-aware sequential scheduling for local panels; liveness → ledger event.

## Tier 3 — knowledge layer (only after 0.2 passes)

**3.1 — Knowledge Layer formal spec + ADR** ("assemble engine, own schema and write-policy"). (GAP-B07)
*Done when:* two-store design specified (Canonical Vault + Durable Ledger source-of-truth), Evidence Memory port contract, suspect-by-default read semantics with provenance handles, verify-then-remember write ordering, engine-swap test, and measured latency/token budgets (closes GAP-E02) recorded as config.

**3.2 — Config Management note.** (cross-cutting)
*Done when:* one config schema (K per risk class, σ_max, thresholds, rubric versions), and the rule that config changes are ledger events routed like rule changes (Human Gate).

## Tier 4 — post-GATE A organs (spec only until gates pass)

**4.1 — Blackboard Handoff Protocol spec** (GAP-B04): claim protocol, at-most-one-winner, write format; conflict test.
**4.2 — Evolution Analyzer spec** (GAP-B06): inputs (verification + gate records), outputs (only `rule_change_proposal`), cadence, quality bar.
**4.3 — Queen Intent Charter spec** (GAP-B09).
**4.4 — King Deliberation Council** — already specified in ACP Placement B; implementation plan only.
**4.5 — Identity Layer spec** (GAP-B08): agent identity records, capability manifest, lineage; prerequisite for any multi-agent claim semantics.
**4.6 — Process Layer spec** (GAP-B08): full lifecycle, stage transitions, claim/outcome events — largely an assembly of 1.1–1.3 + 4.1.

## Tier 5 — operations & hygiene

**5.1 — Local-first Ops Runbook:** ledger backup, CAS compaction/growth policy, checkpoint verification schedule, crash-mid-append recovery drill.
**5.2 — Retention/crypto-erasure design note** (GAP-D04): per-payload keys; delete-key = delete-payload; chain integrity preserved. ⛔ scope depends on D-04.
**5.3 — Observability spec for the Python spine** (event → OTel gen_ai.* mapping), plus rubric-inflation metric (GAP-D05) and clock rule (GAP-F05: sequence authoritative, wall time advisory).
**5.4 — Benchmark upgrade:** environment-state ground truth for B-category fixtures (GAP-C05); pass^k regression attribution pass over existing runs (GAP-C03); pre-registered ACP ablation comparators (GAP-C04).
