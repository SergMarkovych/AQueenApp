# AQueen M1 — Governance Engine Specification

Status: Canon · The engine is the domain-agnostic control plane. Everything here is measured against the private benchmark; anything that doesn't earn its keep is cut.

---

## 1. Identity layer

**Roles (vocabulary, not architecture):**

| Role | In code? | Responsibility |
|---|---|---|
| Queen | yes | Orchestrates a run: Planner → Ant → Critic; writes the run tree. Governance-level councils (post-GATE A) only widen her proposal funnel — she never delegates decisions to a council. |
| King | folded into Planner (ADR-0004) | Mode selection; constructs ExecutionContract; deliberation council post-GATE A (ACP Placement B). |
| Planner | yes | Goal → sealed ExecutionContract. |
| Execution Ant | yes (IdeAnt; BrowserAnt TODO) | observe→decide→act→verify loop under budgets; writes the ledger. |
| Critic / Verifier | yes | Dual-Gate acceptance (below). |
| Healer | stub (by design) | Post-failure artifact only; auto-repair gated behind GATE B evidence. |
| **Human Gate** | **spec: [07_Spec_Human_Gate.md](07_Spec_Human_Gate.md) (Tier 1.2, delivered)** | Terminal authority. Required semantics: queue of escalations; decisions approve/reject/amend; **timeout = reject, never auto-accept**; every decision is a `gate_decision_record` (the golden training signal). |

**Agent identity records / capability manifest:** TODO (Tier 4.5) — required before multi-agent claim semantics.

## 2. Process layer

### 2.1 Task Contract (LOCKED)

Fields: `intent, task_type, inputs, acceptance_criteria (machine-checkable), stop_conditions, progress_guard{max_steps, no_progress_limit}, risk_class, allowed_executors, allowed_tools{read|write}, evidence_required, budget, human_gate_policy, idempotency_required_for, checkpoint_policy, repetitions_k>=4, schema_version`.

Lifecycle: 8 states, **no direct in_progress→completed edge**. Sealed contracts are immutable; a replan is a new contract with `parentContractId`.

**Born-verifiable rule (closes the "untested prose" gap):** every acceptance criterion is machine-checkable, or carries `prose_only: true` and is routed to L2 + Human Gate. A contract with unmarked prose criteria fails validation.

### 2.2 Intent → Contract compiler — spec: [06_Spec_Intent_Compiler.md](06_Spec_Intent_Compiler.md) (Tier 1.1, delivered)

Required properties: ambiguity detection (reuse ADR-0010 ambiguous-goal fixtures as tests); refusal criteria (compiler must refuse rather than guess); round-trip property (paraphrased intent compiles to a semantically identical contract). Attacks MAST's largest failure class (~42% specification).

### 2.3 Termination / progress contract

`done` is the acceptance predicate over evidence, never the agent's claim. No-progress = `no_progress_limit` consecutive ledger steps without a state-advancing event (formal definition: [08_Spec_Termination_Progress.md](08_Spec_Termination_Progress.md), Tier 1.3, delivered). False-completion guard fires at the appender (invariant 3).

### 2.4 Councils (ACP v0.2, ADR-011) — gated by GATE C

- **Placement A (Critic L2 panel):** K∈{1,3,5} isolated judges, no inter-judge deliberation; per-criterion medians; spread > σ_max → escalate (disagreement is a specification-failure detector). Member classes: Class-S (scorer) and Class-X (sandboxed re-executor). {S,S,X} default for code tasks. Class-X facts veto scorer medians unconditionally. Degraded panels are recorded, never silent.
- **Placement B (King deliberation):** post-GATE A; propose → blind cross-critique (self-scores schema-forbidden) → deterministic trimmed-mean select; no synthesis chairman.
- **Placement C (Queen):** councils emit policy-diff proposals only; Human Gate accepts.

## 3. Execution layer

- **Runtime:** .NET; HTTP `POST /api/runs` → queue → Queen or BaselineRunner (A-prime control). Single-reader queue at v1 (multi-run concurrency: TODO).
- **Runtime ledger:** append-only `ledger.jsonl` per run; `contract.json`, `outcome.json`, `model-calls.jsonl` persisted per run. Auditability = 100% binary gate.
- **Action Sandbox** at the Ant boundary; **Class-X sandboxes** are ephemeral, network-allowlisted from the contract, resource-capped, fingerprinted (image hash + caps + network policy) so reproductions are reproducible.
- **Durable substrate:** hand-rolled substrate ratified for the .NET runtime (ADR-0014); Python-side durable needs use LangGraph checkpointers (assemble-over-build).

### 3.1 Model Gateway v2 — TODO spec (Tier 2.4)

