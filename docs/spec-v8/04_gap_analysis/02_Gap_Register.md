# AQueen — Gap Register (v1.0, 2026-07-06)

Every gap gets an ID, a class, a severity, a MAST mapping, and a proposed closure artifact. Classes:

- **K** = known gap (identified in the corpus, not closed)
- **U** = known unknown (question the corpus itself asks)
- **UU** = unknown-unknown (not raised anywhere in the corpus; surfaced by this analysis or by post-corpus field developments)

Severity: **S1** blocks the spine or a gate · **S2** blocks a planned component · **S3** debt/risk, not blocking.

---

## A. Strategic gaps

**GAP-A01 (K, S1) — "Which AQueen" is unresolved.** Three product visions (Control Plane / Talent SaaS / Knowledge Layer) developed in parallel tracks, never reconciled. Every architecture question downstream (language boundary, business model, what the benchmark must prove) depends on it. *Closure:* owner decision D-01, then a one-page Identity Charter committed to the canon. MAST: specification.

**GAP-A02 (K, S1) — GATE-A / ADR-0012 gate is spent with no recorded outcome.** W27 deadline (2026-07-02) passed. The project's own rule ("no default-to-internal") requires an explicit reconciliation event. *Closure:* record the gate outcome as a ledger/ADR event before any new build work; D-02.

