# AQueen — Community Practice Alignment (v1.0, 2026-07-10)

What the field does on the same problems, checked against AQueen's design. Verdicts: **ALIGNED** (we already do it — external validation), **ADOPT** (missing piece, folded into the spec in this release), **REJECT** (deliberately not doing it, with reason). Sources named inline; this doc is self-contained for local models.

---

## 1. LLM-as-judge / verification practice

| Community practice (2026) | Verdict | Notes |
|---|---|---|
| Three-tier eval stack: deterministic checks on 100% of outputs, cheap judges on a sample, humans on the gold set | **ALIGNED** | This is exactly L1 -> L2 -> Human Gate. Independent convergence. |
| Hybrid norm: unit tests for correctness + LLM rubrics for quality (now explicit vendor guidance) | **ALIGNED** | The Dual-Gate is this norm; Class-X extends it further into re-execution. |
| **Judge drift monitoring**: judges silently change behavior (API/model updates); teams run a calibration job against the gold set and alert on kappa drops (deploy bar alpha/kappa >= 0.80; review trigger r < 0.7). Documented failure: a judge dashboard "glowing green" for 3 months at true kappa 0.31 (family bias + fluent-hallucination bias) | **ADOPT** | AQueen has the kappa >= 0.8 bar but no *recurring* recalibration or drift alarm. Added: M1 par.4.3 judge calibration discipline. |
| **Judge prompt/rubric registry**: versioned judge prompts, pinned model versions | ALIGNED + ADOPT | rubric_version + model-hash pinning exist; the registry-as-ledger-artifact rule is now explicit. |
| Known judge biases: position (~40% inconsistency), verbosity (~15% inflation), self-enhancement/family (5-7%), authority | **ADOPT** | Heterogeneity + no-self-review already kill family/self bias. Added: verbosity countermeasure (score against criterion, length-normalized rationale cap already exists) and position-bias note for any future pairwise mode. |
| **Trajectory evaluation over output-only judging**: a judge reading only the final answer cannot see wrong tools, loops, accidental recovery; named the defining limitation of single-pass evaluation | **ADOPT** | AQueen's ledger IS the trajectory; but ACP judges currently see "evidence bundle + rubric". Added: the bundle MUST include a deterministic trajectory digest (steps, tools, budgets, stall events) generated from the ledger, not by the agent. |
| Judge outputs can be hijacked by injections inside agent outputs; disagreement-review workflow is the catch | ALIGNED | Already our escalate-on-spread + doc-auditor pre-gate + GAP-D01 mitigations. External confirmation the threat is real. |
| Formal verification of workflows (Lean4Agent): LLM judges align poorly with formal checks on execution-dependent tasks | ALIGNED | Confirms the Class-X thesis: on execution-dependent work, opinions diverge from facts; facts must dominate. |

## 2. Prompt-injection defense (upgrades the council threat model, Open Item 7)

Field consensus 2024-2026: injection cannot be solved inside the model; enforce security **outside** the model with deterministic policy (CaMeL, FIDES, Progent, RTBAS — capability labels, information-flow control, reference monitors; near-elimination on AgentDojo). This is AQueen invariant 1 generalized to security — strong external validation. Missing pieces adopted:

| Pattern | Verdict | What we take |
|---|---|---|
| **CaMeL split**: Privileged LLM plans from trusted input; Quarantined LLM reads untrusted data with NO tool access; interpreter tracks per-value provenance and enforces capability policies before each tool call | **ADOPT (partial)** | Judges are already quarantined (no tools). Adopted: per-value provenance labels — any value derived from untrusted content carries `tainted: true` through the ledger; a tainted value may not parameterize a side-effecting tool call without Human Gate. |
| **Meta's Rule of Two**: an agent operation may combine at most TWO of {processes untrusted input, accesses sensitive systems, changes external state}; all three = indefensible without human supervision | **ADOPT** | Added as a deterministic Task Contract validation rule (compiler + verifier check). This is cheap and catches whole classes of contract mis-design. |
| Plan-then-execute control-flow integrity: commit the action sequence before touching untrusted data | PARTIAL | The sealed-contract design already freezes acceptance criteria and tool surface pre-execution; the Ant's inner loop remains adaptive by thesis (bounded autonomy). Recorded as a known, deliberate trade-off: our containment is budget + allowlist + Rule of Two + taint, not a frozen plan. |
| Egress constraint: block exfiltration channels even when injection succeeds | ALIGNED | Class-X sandbox network allowlist; extended to ALL Ant sandboxes explicitly. |
| OWASP Agentic Applications Top 10 exists; every new protocol (MCP tool descriptions, A2A delegation) is itself an injection vector | **ADOPT** | The council threat model (Open Item 7) must cover MCP tool-description injection and cite OWASP Agentic Top 10 as its checklist skeleton. |