Requirements (v1 gateway + ACP §6 + local-model additions):
1. 4 providers (Anthropic SDK, Ollama, llama.cpp, Claude-CLI) behind one interface.
2. `dispatch(members[], prompt, mode=parallel|sequential)` with automatic sequential degradation; VRAM-aware load/unload scheduling for local panels.
3. Per-member liveness/timeout → explicit `council.member_response{status: missing}`; silent drop = Gateway bug.
4. Heterogeneity report in every aggregate (target vs achieved).
5. Judge isolation: separate contexts, no shared state.
6. Class-X provisioning: sandbox lifecycle + runtime adapters (Codex CLI, Claude Code, OpenCode).
7. **Model identity:** `judge_ref` includes model file hash + quantization + sampling params (temp, seed).
8. **Constrained decoding:** grammar-enforced JSON (GBNF / schema mode); a parse failure is a recorded failure status, never a silent retry loop.

## 4. Outcome layer

### 4.1 Dual-Gate Acceptance (LOCKED)

```
evidence_bundle → L1 deterministic gate ──fail──▶ REJECTED
                        │ pass
                        ▼
                  L2 judge (or panel) → scorecards only
                        ▼
        deterministic aggregation → pass | fail | uncertain(→Human Gate)
```

Reference policy: L1 hard-fail → fail. Else over L2 scores (0..1): min < 0.3 → fail; mean ≥ 0.7 AND min ≥ 0.6 → pass; else uncertain. Policy is injectable but must remain a pure function.

**Critic → Ledger adapter (BUILT):** input schema has no `verdict` field; false_completion computed at the appender; refuses to verify artifacts not in the ledger.

### 4.2 Benchmark (BUILT, upgrades open)

50 fixtures (A/B/C categories), k=4, Wilson CIs, Cohen's kappa, pseudoreplication guard, held-out reservation. Open upgrades: powered gold set (n≥50) — _at repo adoption (AB#765) the set is built (631 distinct mined cases, AB#579/AB#698), but κ ≥ 0.8 is not met (κ = 0.087 / −0.007 at n=631; AB#698 open)_; environment-state ground truth for B-fixtures; pass^k regression attribution pass; pre-registered ACP ablation comparators ({S,S,S} vs {S,S,X} vs {X,S} is the highest-value ablation).

## 5. Evolution layer

**Evolution Ledger (LOCKED):** six event types (`task_record, artifact_record, verification_record, gate_decision_record, rule_snapshot_ref, rule_change_proposal`), JSONL + CAS + HMAC chain + signed Merkle checkpoints + incremental cursor reader.

**Analyzer — TODO spec (Tier 4.2):** consumes verification + gate records; emits only `rule_change_proposal` events; Human Gate decides; cadence and quality bar TBD. Unblocked (real Critic records now exist) but gated behind GATE 0 attribution.

## 6. Security (engine scope)

- v1 runtime security spec exists (gateway auth/audit/retry, secret broker, sandbox enforcement).
- **Council threat model — TODO, blocks GATE C (Tier 2.1):** evidence bundles contain agent-produced text → prompt-injection surface for Class-S judges. Minimum mitigations: evidence quoting/sanitization rules; injection canaries in rubrics; {S,S,S} panels never auto-accept gate-critical tasks whose evidence contains free agent prose; ≥3 injection fixtures added to B-category.
- **HMAC key management — TODO (Tier 2.2):** key storage/rotation; same-host compromise boundary; external checkpoint anchoring (git remote / printed digest) as real tamper evidence.
- **Clock rule:** `seq` is authoritative order; wall time advisory.

## 7. L1 Reference Implementations (v7.4 — registered BUILT)

Two deterministic critics exist as working, calibrated code (`quality-gates` bundle). Both are pure functions — no LLM call, same input same verdict, CI-safe.

### 7.1 `aqueen-verifier` — code-task L1 (BUILT, 12/12 eval)

Consumes task contract + evidence bundle -> verdict. **Verification-time precedence (canon):**

```
STOP rules > scope violation > tests > evidence completeness > human gate > accept
```

This is the fail-safe ordering INSIDE L1; it composes with the runtime precedence (08_Spec par.3: budget > stop_condition > no-progress > done).

**Default STOP catalog (canon; contract may extend, never shrink):** payment/charging code, production config, auth code, DB migrations, secrets/.env/keys, CI/CD files, any file deletion, >2 failed test attempts, budget exceeded, unplanned broad refactor (large diff even inside allowed files).

**No-loophole rule:** an explicitly allowed guarded area (`charge_allowed: true`) still routes to the Human Gate — guarded-area changes are never silently accepted.

**Glob lesson (regression fixture):** `**/` must collapse to zero-or-more segments (`**/*.md` must match root `README.md`); the naive expansion rejected the first clean run. Kept as a permanent L1 fixture.

Wiring to live git: `changed_files <- git diff --name-only`; `deleted_files <- git diff --diff-filter=D`; `test_result <- runner exit code`; `git_diff <- git diff --stat`.

### 7.2 `doc-auditor` — deterministic prose pre-gate (BUILT, 8/8 incl. 2 adversarial)