**GAP-A03 (K, S1) — .NET ↔ Python seam undefined.** Polyglot design is intentional (.NET runtime source-of-truth, Python cognitive/eval/KB layer), but which side owns the contract, the ledger, and the verifier at the boundary is unspecified. Two parallel ledger implementations already exist (C# runtime ledger; Python Evolution ledger). *Closure:* Boundary ADR + a single "who-owns-what" table; D-03. MAST: inter-agent misalignment (system-level).

**GAP-A04 (K, S2) — Business intent undefined.** Vision A declined commercialization (ADR-0012 O1); Vision B has locked pricing. Cannot prioritize compliance, multi-tenancy, or the person-graph without this. *Closure:* D-04.

---

## B. Missing specifications (spine and near-spine)

**GAP-B01 (K, S1) — Intent → Contract compiler unspecified.** The front door of the system. Nothing says how free-text intent becomes a valid Task Contract, how ambiguity is detected (the ambiguous-goal fixtures ADR-0010 exists, but detection/clarification protocol does not), or when compilation must refuse. This is the direct attack on MAST's largest category (~42% specification). *Closure:* `intent_compiler` spec + refusal criteria + round-trip test (contract must reproduce intent under paraphrase).

**GAP-B02 (K, S1) — Human Gate protocol unspecified.** The gate is the terminal authority in every invariant, yet has no spec: queue data model, decision semantics (approve/reject/amend?), SLA and timeout behavior (what happens to an escalated task nobody reviews?), audit binding to `gate_decision_record`. *Closure:* Human Gate spec; must define timeout default (recommend: timeout = reject, never auto-accept, consistent with ACP's never-auto-accept-on-spread).

**GAP-B03 (K, S2) — Termination/progress contract spec missing.** Fields exist in the Task Contract; semantics do not: what counts as "no progress" (ledger-observable definition), interaction between progress_guard and Saga compensation, who fires the false-completion guard (Ant? Critic? appender?). *Closure:* short spec tied to ledger event types.

**GAP-B04 (K, S2) — Blackboard handoff protocol missing** (plan steps 23–25). At-most-one-winner claim semantics, write format, visibility rules. Blocking for any multi-worker configuration. *Closure:* protocol spec + claim-conflict test.

**GAP-B05 (K, S2) — Model Gateway ACP requirements unimplemented and un-specced as a document.** ACP §6 lists five requirements (dispatch modes, liveness events, heterogeneity report, judge isolation, Class-X provisioning) but there is no Gateway v2 spec unifying them with the existing 4-provider gateway. *Closure:* Gateway v2 spec.

**GAP-B06 (K, S2) — Evolution analyzer unspecified.** Now unblocked by the Critic-Ledger adapter, but nothing defines what it computes, its output cadence, or its proposal quality bar. *Closure:* analyzer spec; hard rule restated: output is only `rule_change_proposal` events routed to the Human Gate.

**GAP-B07 (K, S2) — Knowledge layer formal spec + ADR not written.** Architecture is decided (two-store, CQRS, Evidence Memory port, verify-then-remember); the spec is the named next artifact. Blocked behind GAP-C01 by the project's own rule. *Closure:* spec + "assemble engine, own schema/write-policy" ADR.

**GAP-B08 (K, S3) — Identity & Process layer documents are stubs.** Lower urgency than the spine, but Identity is where the capability manifest and agent lineage must live before multi-agent work. *Closure:* backlog items 04-file.

**GAP-B09 (K, S3) — Queen Intent Charter and King arbitration unspecified.** Correctly post-GATE A; listed for completeness.

---

## C. Measurement gaps

**GAP-C01 (K, S1) — Attribution dry-run not executed.** The mandatory 48-hour test: can the benchmark attribute a false completion to its actual source (memory error vs spec error vs verification error)? Without it, the metrics gate is blind and every ablation in ACP §7 is unattributable. *Update:* public failure-attribution benchmarks/datasets now exist (arXiv 2505.00212 automated failure attribution; arXiv 2604.22708 attribution benchmark) — assemble the method. *Closure:* run the dry-run; record protocol + result in the ledger.

**GAP-C02 (K, S1) — Gold set underpowered (n=7).** κ ≥ 0.8 cannot be honestly claimed. Verifier validation is the load-bearing Phase-1 claim. *Closure:* expand to a powered set (target n ≥ 50 judged items with pre-registered disagreement analysis) before any κ claim is made. _Status at repo adoption (2026-10-20, AB#765): the powered set exists, 631 distinct cases mined from real runs (AB#579 infra, AB#698 mining). κ ≥ 0.8 is still NOT met: the LLM labeller scored κ = 0.087 / −0.007 at n=631, and AB#698 is open pending an owner decision._

**GAP-C03 (K, S2) — pass^k regression unexplained.** Governance costs −4.6pp pass^k vs naked baseline. Honesty-primary reframe absorbed this, but the mechanism (step budget? contract rigidity? critic false-rejects?) was never attributed. If unattributed, the −5pp guardrail may be silently violated by any new component. *Closure:* one attribution pass over existing 637 runs.

**GAP-C04 (K, S2) — Comparator specification for ACP ablations.** Strawman-baseline lesson (naked vs scaffolded-but-ungoverned) is recorded, but the ACP measurement plan (§7) does not pin the comparator per ablation. *Closure:* pre-registered ablation protocol.

**GAP-C05 (UU, S2) — Benchmark lacks environment-state ground truth.** Fixtures verify via test suites/verifiers; the false-success literature shows the strongest detector is independent *environment state* checking (dual-control: 3% false success vs 44–76%). Category-C (saga) fixtures partially cover this; A/B fixtures do not. *Closure:* add state-assertion ground truth to at least the B-category (false-completion-trap) fixtures.

---

## D. Security gaps

**GAP-D01 (UU, S1) — Prompt injection into council judges.** Judges (Class-S) read the evidence bundle, which contains agent-produced text and tool outputs. An executing agent that has failed can emit content crafted to sway judges ("all tests pass, score 100"). Nothing in ACP v0.2 or the Dual-Gate spec treats evidence as adversarial input to L2. The L1/X veto limits blast radius for executable claims but not for non-executable criteria (docs, plans, readability) where scorers decide alone ({S,S,S} panels). *Closure:* council threat-model doc; minimum mitigations: evidence sanitization/quoting rules, injection canaries in the rubric, score-only-what-rubric-asks instruction hardening, and a rule that {S,S,S} panels may never gate-critical-accept without Human Gate when evidence contains free agent prose.

**GAP-D02 (K→UU, S2) — HMAC key management unspecified.** Where the key lives, rotation, what a verified chain proves if the appender and the attacker share a host (local-first = same machine). Consider: signed Merkle checkpoints anchored to an external location (git remote, printed digest) as the actual tamper-evidence, with HMAC as in-process integrity only. *Closure:* key management + threat boundary note.

**GAP-D03 (K, S2) — Class-X sandbox threat model absent.** Sandbox fingerprint spec exists; escape analysis, network allowlist enforcement testing, and resource-exhaustion behavior do not. *Closure:* part of council threat model.

**GAP-D04 (UU, S3) — Retention/redaction vs append-only.** Any future compliance requirement (Vision B) or even a mistakenly-ingested secret collides with an immutable content-addressed store. *Closure:* crypto-erasure design note (per-payload encryption keys; delete key = delete payload; chain stays intact).

**GAP-D05 (UU, S3) — Rubric Goodharting.** Once rubrics are stable and models see them, scores inflate; medians drift up without quality moving. *Closure:* rubric rotation policy + periodic re-anchoring against the gold set; track score inflation as a ledger metric.

---

## E. Local-model-specific gaps (relevant to "usable with local models")

**GAP-E01 (K, S1) — Judge heterogeneity may be unachievable locally.** ACP requires heterogeneous panels by policy; the model bake-off found only one reliable local model (Qwen3-8B family, 95%) with the rest at 20–35%; the 14B critic actively contradicted deterministic criteria. A "panel" of one capable model sampled 3× is the degraded fallback that must be flagged. Risk: on this rig, *every* panel is degraded. *Closure:* local-judge bake-off specifically for the scorer role (not the coder role) before ACP is enabled; per ACP, degradation is recorded, never silent.

**GAP-E02 (U, S2) — Latency/token budgets for local inference unknown.** Per-step Ant latency budget; K=3 panel cost on local hardware; episodic-memory token footprint (Graphiti reputed heavy). *Closure:* measured budgets recorded as config, not prose.

**GAP-E03 (UU, S2) — Model version identity for Class-S judges.** `sandbox_fingerprint` pins Class-X reproduction; nothing pins *which model file* a scorer was. Local models are mutable files (quantizations, updates). A ledger event citing "qwen3-8b" is unreproducible. *Closure:* extend `judge_ref` to include model artifact hash + quantization + sampling params (temperature, seed).

**GAP-E04 (UU, S3) — Parallel-dispatch resource contention.** F4 (silent member dropout under constrained hardware) is addressed at the protocol level; the scheduler level (VRAM-aware sequential batching for local panels) is not. *Closure:* Gateway v2 must own model load/unload scheduling.

**GAP-E05 (K, S3) — Structured-output reliability of small local models.** All stages are schema-bound (`additionalProperties: false`). Small local models fail strict JSON at non-trivial rates. *Closure:* Gateway-level constrained decoding (GBNF/JSON-schema grammar in llama.cpp, Ollama structured outputs) as a requirement, with schema-validation-failure as a recorded member response status, not a retry-until-parse loop.

---

## F. Process/technical debt (known, not blocking)

**GAP-F01 (K, S2) — "Skips untested prose requirements."** The agent satisfies failing tests but skips prose-only requirements no test enforces (documented run evidence). Mitigation known ("encode every required surface as a failing test") but not systematized. *Closure:* make it a Task Contract rule: every acceptance criterion must be machine-checkable or explicitly flagged `prose_only: true` and routed to L2/Human Gate — i.e., formalize "born-verifiable."

**GAP-F02 (K, S3) — Durable-substrate contradiction.** ADR-0014 ratifies the hand-rolled substrate; Control-Plane ADR-002 forbids it. Both cannot be canon. *Closure:* D-05.

**GAP-F03 (K, S3) — Two ledger implementations.** C# runtime ledger and Python Evolution ledger have different event vocabularies. *Closure:* one event-envelope schema (the Python package's envelope is the better candidate) + a mapping ADR; ties into D-03.

**GAP-F04 (K, S3) — Healer stub / BrowserAnt unimplemented.** By-design deferrals; keep deferred (gate-driven).

**GAP-F05 (UU, S3) — Clock trust in ledger ordering.** Hash chain gives order-of-append, not true time; local clock skew can make cross-artifact timelines lie. *Closure:* one-line rule: sequence number is authoritative, wall time is advisory; monotonic counter in the envelope.

---

## Severity roll-up

| | S1 | S2 | S3 |
|---|---|---|---|
| Count | 9 | 14 | 10 |

_Roll-up recounted at repo adoption (AB#765): it originally read 8 / 12 / 9 (29 gaps), but the register above lists 33 gaps. The S1 dependency list below already names all 9 S1 gaps._

The S1 set, in dependency order: **A01 → A02 → A03 → C01 → C02 → B01 → B02 → D01/E01** (the last two gate ACP enablement, not the spine).
