# AQueen — System Coverage Map (v1.0, 2026-07-06)

Single canonical map of everything that exists, everything specified, and everything missing, across the whole AQueen system. Companion documents: `02_Gap_Register.md` (gaps and unknowns in detail), `03_Open_Decisions.md` (decisions only the owner can make), `04_Missing_Specs_Backlog.md` (ordered list of documents still to write).

Status vocabulary used throughout:

- **LOCKED** — built, packaged, invariants frozen
- **BUILT** — running code exists (may not be locked)
- **SPEC** — full written specification, no implementation
- **DECIDED** — architecture decision made, formal spec not yet written
- **STUB** — placeholder only (one-line file or empty section)
- **MISSING** — no artifact at all

---

## 0. The three AQueens (identity context)

The corpus contains three distinct product visions sharing one thesis (kill the confident wrong "done") and one metric (false-completion rate):

| Vision | What | Realization |
|---|---|---|
| **A — Control Plane** | Runtime-agnostic governance control plane wrapping model/agent/tool execution in a verified loop | PARTIALLY SHIPPED (.NET repo, ~9,100 LOC engine + 3-language eval apparatus, 637 real runs) |
| **B — Talent-Intelligence SaaS** | B2B vertical on a governed KB service; proprietary cited person-graph | UNBUILT (specced to locked-decision level: wedge decided 2026-06-07, $200/seat pricing, 20+ ADRs) |
| **C — Knowledge/Memory Layer** | Event-sourced memory/evidence substrate (owned vault + borrowed engine) | UNBUILT (architecture DECIDED, deliberately gated behind the spine) |

Which vision is authoritative is **the single largest open item** (see `03_Open_Decisions.md` D-01). This map covers all three but is organized around Vision A's MASTER v6 layers, since A is the spine both B and C depend on.

---

## 1. Coverage by MASTER v6 layer

### L1 — Identity layer

| Component | Status | Notes |
|---|---|---|
| Layer spec (`identity_layer`) | **STUB** | One-line placeholder. What an Ant *is* — persistence, capabilities, lineage — never specified. |
| Agent roles canon (Queen/King/Critic/Healer/Ants) | SPEC (vocabulary) | Explicitly "vocabulary, not architecture"; King folded into Planner at v1 (ADR-0004). |
| Capability manifest / agent identity records | **MISSING** | No schema for what an agent is allowed to be. `allowed_executors` in the Task Contract is the only touchpoint. |
| Human Gate (the governance identity) | INVOKED, **MISSING as spec** | Load-bearing invariant everywhere (rule changes, escalations, uncertain verdicts) but no protocol spec: queue schema, SLA, UI/API, decision semantics. `gate_decision_record` exists in the ledger spec — the gate itself does not. |

### L2 — Process layer

| Component | Status | Notes |
|---|---|---|
| Layer spec (`process_layer`) | **STUB** | One-line placeholder. |
| Task Contract | **LOCKED** | JSON Schema 2020-12, validator, 3 worked examples (multistep-research / false-completion-trap / saga-rollback), 8-state lifecycle with no direct `in_progress→completed` edge. Canonical in `AQueen_package`. |
| Intent → Contract compiler (plan step 9) | **MISSING** | How free intent becomes a valid contract (incl. ambiguity detection) is unspecified. This is the front door of the whole system and maps to the largest MAST category (specification ~42%). |
| Termination / progress contract (steps 15–17) | PARTIAL | done-predicate & progress_guard fields exist in the Task Contract; standalone spec (no-progress detector semantics, false-completion guard placement) not written. |
| ACP — Council Protocol v0.2 + ADR-011 | **SPEC** | Class-S/Class-X member classes, deterministic aggregation, {S,S,X} default, X-veto precedence. Not implemented; gated on measurement (§7 of the spec). |
| King Deliberation Council (ACP Placement B) | SPEC (deferred) | Post-GATE A by design. |
| Queen Intent Charter (step 28) | **MISSING** | |
| Blackboard handoff protocol (steps 23–25) | **MISSING** | Claim protocol / at-most-one-winner semantics unspecified. Research finding: blackboard beats master-slave 13–57%, so this organ is expected to earn its keep — but has no spec. |

### L3 — Execution layer

