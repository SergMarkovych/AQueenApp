# AQueen — Community Landscape 2026, Part VI — FINAL (v8.0)

Status: Canon annex · Researched 2026-07-20 · Sixth and final pass: quantization effects on local judge reliability (scorer bake-off design, gap E01), speech capture for M3 ingestion, multi-tenant isolation (Item 18). Research program closes with this document.

---

## 1. Quantization and local judge reliability (affects the scorer bake-off, Gateway model pinning)

**What the community found:**
- The 2026 consensus quality ladder for GGUF: **Q8_0 is effectively lossless** (<0.5% degradation vs FP16 at half the size); **Q4_K_M loses 1-3% on MMLU-class tasks** — the practical sweet spot for chat; **below Q4 quality degrades sharply** (Q3_K_S: 5-10% loss, noticeable on math/reasoning; Q2 severe).
- The finding that matters most for AQueen: **reasoning degrades faster than perplexity** — the math-accuracy drop at Q3 is roughly 3x larger than the perplexity drop. Perplexity is a marketing proxy; judge-task accuracy must be measured directly.
- **Small models are far more quantization-sensitive than large ones**: a 1.5B model fell from 59.1% to 46.5% on GSM8K going q5_k -> q3_k, while a 14B model was flat (89.08% -> 89.01%). Aggressive quantization + small model is a compounding failure.
- Field deployment guidance: for agent/tool-use workloads never go below Q4; for production agents AWQ-4bit or GGUF Q5_K_M; for **quality-critical evaluation, Q8_0 or FP16** — the doubled memory is cheap at judge scale.

**Deltas adopted:**
- D-QUANT-1: **judge/scorer models run at Q8_0 minimum** (the "quality-critical evaluation" class). Q4-class quants are permitted for Execution Ants (drafting, tool use) but never for Class-S scorers or the L2 judge. The existing model-file pinning invariant already hashes the exact quant file — this delta assigns the floor.
- D-QUANT-2: **the scorer bake-off treats quantization level as an explicit independent variable**: reliability is measured per (model, quant) pair on the judge task itself (scorecard agreement vs gold labels), never inferred from perplexity or generic benchmarks. A (model, quant) pair is admitted or rejected as a pair.
- D-QUANT-3: **sub-7B models at sub-Q8 quants are disqualified by default** from judge duty (the compounding-sensitivity result); they may re-enter only by beating the bake-off bar explicitly.

## 2. Speech capture for M3 (conversation ingestion — seeds the capture spec)

**What the community found:**
- The local STT stack is production-mature: Whisper large-v3 and turbo remain the production-safe open checkpoints (no Whisper v4 as of mid-2026); turbo gives ~6x speed at near-flagship accuracy in ~6GB VRAM. Runtimes: whisper.cpp (CPU/Metal/CUDA, dependency-free), faster-whisper (fastest on NVIDIA), WhisperX (adds word-level timestamps + pyannote diarization). Parakeet-TDT beats large-v3 on English + 25 EU languages at ~49x throughput (CC-BY attribution).
- Fully local diarization is proven in shipped products (pyannote/CAM++/sherpa-onnx; speaker fingerprints in local SQLite; nothing uploaded) — the local-first constraint costs nothing here. Known limits: accuracy drops below ~85% beyond 5-6 speakers; short utterances/back-channels mislabel; overlapping speech degrades.
- **The disqualifying-if-ignored fact: Whisper hallucinates.** Peer-reviewed measurement (FAccT 2024) found ~1% of transcriptions contain entire fabricated phrases that exist nowhere in the audio. A transcript is a model OUTPUT, not a recording.

**Deltas adopted:**
- D-STT-1: M3 capture stack pinned local-first: whisper.cpp or faster-whisper (model file hash-pinned like every model) + pyannote-class local diarization; remote STT APIs banned by default (composes with the contamination protocol and privacy posture).
- D-STT-2: **transcripts carry basis=asr_derived and are NEVER ground truth.** The audio file is the ground-truth artifact (content-addressed in the store); every claim extracted from a transcript keeps (audio_ref, time_offset) provenance so a disputed claim resolves against the audio, not the transcript. The ~1% hallucination rate is recorded as the prior for this basis class.
- D-STT-3: diarization output carries per-segment confidence; segments below threshold or in >5-speaker meetings enter as suspect (existing suspect flow), and speaker-attribution claims from such segments require Human Gate confirmation before joining a person record. An M3 candidate record polluted by a mis-attributed quote is a MEMORY-class fault; a diarization-error injector joins the GATE 0 family when M3 builds.

## 3. Multi-tenant isolation (Item 18 — resolved as design)

**What the community found:**
- The 2026 default for B2B SaaS is settled: **shared schema + tenant_id column + Postgres Row-Level Security**, with database-per-tenant reserved for regulated/white-label buyers. RLS makes the database engine the final gatekeeper — even a buggy application query cannot read another tenant's rows.
- The operational rules that prevent quiet leaks: tenant identity must be **transaction-scoped** (`set_config('app.current_tenant_id', ..., true)`) so transaction-mode poolers cannot bleed tenant state between connections; tenant_id comes from **signed claims** (JWT), never from request input; tenant_id is the FIRST column indexed; cross-tenant isolation is **explicitly tested**, because isolation bugs "leak quietly, often for weeks or months".
- Migration path discipline: start pooled, tier premium tenants to dedicated infra only when contracts demand it — plan the path from day one.

**Deltas adopted:**
- D-TEN-1: **Item 18 RESOLVED as design**: M2/M3 hard tenant walls (par.8) are enforced by Postgres RLS on every tenant-scoped table; tenant context is transaction-scoped set_config from a signed identity claim (composes with D-AUTH-1 audience binding: capability audience includes tenant). Application-level filtering remains, but the DB policy is the boundary.
- D-TEN-2: **cross-tenant leak fixtures** join the acceptance suite as MEMORY-class faults (a recall() that returns another tenant's claim = injector MEM-v when M3 builds); the RLS policy itself gets a direct test (query with wrong tenant context must return zero rows, not an error the app can mishandle).
- D-TEN-3: tiering path documented, not built: pooled RLS now; per-tenant database only on contractual demand; the ledger is per-tenant-partitionable by design (scope field already in every event).

## 4. Research program: CLOSED

Six passes, 18 domains, three items resolved by imported community designs (24, 26, 30 + now 18), zero invariants overturned. The uniform pattern across all six passes: the field keeps independently converging on AQueen's premises — deterministic decisions over model opinions, gated admission over plausibility, files over graphs until proven, evidence chains over trust. Remaining open items are empirical (GATE 0, bake-offs, budget tuning) or build-time. **The next unit of progress is a run result.**
