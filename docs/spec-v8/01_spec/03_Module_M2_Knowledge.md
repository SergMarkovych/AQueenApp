# AQueen M2 — Knowledge Layer Specification (v7.3)

Status: Canon draft · Build is gated on **GATE 0** (48-hour attribution dry-run must PASS first — if the benchmark cannot attribute a false completion to a memory error, this module cannot prove it earns its cost). _GATE 0 status at repo adoption (2026-10-20, AB#765): PASS (mechanical, with caveats) under AB#764; see repo `tools/gate0/GATE0-CLOSE.md`._

---

## 1. Purpose

A cross-cutting memory/evidence substrate serving M1 (engine) and M3 (talent app). It exists to prevent one failure: **serving a stale or unverified fact as truth** — the memory-side twin of false-completion.

## 2. Architecture: two stores (DECIDED)

**Store 1 — Canonical Vault (owned):** plain markdown files + git as the human-auditable canon; a local semantic index over it for retrieval. The vault is the source of durable, verified knowledge. Local-first, zero external API calls required.

**Store 2 — Durable Ledger (owned, already LOCKED in M1):** the append-only event stream is the source of truth for *what happened*. The vault never contradicts the ledger; on conflict, the ledger wins.

**Borrowed engine (assemble-over-build):** the transient retrieval/graph engine (candidates evaluated: Graphiti, MemPalace, Mem0, Zep, Letta, Cognee, LangMem) is swappable behind the port. Schema + write-policy are owned; the engine is a commodity. Engine-swap test is part of acceptance.

**Pattern:** CQRS — writes go through the gated write path into vault+ledger; read-models (semantic index, graph) are derived and rebuildable from the ledger.

## 3. The Evidence Memory port (the only interface)

- `remember(evidence_ref, claims[], provenance)` — **gated writes:** only artifacts with verdict=pass may be written as facts; anything else is stored as `suspect` episodes. Every claim carries provenance: run-id, tool-output hash, approval-id, gate-state.
- `recall(query, as_of?)` — **suspect-by-default reads:** every returned claim carries a provenance handle; the caller (an Ant, the Critic, M3) can verify it against the ledger before relying on it. Temporal validity: `as_of` returns what was believed at that time.
- `invalidate(claim_id, reason)` — tombstone; append-only; never physical delete.
- `attribute(bundle, ledger_facts) → {source: spec|memory|verification|inconclusive, confidence, evidence[], route}` — returns the failure source class for benchmark attribution. `bundle` is the run bundle as observed, after injection. `ledger_facts` are the ledger-side facts. The function never sees ground truth. `inconclusive` sets `route: "human_gate"`. This signature matches the reference implementation (repo `tools/gate0/gate0/attributor.py:15`) and the GATE 0 protocol §3.

**Verify-then-remember ordering:** verification precedes persistence, always. Memory is written *after* the Dual-Gate verdict, from the verdict's evidence — never from an agent's claim.

## 4. Memory taxonomy

- **Episodic:** run transcripts, tool outputs (ledger + CAS already store these; the layer indexes them).
- **Semantic:** verified claims in the vault with provenance.
- **Procedural:** "how we do X" rules — deferred until Evolution analyzer produces rule-change proposals worth persisting (open unknown: needed now vs Phase 3).

## 5. Open unknowns (measured, not argued)

Record answers as config, not prose:
- Per-step latency budget for an Ant; does graph traversal (50–150ms class) fit?
- Token footprint of episodic retrieval on local models (Graphiti reputed heavy).
- Does the borrowed engine's provenance model express the evidence schema natively, or must it be wrapped?
- Self-hosted ops cost (Neo4j/FalkorDB class) vs file-based engines.

## 6. Risks and mitigations

| Risk | Mitigation |
|---|---|
| Memory corruption → false success (the cardinal risk) | Gated writes; suspect-by-default reads; verify-then-remember |
| Stale-fact retrieval (vector rot) | Temporal validity windows; tombstones; provenance verification |
| Engine abandonment/relicensing (Zep CE precedent) | Port isolation; owned schema; engine-swap test |
| Latency makes governed path lose to baseline | GATE-measured budgets; layer is cut if it fails its gate |
| Black-box component destroys auditability | Vault is plain markdown+git; read-models rebuildable from ledger |

## 7. Acceptance (the layer's own gate)

The layer ships only if, on the benchmark: false-completion rate does not regress, at least one fixture class demonstrably improves via recall, latency budget holds, and `attribute()` correctly classifies injected memory-fault fixtures.

## 8. Scoping — separated KBs per project / area / tenant

Every knowledge operation is scoped. A **scope** is a named partition: a project (`aqueen`, `tariffhawk`), an area (`talent-network`), or an M3 tenant.

### 8.1 Port changes

All four port operations take a scope:

```
remember(scope, evidence_ref, claims[], provenance)
recall(scope | scopes[], query, as_of?) -> {claims[], provenance_handles[]}
invalidate(scope, claim_id, reason)
attribute(scope, failure_ref)
```

The bridge envelope (MASTER §3.3) carries a mandatory `scope` field; an event without a scope fails schema validation.

### 8.2 Isolation models (hybrid is canon)

| Scope class | Isolation | Implementation |
|---|---|---|
| **Owner scopes** (own projects/areas) | **Soft** | One ledger; `scope` field filters reads; vault = one folder per scope (`vault/<scope>/`); engine namespace per scope |
| **Tenant scopes** (M3 customers) | **Hard** | Separate vault repo + separate ledger + separate engine namespace per tenant; no shared read path exists |

### 8.3 Scoping rules (frozen)

1. **Default recall = current scope only.** Cross-scope reads require an explicit `scopes[]` list — never implicit.
2. **Provenance never crosses scopes silently.** A claim recalled into scope A that originated in scope B carries `origin_scope: B` in its provenance handle.
3. **Writes are single-scope.** `remember` targets exactly one scope; the same fact needed in two scopes is written twice, each with its own provenance.
4. **Tenant scopes never appear in a `scopes[]` list together** with any other scope (hard wall, enforced at the port).
5. **Read-models are per-scope and rebuildable** from the ledger filtered by scope — deleting a scope's read-model loses nothing.
6. **Crypto-erasure is per-scope-capable:** payload encryption keys are keyed by (scope, payload); dropping a tenant's keys erases the tenant while chain integrity holds.

### 8.4 Acceptance additions

Scope tests join the layer's gate (§7): a cross-scope leak fixture (claim written in scope A must not be recallable from scope B without explicit `scopes:[A]`), and a tenant-wall fixture (any port call mixing a tenant scope with another scope must be rejected).

## 9. Retrieval & Graph Construction (v7.2)

### 9.1 What we do NOT use

- **Naive chunk-and-embed RAG** — retrieval unit = anonymous text chunk, no provenance, stale silently. This is the memory-side false completion; banned.
- **LLM-self-edited memory notes as ground truth** (Letta-style) — documented corruption risk; agents propose, they never commit (invariant 10).
- **Community-summary GraphRAG** (global summaries) — breaks citation-first (a summary has no char_span); revisit only for area-level overviews, and any summary is a derived artifact, never a citable fact.

### 9.2 Retrieval: hybrid, three channels

`recall(scope, query, as_of?)` fans out to three channels and merges:

1. **Vector** — local embedding model + pgvector (or file index); catches paraphrase.
2. **Keyword/BM25** — exact names, IDs, error strings, terms local embeddings miss.
3. **Graph traversal** — entity -> edges -> connected claims; the connectivity channel.

Merge: reciprocal-rank fusion; deduplicate by claim_id. **The retrieval unit is a verified claim with a provenance handle** — never a raw chunk. `as_of` filters by temporal validity across all three channels.

### 9.3 The graph: temporal knowledge graph (Graphiti-class, borrowed behind the port)

- **Nodes:** entities (people, projects, components, decisions, artifacts). **Edges:** typed relations, each carrying: origin episode ref, char_span citation, basis label, `valid_from`/`valid_to`, scope, origin_scope.
- **Temporal supersession, never overwrite:** a new fact closes the old edge's validity window and opens its own; both remain queryable via `as_of`.
- **Entity resolution** ("Ivan" = "I. Petrov" = "the RAG guy from the Kyiv meetup") is the single highest-leverage quality factor for connectedness. Resolution merges are *proposals*: auto-merge only above a deterministic similarity threshold; borderline merges are `suspect` and routed to Human Gate on first load-bearing use. A wrong merge is a MEMORY-class fault (see GATE 0 injector MEMORY-ii).

### 9.4 Ingestion pipeline (write path)

```
raw episode (transcript/doc/run output) -> CAS (kept forever, episodic)
  -> extraction: citation-first (verbatim quote + char_span + date + basis label; unknowns -> gaps)
  -> Dual-Gate verification of the extraction
  -> remember(scope, ...)          # only verdict=pass enters as fact; else stored suspect
  -> graph update (entities + edges + validity windows)
```

Semantic memory is *distilled* from episodic memory and always traceable back to it. The graph is a CQRS read-model: rebuildable from ledger+CAS at any time (so improved extraction can re-derive a better graph without losing anything).

### 9.5 Budgets and fallback (measured at GATE 0 / layer gate, recorded as config)

- Graph traversal budget: target <= 150 ms per recall on local hardware; token footprint of returned context measured per fixture class.
- Embedding model: local-only (no external API), pinned by file hash like any judge (`model identity` rule, M1 Gateway v2 §7).
- **Fallback if budgets fail:** vector+BM25 plus a lightweight relation table (SQLite: subject, relation, object, episode_ref, validity) — less connected, still citation-true. The port contract does not change; only the engine behind it.

### 9.6 Acceptance additions (join §7/§8.4)

- Provenance round-trip fixture: any recalled claim's char_span must reproduce the quoted text from CAS byte-exactly.
- Stale-fact fixture: superseded value must not be returned without `as_of`; returning it counts as MEMORY-class false completion.
- Entity-merge fixture: the two-people-merged injector (GATE 0 MEMORY-ii) must be caught at recall or attribution.

## 9.7 v7.5 amendments (community alignment)

- **Bi-temporal edges**: every edge carries BOTH valid time (valid_from/valid_to — when true in the world) and transaction time (recorded_at/expired_at — when the system knew it). `recall(as_of=T)` filters on valid time by default; audit/attribution replays filter on transaction time ("what did we believe when the verdict was issued").
- **No LLM calls at retrieval time** — explicit rule (was implicit): recall is vector+BM25+traversal only; any LLM synthesis happens after recall, on the caller's side, over provenance-carrying claims.
- **Acceptance addition**: alongside the private-benchmark gate (par.7), run a LongMemEval subset as an external sanity check. It never gates — the gate remains false-completion on the 50-task set — but a large public-benchmark regression blocks engine swaps.

## 10. v7.5 corrections from community evidence (see 10_Community_Landscape_2026.md)

1. **Fallback promoted to default start:** vault files + vector + BM25 + relation table FIRST; the temporal graph is added only when the layer gate shows temporal-query fixtures failing without it. (Field data: graphs win temporal only, cost ~3x latency / ~2x tokens; file-based retrieval scored above graph memory on LoCoMo. The graph must earn its way in like every organ.)
2. **External reference benchmarks:** LongMemEval + LoCoMo join the private fixtures in the layer gate.
3. **Token budget is a hard gate:** recall() context contribution per call is capped in config; an engine busting the cap is disqualified regardless of accuracy. Field reports show order-of-magnitude footprint differences between engines — this risk is confirmed, not hypothetical.
