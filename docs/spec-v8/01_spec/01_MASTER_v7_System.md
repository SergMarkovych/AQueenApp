# AQueen — MASTER v8.0 Unified Specification (System Level)

Status: Canonical · Date: 2026-07-10 · Supersedes: MASTER v6 and all three parallel tracks (Control-Plane spec v1.0, KB Starter Kit framing, knowledge-layer analysis framing)

---

## 0. Identity Charter (resolves D-01)

**AQueen is ONE system composed of THREE modules.** The earlier corpus described them as three competing "visions"; that framing is retired. The correct framing:

| Module | Name | Role | Status |
|---|---|---|---|
| **M1** | **Governance Engine** | The control plane: Task Contract → governed execution → deterministic verification → hash-chained ledger. Domain-agnostic. | PARTIALLY BUILT (.NET runtime + Python verifier spine) |
| **M2** | **Knowledge Layer** | Shared memory/evidence substrate: canonical vault + durable ledger, verify-then-remember, suspect-by-default reads. Serves M1 and M3. | DECIDED, not built (gated on attribution dry-run) |
| **M3** | **Talent Intelligence Application** | First domain consumer: cited person-graph, "find me a person, with evidence." Sits ON TOP of M1+M2. | SPECCED, not built |

**Dependency rule:** M3 depends on M1 and M2. M2 depends on M1's ledger. M1 depends on nothing. Build order is therefore M1 → M2 → M3, enforced by gates (§4).

**Shared thesis across all modules:** kill the confident wrong "done." M1 calls it false-completion; M2 calls it serving a stale fact as truth; M3 calls it fabrication. One metric governs all three: **false-completion rate** (primary), pass^k at k=4 (guardrail, −5pp non-regression).

**Polyglot rule:** .NET owns execution facts (the runtime, the sealed contract, the runtime ledger). Python owns judgment and evolution (verifier reference implementation, evolution ledger, KB/cognitive layer). One event-envelope schema bridges them (§3.3).

---

## 1. The five layers (MASTER v6 structure, retained)

Every module is described against the same five layers:

1. **Identity** — what agents/actors are; governance authority; the Human Gate.
2. **Process** — intent → Task Contract → plan → deliberation (councils).
3. **Execution** — sealed contracts, bounded loops, sandbox, gateway, runtime ledger.
4. **Outcome** — Dual-Gate verification, panels, benchmark, metrics.
5. **Evolution** — durable evolution ledger, analyzer, rule-change proposals.

M2 (knowledge) is a **cross-cutting substrate**, not a sixth layer.

---

## 2. Frozen system invariants (apply to ALL modules)

1. **No-LLM-verdict.** LLMs score and generate; verdicts are pure functions of deterministic code over structured scorecards. Schemas reject any caller-supplied `verdict` field (`additionalProperties: false`, JSON Schema draft 2020-12 everywhere).
2. **Hard-fail veto.** Any deterministic L1 failure or Class-X failed reproduction → verdict `fail`, regardless of LLM scores.
3. **False completion is computed, never asserted.** flag = (self_reported_status = done) AND (verdict = fail), computed by the ledger appender.
4. **Human Gate decides rule changes.** Councils/analyzers only propose. Escalations never auto-accept. Timeout = reject.
5. **Evolution analyzer requires a real Critic.** Never learn from hand-fed verdicts.
6. **Assemble over build.** Borrow engines (durable execution, memory engines, attribution methodology); own the schema and write-policy.
7. **Organs only when measurement justifies.** Every component beats its baseline on the private benchmark or is cut. GATE A before coordination organs; GATE B per organ; pheromones/Healer last.
8. **Evidence or it didn't happen.** Every verdict carries content-addressed evidence; ledgers are HMAC-SHA256 hash-chained with signed Merkle checkpoints. Chain integrity is a security measure.
9. **No self-review.** Schema-forbidden in all council stages; aggregators discard self-referential scores.
10. **Persistence is an explicit write action**, never a property of session memory.
11. **In M3: no claim without a citation.** Verbatim quote + char_span + date + basis label; unknowns go to `gaps`, never inferred.

---

## 3. Module boundaries and interfaces

### 3.1 M1 → M2 interface: the Evidence Memory port

M2 exposes a port to M1 with exactly four operations:
- `remember(evidence_ref, claims[], provenance)` — write, gated: only verified artifacts (verdict=pass) may be written as facts; unverified content may be stored only as `suspect` episodes.
- `recall(query, as_of?) → {claims[], provenance_handles[]}` — reads are **suspect-by-default**: every returned claim carries a provenance handle the caller can verify against the ledger.
- `invalidate(claim_id, reason)` — tombstone, never delete (append-only).
- `attribute(failure_ref) → {source: spec|memory|verification}` — the attribution hook the benchmark uses.

### 3.2 M2 → M3 interface: the KB service

