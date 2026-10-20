# AQueen — Community Landscape 2026, Part III (v7.7)

Status: Canon annex · Researched 2026-07-10 · Third pass: self-improving agents (Evolution layer), observability standards, tamper-evident audit logging, human-agent protocols. Sources inline.

---

## 1. Self-improving agents & skill libraries (affects Evolution layer / analyzer spec — Item 14)

**What the community found:**
- The dominant self-improvement substrate is the **skill library** (Voyager lineage, 2023): verified executable skills stored with embeddings, retrieved by relevance, composed into new skills — capability compounds without weight updates. The 2026 wave extends it: Trace2Skill (trajectory lessons -> transferable skill documents via hierarchical consolidation), SkillOS (repository-level curation where earlier edits are rewarded by their effect on later tasks), Memento-Skills (skill files as persistent memory evolved by read-write reflection), dual-track distillation (skills from successes, guardrails from failures).
- The sharpest admission rule in the field (HDSO, arXiv 2606.22330): **a skill is not accepted because it sounds plausible, but because a falsifiable hypothesis survives prospective validation.** This is AQueen's gate philosophy, independently rediscovered for skill admission.
- Reflexion-style free-text "lessons in context" are the weakest form (no structured retrieval, no validation); rule-distillation (Meta-Reflexion) is the closest analogue to procedural memory.

**Deltas adopted:**
- D-EVO-1: the Evolution analyzer's output taxonomy is fixed as THREE artifact kinds, all proposals: (a) `rule_change_proposal` (existing), (b) **skill_proposal** — a SKILL.md-style document distilled from successful verified trajectories, and (c) **guardrail_proposal** — a STOP/check addition distilled from failures. Dual-track by design.
- D-EVO-2: **skill admission gate** (the HDSO rule, operationalized): every skill/guardrail proposal ships with a falsifiable acceptance test; admission requires prospective validation — the proposal must improve (or not regress) its target fixture class on the private benchmark BEFORE the Human Gate can approve it. "Sounds plausible" is not admissible evidence.
- D-EVO-3: admitted skills are versioned files in the Canonical Vault (scope-tagged), retrieved via the M2 port like any claim — with provenance pointing to the trajectories they were distilled from. A skill with broken provenance is suspect like any other memory.

## 2. Observability standard (closes Item 21's open design)

**What the community found:**
- OTel **GenAI semantic conventions** are the converged standard (contributors: Amazon, Elastic, Google, IBM, Microsoft, Traceloop et al.); as of v1.41 the spec covers LLM client spans, agent/workflow/tool spans, events, and token/latency metrics — **but nearly all gen_ai.* attributes carry Development stability badges, so names can change without a major version bump.**
- Documented anti-pattern: **full prompt text in span attributes** (always indexed, size-limited, PII-exposing). The conventions put content in span EVENTS, which can be filtered or dropped at the Collector without touching application code.
- An MCP tracing layer is emerging alongside.

**Deltas adopted:**
- D-OBS-1: the Python-spine observability spec (Item 21) adopts gen_ai.* conventions with the **semconv version PINNED in config** (schema-drift protection, same logic as model-file pinning); attribute renames are a config change, ledger-evented.
- D-OBS-2: content-in-events rule adopted: prompts/completions never in attributes; span events only, filterable locally. Local-first OTLP backend; nothing leaves the machine (composes with the D-EVAL-1 contamination protocol).
- D-OBS-3: spans carry `contract_id` + `seq` so every trace joins the ledger — traces are a read-model of the ledger's execution facts, never a second source of truth.

## 3. Tamper-evident logging — the ledger joins a standards family (closes Item 8's design; strengthens D-D02)

**What the community found:**
- The pattern AQueen hand-built is a named, standardized family: **Certificate-Transparency-style append-only Merkle logs** (RFC 6962) — inclusion proofs are O(log n) (~3 KB of proof for 80M events, Crosby & Wallach), consistency proofs guarantee the log has not forked; the same structure runs CT, Go module mirrors (Trillian), and Sigstore's Rekor.
- **External witness anchoring** is the standard answer to the same-host-compromise question (our GAP-D02): publish the tail hash / Merkle root to an external system on a schedule (git remote, third-party notary, public transparency log); a gateway that rewrites history cannot rewrite the witness; the publication interval bounds the undetectable-alteration window.
- **DSSE envelopes** (Sigstore / in-toto) are the standard signed-statement format; SCITT profiles exist for transparency receipts. The CHAP draft (Collaborative Human-Agent Protocol, arXiv 2606.09751) explicitly recommends profiling existing transparency infrastructure rather than inventing new primitives — and supports opaque artifact refs, content hashes, retention/redaction markers (independently validating the crypto-erasure design in Tier 5.2).
- Regulatory tailwind: Colorado SB 26-189 (effective 2027-01-01) requires deployers of consequential-decision AI to produce records showing the AI's actions AND the deployer's control over them — the ledger + gate decisions are exactly that artifact.

**Deltas adopted:**
- D-LOG-1: **witness anchoring formalized** (closes Item 8's open design): the signed Merkle checkpoint root is pushed on a schedule to at least one external witness — a git remote by default; optionally Sigstore Rekor when public attestation is wanted. Publication interval is config (default: per session end + daily); the interval is documented as the tamper-detection bound.
- D-LOG-2: checkpoints move to **DSSE envelope** format (standards-compatible signing; keeps existing HMAC chain as in-process integrity — two layers, per the GAP-D02 boundary note).
- D-LOG-3: the **inclusion-proof API** becomes the ledger's external audit surface: any party holding a witnessed root can verify a specific event's presence with O(log n) proof, without receiving the log. This is the M3 compliance answer to "reconstruct how a candidate was evaluated" without disclosing other candidates.
- D-LOG-4: Colorado SB 26-189 (2027-01-01) added to the GATE T regulatory list alongside EU AI Act / LL144 / Illinois / Colorado SB 205.

## 4. Human-agent protocols (Human Gate v2 watchlist)

CHAP (draft v0.2) is the first protocol attempt at exactly the Human Gate's problem: evidence-logged human-agent collaboration with signed evidence chains and SCITT-backed audit receipts. Early, not adopted — added to the same watch list as AG-UI (D-PROTO-3). The Human Gate CLI's queue-as-ledger-read-model design is forward-compatible with both.

## 5. Net effect

Third pass, same verdict: nothing overturned. The Evolution layer gains its missing admission discipline (falsifiable-skill gate), the ledger graduates from hand-built to standards-aligned (CT-family + DSSE + witness anchoring), observability gets a pinned standard, and a fourth regulation joins GATE T.
