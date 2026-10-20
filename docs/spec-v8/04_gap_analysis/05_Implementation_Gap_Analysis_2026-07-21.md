# Implementation Gap Analysis — AQueen v8.0 spec bundle vs AQueenApp origin/main

Date: 2026-07-21 · Tracking: AB#763 (parent AB#567) · Implementation baseline: `D:\Git\AQueenApp` origin/main `69fee19` (ADR-0015) · Spec baseline: this bundle (AQueen_ALL_v8.0, RESEARCH-COMPLETE)

Verdict up front: **the .NET runtime spine is substantially ahead of what this bundle's own gap register assumes, but three MUST-grade spec areas have zero implementation and zero tracking (GATE 0 completion, Action Authorizer, compiler wiring), and the bundle itself contradicts repo canon in places where the repo is newer.** ADR-0015 (Accepted, in-repo) reframes AQueenApp as a research artifact whose protected asset is the honesty-eval spine — gap priority below follows that frame: honesty/attribution first, security floor second, product surface (M2 vault / M3 talent) stays gate-blocked.

## 1. Status matrix (spec ID → implementation → ADO)

Legend: ✅ implemented · 🟡 partial · ❌ missing · ⛔ gate-blocked by design (do not build yet)

### Core runtime (M1)

| Spec | Capability | Impl status | Evidence (origin/main) | ADO |
|---|---|---|---|---|
| SPEC-M1-01 | Role vocabulary Queen/Planner/Ant/Critic/Healer | ✅ | `Engine/Deliberation/Queen.cs`, `Engine/Ants/Ide/IdeAnt.cs`; Healer stub by design | — |
| SPEC-M1-03 | Task Contract declarative fields (risk_class, progress_guard, human_gate_policy, checkpoint_policy, idempotency_required_for, evidence_required, repetitions_k) | 🟡 declared, NOT enforced | `AQueenTypes/Types/Contracts/ExecutionContract.cs` (AB#559 shipped); loop still uses `ApprovalOptions` + hardcoded constants (`IdeAnt.cs:55-84`) | **NEW: enforce fields** (this pass); AB#712 covers HumanGatePolicy (deferred) |
| SPEC-M1-04 | Born-verifiable criteria rule | 🟡 | ContractValidator requires ≥1 machine-checkable criterion; `prose_only` marking + L2/Human-Gate routing absent | AB#751 (typed schemas + born-verified guard, open) |
| SPEC-M1-08/09 | POST /api/runs, queue, append-only ledger per run | ✅ | `RunsController.cs`, `RunStore.cs` (ledger.jsonl, journal.jsonl, outcome canon) | — |
| SPEC-M1-12 | Model Gateway v2 (liveness, degradation, judge isolation, constrained decoding, judge_ref pinning) | 🟡 v1 = 4 providers | `Engine/ModelGateway/*` (Anthropic, Ollama, llama.cpp, claude-cli) | AB#755 (open) — updated with v2 reqs |
| SPEC-M1-13 | Dual-Gate L1→L2 deterministic aggregation | 🟡 | Critic + SemanticGrader + gold-set gates; reference policy (min<0.3 fail / mean≥0.7∧min≥0.6 pass / else uncertain→gate) not the shipped shape | AB#750/751/752/756 (open) |
| SPEC-M1-15 | Private benchmark, k=4, Wilson CI, kappa, pseudoreplication guard | ✅ (ahead of spec) | `tools/bench/` metrics.ps1, gate-a-ci.py (McNemar), gold sets incl. adversarial; AB#579 closed at 500+ gold (spec still says "n=7 open" — **spec stale**) | closed: AB#527/533/579/698/707 |
| SPEC-M1-16/19, D-LOG-1..3 | HMAC hash-chain + Merkle checkpoints + witness anchoring | 🟡 | Per-entry SHA-256 `ContentHash` (AB#560 pt1) only; no HMAC chain, no checkpoints, no anchoring in the .NET ledger (Python `aqueen_ledger` in this bundle HAS the chain) | AB#754 (open) — updated with D-LOG refs |
| SPEC-M1-21..24 | L1 verifier + STOP catalog + glob rule | 🟡 split-brain | Repo has its own deterministic verification gate (AB#725-fixed); the spec's `aqueen-verifier` (12/12) lives Python-side in the AQueen_package, not in the repo | fold into bundle-adoption task |
| SPEC-M1-26 | doc-auditor prose pre-gate | ❌ (.NET side) | Built Python-side per bundle; nothing in repo | ⛔ until polyglot seam adopted |
| SPEC-M1-28/29/30 | Rule of Two, taint propagation, egress allowlists | ❌ | No implementation | AB#564 (open) — scope extended |
| SPEC-M1-31 | **Action Authorizer** (deterministic reference monitor pre-dispatch) | ❌ | Actions dispatch straight from parsed ToolUse (`IdeAnt.cs:988-1011`); approval gate is config-driven, not contract-driven, and not a reference monitor | **NEW task** (this pass) |
| SPEC-M1-32, D-AUTH-1..3 | Capability tokens (single-use, TTL, audience-bound) | ❌ | — | noted in Authorizer task as follow-up; phase-gated |
| SPEC-M1-35 | Replay-safety acceptance suite | 🟡 | Journal replay + write-tool idempotency shipped (AB#560/716/575); the suite as pre-registered acceptance tests not run | AB#561 (open, blocked) |
| SPEC-M1-07 | Councils / ACP panels | ⛔ GATE C | Gate-1 inline critic is a single cheap verdict, not a panel — correct per gate ladder | AB#750/752 (phase-gated) |

### Intent compiler / Human Gate / Termination

| Spec | Capability | Impl status | Evidence | ADO |
|---|---|---|---|---|
| SPEC-IC-01..08 | Intent→Contract compiler in the live path, ambiguity triggers, refusal, round-trip acceptance | 🟡 built, **unwired** | `Engine/Deliberation/ContractCompiler.cs` (AB#531) explicitly not in Queen/RunExecutionService path; live path = template `Planner.Plan` | **NEW task** (this pass) |
| SPEC-HG-01..08 | Human Gate protocol: queue, 7 kinds, timeout=reject, defer-once, gate_decision_record, SLAs | 🟡 | `CommsApprovalGate` (fail-closed, journaled) + `ask_owner`; no queue read-model, no timeout=reject semantics (timeout blocks but emits no gate_decision_record), no amend/defer | AB#563 (open) — updated with doc-07 refs; AB#752 |
| SPEC-TP-01..05 | done = L1 predicate; state-advancing definition; no_progress_limit from contract; claim-then-stall flag | 🟡 | Verifier-driven completion ✅; stall = hardcoded 3× repeat, not contract `progress_guard`; claim-then-stall flag not computed | folded into NEW enforce-fields task |
| SPEC-TP-06 | Saga compensation before terminal state | ✅ | `compensation.jsonl` + `Compensator` + AB#575 hardening | closed |
| SPEC-TP-09 | Checkpoints only at ledger boundaries, non-persistable regions | ✅ | journal.jsonl replay design (`RunStore.cs:127-186`) | closed (AB#529/574/575) |

### M2 Knowledge / memory

| Spec | Capability | Impl status | Evidence | ADO |
|---|---|---|---|---|
| SPEC-M2-05 | remember() gated writes, verify-then-remember | 🟡 | `MemoryStore`/`MemoryWriter` (AB#562/720): post-verify, governed-only, conflict-surfaced, single-writer — write path real but provenance handles are goal-keyed, not run-id+hash+approval-id per spec | closed (write side) |
| SPEC-M2-06 | recall() suspect-by-default + token hard cap (D-M2-3) | ❌ **no read path exists** | only reader of `memory/store.jsonl` is conflict detection | AB#746 (open) — updated |
| SPEC-M2-07 | invalidate() tombstone | ❌ | — | fold into AB#746 stream |
| SPEC-M2-08 | attribute() spec/memory/verification | 🟡 | bench instrument AB#745 (plant + cause-tag) + Python attributor in this bundle; not a runtime port op | GATE-0 task carries this |
| SPEC-M2-02/04/14/15 | Vault + CQRS + scoping + tenant walls | ⛔ **GATE 0 blocked by design** | — | intentionally untasked until GATE 0 passes (see §3) |
| SPEC-SYS-10 gold-set | κ≥0.8 powered gold set | ✅ (ahead of spec) | AB#579/698 closed; diff-aware judge + kappa refutation shipped | closed |

_Adoption correction (2026-10-20, AB#765): the row above overstates closure. Only the **gold-set** half is done (AB#579 closed, with 631 distinct mined cases from AB#698). **κ ≥ 0.8 is not met**: the labeller was refuted at κ = 0.087 / −0.007 at n=631, and **AB#698 is still open** (state New) pending an owner decision. The same correction applies to the SPEC-M1-15 row and to §2 item 1._

### Gates

| Gate | Spec requirement | Status |
|---|---|---|
| GATE-A | Recorded, honesty-primary | ✅ CLOSED both sides — ADR-015 (bundle; renumbered ADR-0018 at adoption, event `gate-72e080c878ab` 2026-07-20) and repo ADR-0015/AB#761/AB#733. Consistent. |
| **GATE 0** | 48 blind-attribution runs, ≥80%/≤10%/≤15% bars, real judge, full A/B/C fixtures, 48h wall clock | 🟡 **preliminary PASSes only** (smoke + stub-judge real-fixture). Bundle's own README lists 3 remaining steps. Formally still blocks M2 + ACP ablations + analyzer. **NEW task — the single highest-leverage open item.** |
| GATE B/C/T | Per-organ / council / M3 go-live | ⛔ correctly not started. Note: GATE T checklist (D-M3-1) carries a **hard date 2026-08-02** for EU candidates — moot while M3 is unbuilt, but the date must be re-derived if M3 ever starts. |

## 2. Reverse gaps (implementation ahead of / outside the spec)

1. **Gold set + kappa** — spec says open (GAP-C02); shipped and closed (AB#579/698). The bundle's Open Items register is stale here.
2. **Overhead-ratio economics** (AB#556/709/711), **memory-attribution bench instrument** (AB#745), **section-13.5 adversarial fixtures D01-D03** (AB#565) — shipped; the bundle doesn't know about them. They satisfy the spirit of items 22/34 partially.
3. **Comms/Telegram channel routing + durable resume of channelId** (AB#726-731/744) — real capability the spec never mentions.
4. **Two parallel eval stacks**: repo `tools/bench` + `aqueen-eval` (PowerShell/Python) vs the bundle's `aqueen_ledger`/gate0 Python package. Same thesis, different code. Must be reconciled or explicitly bridged (polyglot rule SPEC-SYS-04 says this split is intended — but the repo side has no envelope bridge, SPEC-SYS-08). |
5. **ADR numbering collision**: repo ADR-0015 (TariffHawk-death reframe) vs bundle ADR-015 (GATE-A closure) are *different documents with the same number* — and a third claimant exists on branch `feature/AB756-bundle-critic-spine` (d92d8a6, "L2 judge emits score not verdict"). Resolve at adoption (AB#765). _Resolved at adoption (AB#765): bundle ADR-015 was renumbered **ADR-0018** (`02_gate_documents/ADR-0018_GATE-A_closure.md`); repo ADR-0016/0017 were already taken. The repo-internal 0015 pair (reframe vs L2-judge, both on main) is out of scope for this edit; see `../ADOPTION.md`._
6. **Unpushed branch implementations (found 2026-07-21 sweep, now backup-pushed to origin):** `feature/AB756-bundle-critic-spine` implements AB#753 (CAS store + contract freeze), AB#754 (HMAC hash-chain), AB#751, AB#749/750 — decision-gated on AB#756; `feature/AB755-gateway-resilience` implements the AB#755 near edge. The §1 matrix rows for these stay "missing on origin/main" deliberately — the branches must be rebased + reviewed before they count.

## 3. Deliberately NOT tasked (gate discipline — audit "paused" is a verdict)

- **M2 vault/CQRS/scoping/tenant build** — blocked by GATE 0 per SPEC-SYS-09. Tasking it now would violate the spec's own gate ladder.
- **M3 Talent app** (all SPEC-M3-*) — blocked by M1+M2+GATE T.
- **Councils/ACP (SPEC-M1-07), evolution analyzer (SPEC-M1-17), blackboard (GAP-B04), Gateway v2 spec doc** — post-GATE-A tier per bundle; existing phase-gated tasks (AB#750/752/755) already hold the near edge.
- **API auth on RunsController** — real gap, but local-only research artifact per ADR-0015; record here, task only when exposure changes.

## 4. Spec-internal defects to fix at adoption (from ambiguity audit A1–A14)

Highest-impact: duplicate Open-Item IDs 30–33 (two different sets); register size claimed as 27/29/45 in three places; M1 §1/§2.2 still mark docs 06/07 as "TODO spec" though they exist; M3 §5 pins a remote STT API while D-STT-1 bans remote STT (fixed at adoption; vendor named in `../ADOPTION.md` row 4); GATE-0 "PASS" wording overstates protocol completion; `attribute()` signature drift between M2 §3 and GATE0 protocol §3; Rule-of-Two check assigned to the compiler by M1 §6.1 but absent from the compiler's own spec (doc 06 §3–4). Full list in the tracking task.

## 5. Actions taken (this analysis)

**New tasks (parent AB#567, tag `gap-v8`):**
1. **AB#764** — Complete true GATE 0 (real local judge + full A/B/C fixtures + 48h protocol run) — P1, unblocks M2. (Sprint W30)
2. **AB#765** — Adopt v8.0 bundle into AQueenApp repo canon + reconcile defects §4 + ADR renumber + bundle relocation out of HealthCare docs. (Sprint W30)
3. **AB#766** — Wire ContractCompiler into the live run path per spec doc 06 — P2. (Sprint W31)
4. **AB#767** — Enforce declarative contract fields in the runtime loop (progress_guard, risk_class, checkpoint_policy, idempotency_required_for, evidence_required; claim-then-stall flag) — P2. (Sprint W31)
5. **AB#768** — Action Authorizer: deterministic reference monitor pre-dispatch (SPEC-M1-31, D-AUTH follow-ups noted) — P2, security floor, phase-gated.

**Updated with spec cross-refs:** AB#746 (recall path ← SPEC-M2-06/07, D-M2-3 token cap), AB#563 (← doc 07 full protocol), AB#754 (← SPEC-M1-16/19 + D-LOG-1..3), AB#755 (← SPEC-M1-12 reqs 1–8 + D-GW-1/2 + D-QUANT-1..3), AB#564 (← SPEC-M1-28/29/30 Rule of Two/taint/egress).
