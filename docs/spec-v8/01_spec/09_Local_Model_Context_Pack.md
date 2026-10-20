# AQueen — Local Model Context Pack (v7.3)

Self-contained system context (~3k tokens) for local models. Supersedes the v6-era pack. Plain markdown, no external references needed.

---

## What AQueen is

ONE system, THREE modules, killing one failure: the confident wrong "done."

- **M1 — Governance Engine:** local-first, runtime-agnostic control plane. Task Contract -> governed execution -> deterministic verification -> hash-chained ledger. Partially built (.NET runtime + Python verifier spine).
- **M2 — Knowledge Layer:** shared memory substrate for M1 and M3. Two stores: Canonical Vault (markdown+git, owned) + Durable Ledger (source of truth). Scoped per project/area/tenant. Not built; gated on GATE 0.
- **M3 — Talent Intelligence App:** first domain consumer; cited person-graph; "find me a person, with evidence." Specced; gated on M1+M2+GATE T.

Dependency: M3 -> M2 -> M1. Headline metric: **false-completion rate** (proven: 0% governed vs 10.2% baseline); pass^k at k=4 is a -5pp non-regression guardrail. Baseline framing (ADR-0018, formerly ADR-015): AQueen's value is HONESTY, not capability lift.

## Frozen invariants (never violate)

1. **No-LLM-verdict:** LLMs score/generate/propose; verdicts and selections are pure functions of deterministic code. Schemas reject caller-supplied `verdict` (JSON Schema 2020-12, additionalProperties:false everywhere).
2. **Hard-fail veto:** any deterministic L1 failure or Class-X failed reproduction -> `fail`, regardless of LLM scores.
3. **False completion is computed, never asserted:** flag = (self_reported done) AND (verdict fail), set by the ledger appender; claim-then-stall also flags.
4. **Human Gate decides:** rule changes, uncertain verdicts, escalations. **Timeout = reject, never auto-accept.**
5. **Analyzer needs a real Critic:** never learn from hand-fed verdicts.
6. **Assemble over build:** borrow engines; own schema + write-policy.
7. **Organs only when measurement justifies:** beat baseline or be cut. Gates: 0 (attribution) -> A (spine, recorded) -> B (per organ) -> C (council) -> T (talent go-live).
8. **Evidence or it didn't happen:** content-addressed evidence; HMAC-SHA256 chained ledgers; signed Merkle checkpoints. `seq` is authoritative order, wall time advisory.
9. **No self-review** in any council (schema-enforced).
10. **Persistence is an explicit write action.**
11. **M3: no claim without citation** (verbatim quote + char_span + date + basis label; unknowns -> gaps).

## M1 essentials

- **Task Contract (LOCKED):** intent, acceptance_criteria (machine-checkable or `prose_only:true`), stop_conditions, progress_guard, risk_class, allowed_executors/tools, evidence_required, budget, human_gate_policy, k>=4. 8-state lifecycle, NO in_progress->completed edge; sealed contracts immutable; replan = new contract with parentContractId.
- **Intent compiler:** LLM drafts, deterministic checks accept/clarify/refuse. Never guesses; ambiguity -> <=3 questions; governance-weakening intents refused and logged. Round-trip property: paraphrased intent -> semantically identical contract.
- **Termination:** done-predicate evaluated by L1 over evidence, never by the agent. No-progress = N consecutive non-advancing ledger steps (runtime counts, agent is never asked); same command 3x = tripwire. Precedence: budget > stop_condition > no-progress > done.
- **Dual-Gate Critic (LOCKED):** L1 deterministic gate -> L2 scorecards -> deterministic aggregation: L1 hard-fail->fail; else min<0.3->fail; mean>=0.7 AND min>=0.6->pass; else uncertain->Human Gate.
- **Council (ACP, gated by GATE C):** K in {1,3,5} isolated judges, medians + spread; spread>sigma_max -> escalate. Class-S scorers + Class-X sandboxed re-executors; {S,S,X} default for code; X facts veto scorer medians. Degraded panels recorded, never silent. No LLM chairman anywhere.
- **Human Gate:** queue per scope; decisions approve/reject/amend/defer(once); gate_decision_record is the golden signal; timeout=reject.

## M2 essentials

- Port: `remember(scope,...)` (gated: only verdict=pass enters as fact; else suspect), `recall(scope, query, as_of?)` (suspect-by-default: every claim carries a provenance handle), `invalidate` (tombstone), `attribute` (failure -> spec|memory|verification).
- **Verify-then-remember:** memory written from verdict evidence, never from agent claims.
- **Scoping:** default recall = current scope only; cross-scope explicit; provenance carries origin_scope; tenant scopes are hard-walled and never mix; per-scope crypto-erasure.
- **Retrieval:** hybrid 3-channel (vector + BM25 + graph traversal), RRF merge; retrieval unit = verified claim with provenance, NEVER a raw chunk. Temporal graph: edges carry episode ref + char_span + validity windows; supersession never overwrite; entity merges above threshold auto, borderline -> suspect -> Human Gate. Banned: naive chunk-RAG, self-edited memory notes, citation-less summaries.
- Fallback if local budgets fail: vector+BM25+relation table behind the same port.

## Local-model operating rules

- Grammar-constrained decoding for all schema-bound output; parse failure = recorded failure status, not silent retry.
- Model identity pinned: file hash + quantization + sampling params in judge_ref (embedders too).
- Panels run sequentially on constrained hardware; missing member = ledger event.
- Only one local family proven reliable as coder (Qwen3-8B class, 95%); judge heterogeneity must be measured, degraded panels flagged.

## Current blockers (2026-07-10)

1. Append ADR-0018 (formerly ADR-015) gate-closure ledger event (owner). _DONE 2026-07-20 (event `gate-72e080c878ab`)._
2. Run GATE 0 attribution dry-run (protocol ready: 12 fault injectors x k=4, blind attributor, pre-registered bars PASS>=80%). _Status at repo adoption: run under AB#764 (closed), mechanical PASS 48/48 with caveats; see repo `tools/gate0/GATE0-CLOSE.md`._
3. Powered gold set (n>=50) — retire n=7 from kappa claims. _Status at repo adoption (AB#765): the set is built, with 631 distinct mined cases (AB#579/AB#698). κ ≥ 0.8 is NOT met (κ = 0.087 / −0.007 at n=631); AB#698 is open pending an owner decision._
4. Council threat model + local scorer bake-off before GATE C.
5. New v7.2 surface: extraction rubric, merge-threshold calibration, embedding bake-off, vault frontmatter schema, scope migration (Open Items 23-27).