M3 consumes M2 through the KB service interface (HTTP/MCP): capture → extract (citation-first) → store (via `remember`) → query ("who do I know who…") → answer with ranked, cited results or **abstain**. v1 is read-mostly: no autonomous external actions.

### 3.3 The bridge envelope (resolves D-03)

One event envelope crosses the .NET/Python seam:

```json
{
  "event_id": "uuid",
  "seq": "monotonic int (authoritative order)",
  "ts": "iso8601 (advisory only)",
  "kind": "task_record | artifact_record | verification_record | gate_decision_record | rule_snapshot_ref | rule_change_proposal | council.*",
  "scope": "string (project/area/tenant id; required; see M2 §8)",
  "producer": "runtime | verifier | council | analyzer | kb",
  "payload_ref": "sha256 (content-addressed)",
  "chain": "hmac-sha256(prev)"
}
```

Ownership: **.NET runtime produces execution facts** (task/artifact records, runtime ledger lines). **Python produces judgments** (verification records, council events, gate decisions, proposals). The Evolution Ledger (Python package, LOCKED) is the ledger of record for evolution; the runtime ledger remains the ledger of record for execution steps. The canonical Task Contract instance is owned by the runtime once sealed; the compiler that produces it (§M1) may live on either side.

---

## 4. Gates (build order enforcement)

| Gate | Question | Blocks |
|---|---|---|
| **GATE 0** | Attribution dry-run passed? (benchmark can attribute a false completion to spec/memory/verification source, 48h protocol, assembled from public attribution benchmarks) | M2 build; all ACP ablations |
| **GATE A** | Spine beats single-agent baseline on the 50-task benchmark (false-completion primary, pass^k ≥ −5pp)? Recorded result: false-completion 0% vs 10.2%; pass^k −4.6pp → **honesty-primary framing is canon**. The spent W27 deadline must be recorded as a ledger event. | Coordination organs (Queen charter, King council, blackboard multi-worker) |
| **GATE B** | Each organ individually beats prior baseline? | That organ staying in the tree |
| **GATE C (ACP)** | Panel beats single judge AND council threat model exists AND local scorer bake-off done? | Council default-on |
| **GATE T (M3)** | Buyer-validation experiment pass-bars met AND compliance gate (EU AI Act / NYC LL144) cleared? | Talent app go-live |

---

## 5. Metrics contract (system-wide)

- **Primary:** false-completion rate over the private 50-task benchmark (A01–A30 multistep, B01–B10 false-completion traps, C01–C10 saga/rollback), k=4 independent runs.
- **Guardrail:** pass^k non-regression (−5pp max vs baseline).
- **Auditability:** binary 100% gate — every environment-touching action has a ledger line.
- **Council extras (when enabled):** escalation precision; cost per convocation; heterogeneity achieved vs target.
- **Gold set:** verifier validated at κ ≥ 0.8 on a POWERED set (n ≥ 50; the n=7 set is retired from headline claims). _Status at repo adoption (2026-10-20, AB#765): the powered set exists, 631 distinct cases mined from real runs (AB#579 infra, AB#698). The κ ≥ 0.8 bar is **not met**: the LLM labeller scored κ = 0.087 diff-blind and −0.007 diff-aware at n=631. AB#698 is open pending an owner decision (frontier judge, human gold, or a false-completion catch-rate metric). No κ headline claim is permitted until it closes._
- **Benchmark upgrade (open):** add environment-state ground truth to B-category fixtures (external research: independent state verification cuts false success from 44–76% to ~3%).

---

## 6. Document map (the canon)

| Doc | Covers | Status |
|---|---|---|
| MASTER_v7 (this file) | System identity, invariants, boundaries, gates | Canon |
| 02_Module_M1_Engine.md | Governance engine full spec | Canon (with marked TODOs) |
| 03_Module_M2_Knowledge.md | Knowledge layer spec | Canon draft (build gated on GATE 0) |
| 04_Module_M3_Talent.md | Talent application spec | Canon draft (build gated on M1+M2) |
| 05_Open_Items.md | Every unresolved item, carried from the gap register | Live |
| Task Contract schema + examples (`AQueen_package`) | The contract | LOCKED |
| Dual-Gate SPEC + schemas (`AQueen_bundle/02_acceptance_protocol`) | L1/L2 verification | LOCKED |
| Evolution Ledger package (`aqueen-evolution-ledger`) | Durable ledger | LOCKED |
| ACP v0.2 + ADR-011 | Council protocol | SPEC (gated by GATE C) |

Precedence on conflict: MASTER_v7 > locked artifacts > module specs > legacy corpus. Legacy ADR conflict resolved: the hand-rolled durable substrate (ADR-0014) remains ratified **for the .NET runtime only**; new Python-side durable needs use LangGraph checkpointers per assemble-over-build (this supersedes the blanket CI-ban wording of Control-Plane ADR-002).