A deterministic critic for prose deliverables (PRDs, briefs, specs) — the class the spec previously sent straight to L2. Rubric v2: scores START at 4 (anti-anchoring); forced caps (no concrete numbers -> specificity<=4, actionability<=5; no success metric -> completeness<=5); mechanism-vs-promise counting; honesty isolated (listing your own holes cannot inflate the score); specificity and actionability weighted x2. Calibrated gap: worst good 7.2 vs best bad 4.6 — no overlap; survived number-stuffing and headerless-good-doc attacks.

**Role in the pipeline (L1.5 for prose):** runs BEFORE any LLM judge sees the evidence. Below-threshold documents are rejected deterministically; only documents that pass proceed to Class-S scoring. Epistemic honesty note: documents have no ground truth — this gate counts proxy signals and is hand-calibrated; its verdicts are fail-gates, not quality proofs. It therefore reduces, but does not remove, the {S,S,S} exposure.

**Council threat-model mitigation (extends Security par.6):** the doc-auditor is mitigation #0 for prompt injection via prose evidence — it is unswayable by injected text and caps what a sweet-talking artifact can achieve before reaching an injectable judge. The rule from GAP-D01 still stands: {S,S,S} panels never auto-accept gate-critical prose; with the pre-gate, the pipeline is deterministic-floor -> scorers -> Human Gate.

## 4.3 Judge Calibration Discipline (v7.5, from community practice)

The kappa >= 0.8 bar is a deployment criterion, not a one-time event. Canon rules:
1. **Recurring recalibration**: a scheduled job re-scores the powered gold set with every active judge; results are ledger events.
2. **Drift alarm**: agreement < 0.7 -> judge flagged for review (its scorecards require Human Gate co-sign); < 0.6 -> judge pulled from panels. A judge model file change (hash differs) forces immediate recalibration before first panel use.
3. **Registry as ledger artifacts**: every judge prompt + rubric is content-addressed and version-pinned; a scorecard referencing an unregistered rubric_version fails validation.
4. **Trajectory digest mandatory**: every evidence bundle includes a deterministic digest generated FROM THE LEDGER (steps, tools used, budget consumption, stall/retry events, compensation results) — never authored by the agent. Output-only judging is forbidden: a judge that cannot see the trajectory cannot catch wrong-tool/loop/accidental-recovery paths.
5. **Bias countermeasures**: rationale length already capped (verbosity); scoring is per-criterion absolute, never pairwise (position bias N/A; if a pairwise mode is ever added, both orderings must be scored and only consistent results counted); family/self bias handled by heterogeneity + no-self-review.

## 6.1 Security additions (v7.5)

- **Rule of Two (deterministic contract check)**: a Task Contract may grant at most TWO of {reads untrusted input, accesses sensitive systems, changes external state}. All three -> compiler refuses unless human_gate_policy requires approval before every state-changing step. Checked by the compiler AND re-checked by the verifier.
- **Taint propagation**: any value derived from untrusted content (web page, file payload, another agent's output) carries tainted=true through ledger provenance; a tainted value may not parameterize a side-effecting tool call without a Human Gate approval. (CaMeL-class per-value capability tracking, minimal form.)
- **Egress allowlists on ALL sandboxes** (previously explicit only for Class-X): exfiltration is blocked even when an injection succeeds.
- **Threat-model skeleton**: the council threat model (Open Item 7) uses the OWASP Agentic Applications Top 10 as its checklist, and must cover MCP tool-description injection.

## 8. Action Authorizer + replay-safety (v7.5, adopted from community convergence — see 10_Community_Landscape_2026.md)

**Action Authorizer (deterministic reference monitor, pre-dispatch):** every tool call is checked allow/deny/escalate BEFORE execution against the sealed contract's allowed_tools + the STOP catalog + risk class. Decisions are ledger events with context hashes. Same rule set as the L1 verifier, second enforcement point: authorize -> execute -> verify (defense in depth; CaMeL/Progent pattern).

**Capability tokens:** a Human Gate approval for a guarded area mints a single-use, TTL-bounded capability scoped to (tool, resource, effect); the Authorizer consumes it; stale replay rejected. An approval never implicitly authorizes "everything after".

**OS-level sandbox enforcement:** Class-X sandboxes enforce at the OS boundary (container/namespace + syscall & network policy); subprocess-escape is a mandatory acceptance test. App-level tool filtering alone is insufficient (shell-outs bypass it).

**Anti-rollback:** checkpoint restore never resurrects consumed capabilities or pending approvals; capability state lives in the append-only ledger, not in checkpoints.

**Replay-safety contract (runtime acceptance suite):** no wall-clock reads in workflow code; deterministic branching; workflow versioning; idempotency key := hash(contract_id, step_seq) for every side-effecting call, recorded in the ledger entry. The ratified hand-rolled substrate must pass this suite (refines D-05).

**Security corollary (explicit):** panels are for quality, never for security — no security property may be argued from K>1. The deterministic floor (L1, Class-X facts, doc-auditor, Authorizer) is the only security boundary. Evidence entering Class-S judges passes an anomaly screen (suffix-like content -> auto-escalate to Human Gate).
