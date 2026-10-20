# AQueen M3 — Talent Intelligence Application Specification

Status: Canon draft · Build gated on M1 spine + M2 layer + **GATE T** (buyer-validation pass-bars + compliance gate).

---

## 1. Purpose

The first domain consumer of the engine and knowledge layer: a B2B relationship/talent-intelligence product. Capture conversations (voice/Telegram/PDF/transcript) → ask "who do I know who…" → get a **ranked, evidence-backed, cited** answer, or an **abstention**. The moat is the proprietary, cited person-graph built from first-hand conversations — context not on LinkedIn.

Flagship workflow: a real brief ("Founding AI engineer — RAG + infra, SF/remote, 3 weeks") → Top-3 candidates, each with a one-line why and 2–3 cited signals from real conversations.

## 2. Product structure

**Beneath:** a governed KB service — one versioned, multi-tenant knowledge base that can retrieve, remember, cite, verify, and **abstain**. Six planes: Source → Ingestion → Knowledge → Retrieval → Agent → Governance-wraps-all. Governance is not phase 2; it is what separates a knowledge base from a search box.

**On top:** the talent-intelligence workflows (person pages, briefs, ranked answers).

**v1 is read-mostly:** capture, organize, answer-with-citations, extraction *suggestions* — no autonomous external actions.

## 3. Trust rules (module-specific invariants)

1. **Citation-first:** no claim without a verbatim quote + `char_span` + date.
2. **Basis labels** on every claim: `stated | demonstrated | third_party | operator_assessment`.
3. **Anti-inference guardrails:** do NOT infer leadership from participation; do NOT infer strength from topic mention.
4. **Unknowns → `gaps`**, never filled by the model.
5. **Negative assessments** require a `prompted_by` quote + `sensitive=true` — never store an assessment you couldn't show the person.
6. Ranked answers must be reproducible: the ranking function is deterministic over cited signals (the M1 no-LLM-verdict invariant, applied to ranking).

## 4. How M3 uses M1 and M2

- Every extraction is an M1 task under a Task Contract; extraction quality is verified by the Dual-Gate before claims enter M2 (`remember` is gated on verdict=pass).
- Every answer's citations are M2 provenance handles; the UI can trace any signal back to the source span in the ledger/CAS.
- "A nice report is not acceptance": an answer without verifiable citations is a false completion by definition and is counted in the same metric.

## 5. Stack (decided, swappable behind ports)

Python / FastAPI / Pydantic v2; Postgres + pgvector; LangGraph + LlamaIndex; local-only STT per D-STT-1 (whisper.cpp or faster-whisper with a hash-pinned model file, plus pyannote-class local diarization; remote STT APIs banned by default; transcripts are `basis=asr_derived` and never ground truth, per D-STT-2/3, [15_Community_Landscape_2026_Part6.md](15_Community_Landscape_2026_Part6.md)); memory engine per M2's borrowed-engine decision; OTel + OpenInference. Exposed over the KB service interface + MCP manifest.

## 6. Business frame (recorded, not re-argued)

Wedge = talent vertical (decided 2026-06-07). Pricing locked $200/seat/mo (ADR-008, AB#435); ~90%+ gross margin worked example exists. Buyer-validation experiment designed with pass-bars (AB#423). **These stand until GATE T evidence says otherwise.**

## 7. Compliance gate (blocking for go-live)

EU AI Act + NYC Local Law 144 surface is real for hiring-adjacent tooling: bias-audit obligations, candidate notification, automated-employment-decision rules. Also triggers the retention/erasure problem: an append-only CAS storing personal assessments needs **crypto-erasure** (per-payload encryption keys; delete key = delete payload; chain stays intact). Compliance go-live gate (AB#444) must pass before any external user.

## 8. Open items

- Person-graph schema: exists in the KB Starter Kit; must be re-validated against M2's provenance model.
- Multi-tenancy: unit-economics model exists; isolation design resolved in v8.0 (Postgres RLS + transaction-scoped signed tenant context; D-TEN-1/2/3, Open Item 18).
- Buyer-validation experiment: designed, not run.
