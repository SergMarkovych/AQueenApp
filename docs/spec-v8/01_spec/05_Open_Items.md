# AQueen — Open Items (carried into MASTER v7)

D-01 is RESOLVED: one system, three modules (M1 engine / M2 knowledge / M3 talent app). Remaining items, in execution order:

## Immediate (Tier 0)
1. **Record the spent GATE-A/ADR-0012 gate** as an explicit event (deadline 2026-07-02 passed; honesty-primary result stands as the baseline).
2. **GATE 0 — attribution dry-run (48h):** assemble methodology from public failure-attribution benchmarks; PASS required before M2 build and ACP ablations.
3. **Powered gold set (n>=50):** retire the n=7 set from any kappa claim.
   _Status at repo adoption (2026-10-20, AB#765): the repo is ahead here, but the item is only half closed. **Gold set: DONE.** The labeling infrastructure shipped under AB#579 (closed 2026-06-26), and 631 distinct facts-judgeable gold cases were mined from real run-trees under AB#698. The n=7 set is retired. **κ ≥ 0.8: NOT MET.** At full n=631 the LLM-judge labeller (qwen2.5:14b) scored κ = 0.087 diff-blind and κ = −0.007 diff-aware, so it is refuted as a gold oracle. AB#698 remains open, pending an owner decision among three options: a frontier judge, human-labelled gold, or replacing κ-vs-floor with a false-completion catch-rate metric._

## Spine-completing specs (Tier 1)
4. Intent -> Contract compiler spec (ambiguity detection, refusal, round-trip test).
5. Human Gate protocol spec (queue, semantics, timeout=reject, SLA metric).
6. Termination/progress formal semantics (ledger-observable no-progress definition).

## ACP preconditions (Tier 2, blocks GATE C)
7. Council threat model (prompt injection via evidence bundles; injection fixtures in B-category).
8. HMAC key management + tamper boundary (external checkpoint anchoring).
9. Local scorer bake-off (>=3 local models AS SCORERS; heterogeneity feasibility; constrained decoding confirmed).
10. Model Gateway v2 spec (ACP dispatch, liveness events, model-file identity, VRAM scheduling).

## M2 (Tier 3, after GATE 0)
11. Measure latency/token budgets; pick borrowed engine; engine-swap test.
12. Config management note (K, sigma_max, thresholds as ledger-evented config).

## Post-GATE A organs (Tier 4)
13. Blackboard handoff protocol (claim, at-most-one-winner).
14. Evolution analyzer spec.
15. Queen Intent Charter; King council implementation plan (spec exists in ACP).
16. Identity-layer records (capability manifest, lineage); Process-layer assembly doc.

## M3 (gated on M1+M2+GATE T)
17. Person-graph schema revalidation against M2 provenance.
18. Multi-tenancy isolation design.
19. Buyer-validation experiment execution; compliance gate; crypto-erasure design.

## Ops/hygiene (Tier 5)
20. Local-first ops runbook (backup, CAS compaction, crash-mid-append drill).
21. Observability spec for the Python spine; rubric-inflation metric; clock rule adoption.
22. Benchmark upgrades: environment-state ground truth in B-fixtures; pass^k regression attribution; pre-registered ACP ablation comparators.

## New surface created by v7.1/v7.2 (items 23-27)
23. **Extraction verification rubric** — what L1 checks for an extraction task (char_span byte-match vs CAS source is the deterministic core); L2 rubric for basis-label correctness.
24. **Entity-resolution threshold calibration** — method to set the auto-merge similarity threshold (M2 par.9.3); borderline band definition; measured on a labeled merge set.
25. **Embedding model bake-off** — selection protocol for the pinned local embedding model (recall@k on scope corpora, latency, hash-pinned like judges).
26. **Vault file format** — markdown frontmatter schema for claims (claim_id, provenance, validity windows, scope) so the vault is machine-parseable and diffable.
27. **Scope migration procedure** — deliberate move of claims between scopes (re-write with new provenance carrying origin_scope; tombstone at source; tenant scopes non-migratable).

## Status updates
- Items 4, 5, 6 (Tier 1 specs): **DONE** — see 06/07/08 spec files in this bundle.
- Item 1 (gate closure): **DONE** — ADR-015 written, ledger event pending owner append. _(Adoption note, AB#765: bundle ADR-015 is renumbered **ADR-0018** in repo canon (`../02_gate_documents/ADR-0018_GATE-A_closure.md`); its ledger event was appended 2026-07-20, event `gate-72e080c878ab`.)_
- Item 2 (GATE 0): protocol **DONE**, execution pending (harness build = Block 1). _(Adoption note, AB#765: the true GATE 0 ran under AB#764, closed 2026-07-21. Result: PASS against the pre-registered bars, 48/48 attributed with 0 cross-class and 0 inconclusive. The PASS is mechanical and has caveats: the fixture pool was descoped to the protocol minimum, the 48h window was compressed, and the attribution matrix is analytic, not empirical. See repo `tools/gate0/GATE0-CLOSE.md`.)_

## v7.4 updates (quality-gates bundle registered)
- M1 par.7 added: aqueen-verifier (code L1, 12/12) and doc-auditor (prose L1.5 pre-gate, 8/8) registered BUILT; STOP catalog + verification precedence now canon.
- Item 7 (council threat model): doc-auditor recorded as mitigation #0 for prose-evidence injection; full threat model still required.
- New item 28: **wire aqueen-verifier to live git** (4 substitutions listed in M1 par.7.1) — turns simulation into the live L1 gate; then map its output onto the Critic-Ledger adapter DUALGATE_SCHEMA (l1.checks[] with hard=true for STOP/scope/tests).
- New item 29: **doc-auditor threshold as ledger-evented config** (pass line between 4.6 and 7.2; recommend 6.0 initial) + rubric_version pinning; recalibrate on each corpus growth.

## v7.5 additions (community-practice alignment, see 10_Community_Practice_Alignment.md)
_Renumbered at repo adoption (AB#765): these four were originally numbered 30–33, colliding with the four "v7.5 updates" items below that also used 30–33. The v7.5-updates set keeps 30–33 because later passes cite it (Item 30 = Action Authorizer); this set moves to 46–49, the next free IDs._
46. Council threat model: use OWASP Agentic Top 10 as checklist skeleton; include MCP tool-description injection.
47. Build the judge recalibration job (gold-set re-score, kappa drift alarm, ledger-evented) — required before GATE C.
48. Implement taint propagation (tainted flag in ledger provenance; verifier blocks tainted side-effect params without gate approval) + Rule of Two check in compiler and verifier.
49. Migrate M2 edge schema to bi-temporal (valid + transaction time) before first engine integration.

## v7.5 updates (community research folded in — doc 10)
- New item 30: **Action Authorizer spec + implementation** (pre-dispatch reference monitor; reuse verifier rules; ledger-evented decisions; capability tokens with TTL; anti-rollback rule). Priority: with GATE 0 conversion.
- New item 31: **Replay-safety acceptance suite** for the .NET substrate (no-wall-clock, versioning, idempotency-key audit) — refines D-05.
- New item 32: **OS-level sandbox enforcement + subprocess-escape test** for Class-X (was app-level assumption).
- New item 33: **GCG-suffix + backdoored-judge fixtures** added to the B-category injection set (threat model, extends item 7); anomaly screen on judge-bound evidence.
- Item 16 (capability manifest): adopt A2A **Agent Card** format (signed, declared capabilities) instead of bespoke schema.
- Item 25 note: M2 engine choice re-ordered — files+vector+BM25 default, graph gated (doc 10, D-M2-1).

## v7.6 updates (research pass II — doc 11)
- New item 34: **contamination protocol** — fixture text never leaves the machine; local traces; leak = retire fixture (D-EVAL-1).
- New item 35: **blackboard acceptance fixtures** — concurrent-write (CAS/version field) + infinite-loop (completion flag, max-iteration) tests join Item 13's spec (D-ORCH-2).
- New item 36: **two-phase judge generation** in Gateway v2 — free reasoning then grammar-constrained scorecard; per-provider mechanism pinned (Ollama json-schema / llama.cpp GBNF / vLLM guided_json) (D-GW-1/2).
- New item 37: **GATE T concrete checklist** — Annex VI self-assessment (Arts 9-15), Art 27 FRIA, LL144 independent audit on real data + public summary + 10-day notice + opt-out, disclosure templates, log-retention standard (D-M3-1). HARD DATE: EU high-risk obligations enforceable 2026-08-02.
- New item 38: **impact-ratio metric in M3 from day one** — deterministic ranking makes four-fifths-rule computation exact; ship it as a metric, not an audit scramble (D-M3-3).
- Rules adopted without new items: pairwise judging banned in the Critic (D-EVAL-2); CI mandatory on every reported metric (D-EVAL-3); subagent handoffs schema-bound + rolling-summary supervisor context (D-ORCH-3).

## v7.7 updates (research pass III — doc 12)
- New item 39: **analyzer output taxonomy + skill admission gate** — three proposal kinds (rule / skill / guardrail), each with a falsifiable acceptance test; prospective benchmark validation REQUIRED before Human Gate approval (D-EVO-1/2). Folds into Item 14's spec.
- New item 40: **witness anchoring + DSSE checkpoints** — Merkle root pushed to external witness (git remote default, Rekor optional) on a configured interval; checkpoints in DSSE envelope; inclusion-proof API as the external audit surface (D-LOG-1/2/3). Closes Item 8's design.
- New item 41: **observability spec pinned** — gen_ai.* semconv version pinned in config; content-in-events only; traces join the ledger via contract_id+seq (D-OBS-1/2/3). Closes Item 21's design.
- New item 42: **Colorado SB 26-189** (effective 2027-01-01) added to GATE T regulatory list (D-LOG-4).
- Watchlist: CHAP joins AG-UI for Human Gate v2 (no commitment).

## v7.8 updates (research pass IV — doc 13)
- Spec 06 (intent compiler) gains: **EARS notation** for acceptance-criteria authoring (D-SDD-1); constitution generated from canon when running under Spec Kit scaffolding (D-SDD-2); AQueen positioned spec-anchored (D-SDD-3).
- New item 43: **Task Contract <-> Spec Kit adapter** (spec.md/plan.md/tasks.md mechanical mapping) so AQueen can govern Spec-Kit-driven runs (D-SDD-4).
- New item 44: **cascade routing discipline in Gateway v2** — risk-class thresholds + sigma_max tuned on held-out benchmark measuring false-completion AND cost; metric = cost-per-verified-completion; local KV-prefix caching for shared rubric across K judges (D-ROUTE-1/2/3).
- Item 24 **RESOLVED as design**: three-tier merge cascade (rules -> embeddings -> LLM-proposes), community-detection clustering (never transitive closure), auditable merge evidence; thresholds from a labeled merge set (D-ER-1/2/3). Implementation remains with M2 build.

## v7.9 updates (research pass V — doc 14)
- Item 26 **RESOLVED as design**: vault = filesystem-as-memory — one markdown file per claim/skill with YAML frontmatter (claim_id, scope, provenance, validity, basis), per-scope INDEX.md capped at 200 lines; AGENTS.md-compatible projection generated from canon, CLAUDE.md symlink (D-CTX-1/4).
- Item 30 refined: capability tokens adopt the OAuth-shaped tuple with audience binding (local RFC 8707 equivalent); identity-intersection rule added to the Authorizer; JIT consent = gate item kind contract_checkpoint (D-AUTH-1/2/3).
- New item 45: **context budget lint** — always-loaded artifacts tracked against ~150-instruction budget; critical-rules-first ordering is part of acceptance (D-CTX-3).
- New rule (no item): auto-generated context/skill files BANNED — evolution artifacts respond to ledger-evidenced observations only (ETH negative-returns result; D-CTX-2).
- GATE T addition: remote KB surface must be an MCP OAuth 2.1 resource server per the 2026-07-28 spec (RFC 9728 + 8707); static keys banned (D-AUTH-4). Watchlist: Web Bot Auth, SPIFFE (activate on remote execution only).

## v8.0 updates (research pass VI — FINAL, doc 15)
- Item 18 **RESOLVED as design**: tenant walls enforced by Postgres RLS + transaction-scoped signed tenant context; cross-tenant leak fixtures as MEMORY-class faults; pooled-first with documented tiering path (D-TEN-1/2/3).
- Scorer bake-off (gap E01) gains hard rules: judges at **Q8_0 minimum**; (model, quant) measured as a pair against gold scorecards; sub-7B at sub-Q8 disqualified by default (D-QUANT-1/2/3).
- M3 capture spec seeded: local STT stack pinned (whisper.cpp/faster-whisper + pyannote-class diarization, hash-pinned models); **transcripts basis=asr_derived, never ground truth** — audio is the artifact, claims keep (audio_ref, offset) provenance; low-confidence/multi-speaker segments suspect -> Human Gate; diarization-error injector joins GATE 0 family at M3 build (D-STT-1/2/3).
- RESEARCH PROGRAM CLOSED. Register: 49 items (IDs 1–49; originally claimed as 45 because IDs 30–33 were used twice — renumbered at adoption, AB#765); 24/26/30/18 research-resolved. All remaining items are empirical or build-time.