| Component | Status | Notes |
|---|---|---|
| Runtime Adaptive Execution Layer | **BUILT** (.NET) | Sealed immutable `ExecutionContract`; `observe→decide→act→verify` loop in `IdeAnt`; budgets enforced; replan = new contract with `parentContractId`. |
| Execution Ledger (runtime) | **BUILT** | Append-only `ledger.jsonl` per run; auditability a binary 100% gate. |
| Action Sandbox | **BUILT** | At the Ant boundary. |
| Model Gateway | **BUILT (v1) / SPEC (ACP requirements)** | 4 providers (Anthropic SDK, Ollama, llama.cpp, Claude-CLI). ACP §6 adds 5 unbuilt requirements: dispatch with sequential degradation, per-member liveness (missing = ledger event), heterogeneity report, judge isolation, Class-X sandbox provisioning. |
| BrowserAnt | **STUB** | Throws NotImplementedException. |
| Durable execution substrate | **BUILT, contested** | Hand-rolled substrate ratified by ADR-0014 — but the Control Plane spec's ADR-002 says adopt Temporal/LangGraph/DBOS and "CI fails if hand-rolled replay reappears." Direct unreconciled contradiction (see D-05). |

### L4 — Outcome layer

| Component | Status | Notes |
|---|---|---|
| Dual-Gate Acceptance Protocol (Critic) | **LOCKED** | L1 deterministic gate + L2 LLM judge, strict schemas, reference Python implementation. Deterministic floor clamps the LLM verdict — most defended property in the corpus. |
| Critic → Ledger Adapter | **BUILT** | Enforces no-LLM-verdict at the schema boundary (no `verdict` field accepted); L1 hard-fail veto; `false_completion_flag` computed by the appender from self-report vs verdict. Unblocks the analyzer and the attribution dry-run. |
| L2 Judge Panel (ACP Placement A) | SPEC | K∈{1,3,5}, median + spread, escalate on spread > σ_max. Not implemented. |
| 50-task private benchmark | **BUILT** | Fixtures A01–A30 / B01–B10 / C01–C10, manifest taxonomy, per-fixture deterministic verifiers, Wilson CIs, Cohen's kappa, pseudoreplication guard. |
| Gold set for verifier validation | **BUILT, UNDERPOWERED** | 7 hand-authored cases; the code itself reports it as statistically underpowered. κ ≥ 0.8 target cannot be honestly claimed on n=7. _Adoption status (2026-10-20, AB#765): POWERED, with 631 distinct mined cases (AB#579/AB#698). κ ≥ 0.8 is still not met (κ = 0.087 / −0.007 at n=631; AB#698 open)._ |
| GATE-A empirical result | **RECORDED** | Governance spine does **not** lift pass^k (−4.6pp) but **eliminates false-completion (0% vs 10.2%)**. Metrics contract reframed honesty-primary. The W27 gate deadline (2026-07-02) has passed with no recorded outcome (D-02). |

### L5 — Evolution layer

| Component | Status | Notes |
|---|---|---|
| Evolution/Persistence Ledger | **LOCKED** | Six event types, JSONL append-only, HMAC-SHA256 hash chain, content-addressed store, deterministic metrics, signed Merkle checkpoints. |
| Evolution analyzer (7.5) | **MISSING** (unblocked) | By invariant, could not exist before a real Critic populated verification records; the adapter now exists. The analyzer itself (what it computes, how proposals are generated, Human Gate routing) has no spec. |
| Rule-change proposal path | SPEC (schema only) | `rule_change_proposal` event exists; the process around it (proposal review, rollback) does not. |
| Correction log (step 40) | TEMPLATE | Living template exists; discipline is manual. |

### Cross-cutting — Knowledge/Memory (Vision C)

| Component | Status | Notes |
|---|---|---|
| Two-store event-sourced design | **DECIDED** | Canonical Vault (markdown + git + local semantic index) + Durable Ledger as source of truth; CQRS read-models; Evidence Memory port; suspect-by-default reads; verify-then-remember. |
| Formal spec + ADR | **MISSING** | Identified as the next artifact. |
| 48-hour attribution dry-run | **MANDATORY, NOT RUN** | Precondition to building anything: prove the benchmark can attribute a false-completion to a memory error. Now made runnable by the Critic-Ledger adapter. External update: public failure-attribution benchmarks now exist (arXiv 2505.00212; arXiv 2604.22708 "Seeing the Whole Elephant") — assemble the methodology instead of inventing it. |
| Engine selection (Graphiti/Mem0/Letta/…) | SURVEYED | Decision deferred behind attribution dry-run; assemble-over-build stands. |

### Cross-cutting — Security

| Component | Status | Notes |
|---|---|---|
| Runtime security (v1) | SPEC + BUILT | Model Gateway surface, secret broker, audit log, retry policy, sandbox enforcement (03-runtime-security). |
| Council threat model | **MISSING** | Prompt injection into judges via the evidence bundle (judges read agent-produced text); Class-X sandbox escape; rubric gaming. Nothing in the corpus addresses adversarial content *inside* evidence. |
| HMAC key management | **MISSING** | Hash chain is declared "a security measure, not hygiene," but key storage, rotation, and compromise recovery are unspecified. |
| Retention / redaction / PII | **MISSING** | Append-only + content-addressed collides with any deletion requirement (acute if Vision B's compliance surface — EU AI Act, NYC LL144 — is ever in scope). No crypto-erasure design. |

### Cross-cutting — Operations

| Component | Status | Notes |
|---|---|---|
| Local-first ops story | **MISSING** | Ledger backup, CAS disk growth/compaction, checkpoint verification schedule, crash-mid-append recovery drill. |
| Concurrency model | IMPLICIT | Shipped runtime is a single-reader queue (one run at a time). Multi-run / multi-worker ledger semantics unspecified. |
| Config management | **MISSING** | K per risk class, σ_max, aggregation thresholds, rubric versions — no config schema, no config-change-as-ledger-event rule. |
| Observability for the new spine | PARTIAL | Shipped code has OTel-aligned metrics contract; the Python-side spine components (ledger, ACP) name events but have no observability spec. |

---

## 2. The verifiable-work spine — build-order status

Refined build order (all three analytical lenses converged on this sequencing):

| # | Spine component | Status |
|---|---|---|
| 1 | Task Contract | **LOCKED** |
| 2 | Durable Ledger | **LOCKED** (Evolution Ledger package) — but see D-05 on the runtime substrate |
| 3 | Termination / progress contract | PARTIAL (fields exist; spec missing) |
| 4 | Dual-Gate Critic | **LOCKED** + adapter BUILT; panel upgrade SPEC |
| 5 | Blackboard handoff protocol | **MISSING** |
| 6 | Model Gateway (ACP-ready) | BUILT v1; ACP requirements unimplemented |

Hard gates: **GATE A** (50-task benchmark) before Queen/King/colony organs; **GATE B** per-organ. Pheromones and Healer remain correctly deferred (Healer is a 25-line stub by design, not neglect).

---

## 3. Standing invariants (frozen; restated for completeness)

1. **No-LLM-verdict** — LLMs score and generate; verdicts are deterministic aggregations over structured scorecards. Enforced at schema boundary (no `verdict` field accepted from callers).
2. **L1 / Class-X hard-fail veto** — a deterministic reproduction/test failure overrides any LLM scorecard, unconditionally.
3. **False-completion is computed, never asserted** — derived by the appender from `self_reported_status` vs aggregated verdict.
4. **Rule changes via Human Gate only** — councils and analyzers propose; humans decide.
5. **Evolution analyzer cannot precede a real Critic** — no learning from hand-fed verdicts.
6. **Assemble-over-build** — own the schema and write policy; borrow engines.
7. **Organs only when measurement justifies them** — beat baseline or be cut.
8. **HMAC hash chain is security, not hygiene.**
9. **Evidence-or-it-didn't-happen** — every verdict carries content-addressed evidence.
10. **No self-review** — schema-forbidden in all council stages.

---

## 4. External validation snapshot (2026-07)

- MAST (NeurIPS 2025, κ=0.88, 1,600+ traces) remains the standard failure taxonomy; ratios stable (~42/37/21).
- "False success" is now a named, measured phenomenon in the literature: 44–76% of failures in single-control benchmarks, ~3% where an independent verifier can check environment state. This is direct external support for (a) false-completion-rate as headline metric and (b) Class-X re-execution / independent state verification as the highest-leverage mechanism.
- Public failure-attribution datasets/benchmarks now exist — the attribution dry-run should assemble, not invent.
- Reasoning models offer no protection against false success (highest observed rate was a reasoning model) — do not expect a better local model to substitute for the verifier spine.