## 3. Memory / knowledge layer

| Community practice | Verdict | Notes |
|---|---|---|
| Production-validated hybrid retrieval: BM25 + embeddings + graph traversal with **no LLM calls at retrieval time** (Graphiti/Zep, called the most production-validated pattern of mid-2026) | **ALIGNED** | M2 par.9.2 is exactly this, independently. Keep no-LLM-at-retrieval as an explicit rule (was implicit). |
| **Bi-temporal edges**: valid time (valid_at/invalid_at — when true in the world) AND transaction time (created_at/expired_at — when the system knew it) | **ADOPT** | M2 par.9.3 had valid-time only. Transaction time is what makes "what did we believe on date X" answerable — essential for audit and for GATE 0 attribution replays. Added. |
| Mem0's own benchmark: graph variant beat plain vectors only marginally (68.4 vs 66.9) while ~3x slower and ~2x tokens | ALIGNED | Direct external support for our measure-before-build gate and the vector+BM25+relation-table fallback (par.9.5). The graph must EARN its cost on our benchmark. |
| Public memory benchmarks now standard: LoCoMo, LongMemEval, BEAM (accuracy + token cost + latency together) | **ADOPT** | Added to M2 acceptance: run a LongMemEval subset as an external sanity check alongside the private benchmark (never as the gate — our gate stays false-completion on the 50-task set). |
| Letta-style self-editing memory | REJECT (unchanged) | Corruption risk documented; agents propose, never commit. |
| Memory vs context-assembly distinction ("what should the agent know NOW, where from, still true, who may see it") | ALIGNED | recall(scope, as_of) + provenance + scoping is that layer. |

## 4. Orchestration / durability / standards

| Community practice | Verdict | Notes |
|---|---|---|
| Durable execution with checkpointing + human-in-the-loop pauses is table stakes (LangGraph et al.) | ALIGNED | Per boundary ADR: Python side uses LangGraph checkpointers. |
| **Non-persistable regions**: you cannot safely checkpoint mid-stream of a model response, or between issuing a side-effecting call and recording its result; a checkpoint policy without this notion is "optimism serialized as JSON" | **ADOPT** | Added to 08_Spec (checkpoint rule): checkpoints are legal only at ledger-event boundaries; the window between tool dispatch and result-append is non-persistable and must be bridged by idempotency keys. |
| Sagas (forward steps + compensations) as the norm for cross-system agent work | ALIGNED | C-category fixtures + compensation semantics already canon. |
| Protocol stack: MCP for tools, A2A for agent-to-agent; human checkpoints before irreversible actions; scoped authorizations, signed identities | ADOPT (note) | Gateway v2 spec: tool integrations SHOULD be MCP-shaped where available (assemble-over-build); A2A deferred until multi-agent organs pass GATE B. Human-checkpoint-before-irreversible is already human_gate_policy. |
| EU AI Act / state acts as baseline compliance, auditability mandatory | ALIGNED | M3 GATE T; the hash-chained ledger is the audit substrate. |

## 5. Net effect on the canon (applied in v7.5)

1. M1 par.4.3 added — **Judge Calibration Discipline**: recurring gold-set recalibration job, kappa-drop alarm (review < 0.7, pull < 0.6), judge prompt/rubric registry as ledger artifacts, trajectory digest mandatory in every evidence bundle, verbosity/position bias countermeasures.
2. M1 Security par.6 extended — **Rule of Two** as a deterministic contract check; **taint propagation** for untrusted-derived values; OWASP Agentic Top 10 as the threat-model checklist skeleton; egress allowlists on all sandboxes.
3. M2 par.9.3 upgraded — **bi-temporal edges** (valid time + transaction time); no-LLM-at-retrieval made an explicit rule; LongMemEval-subset sanity check added to acceptance.
4. 08_Spec checkpoint rule added — **non-persistable regions** + idempotency bridging.
5. Open Items 46-49 added; they were originally numbered 30-33 and renumbered at repo adoption (AB#765) because that range collided (threat model skeleton = OWASP, calibration job build, taint implementation, bi-temporal migration of the edge schema).

## 6. What we deliberately still do differently

- **No debate/deliberation between judges** (community sometimes uses multi-turn judge debate): rejected in ADR-011 for anchoring/cascade risk — the 2026 evidence on judge biases strengthens this rejection.
- **Our verdicts are never sampled judges with majority vote alone** (a common community pattern): majority voting reduces bias 30-40% but remains opinion-space; AQueen requires the deterministic aggregation + L1/Class-X fact veto on top.
- **No community-summary GraphRAG** for facts (unchanged): summaries break citation-first.
