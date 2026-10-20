# AQueen — Complete Package (MASTER v8.0, 2026-07-20)

Everything from this working cycle in one archive. Entry point for any session
(human or local model): 01_spec/09_Local_Model_Context_Pack.md.

## 01_spec/ — the canon (MASTER v7.4)
System spec (one system / three modules, 11 invariants, gates 0/A/B/C/T),
module specs M1/M2/M3 (incl. M1 par.7 L1 reference implementations, M2 par.8
scoping + par.9 retrieval & graph), three Tier-1 detailed specs (intent
compiler, Human Gate, termination/progress), live 49-item register, and the
~3k-token local-model context pack.

## 02_gate_documents/
ADR-0018 (spent GATE-A recorded, honesty-primary baseline, ready-to-append
ledger event) and the executable 48h GATE 0 attribution protocol. ADR-0018 was
bundle ADR-015; it was renumbered at repo adoption (AB#765) so it does not
collide with repo ADR-0015.

## 03_gate0_harness/ — runnable code
  pip install jsonschema && python3 run_gate0.py 4
Smoke-tested: 48 runs -> real Critic-Ledger adapter -> hash-chained ledger
(144 events, chain validates) -> 12/12 injectors correctly attributed, PASS on
pre-registered bars. Contains: bridge (item #28), 12 injectors, blind
attributor, unmodified aqueen_ledger package + verifier, clean base case.
Inner README covers smoke-vs-real caveats and the 4 steps to real GATE 0.

## 04_gap_analysis/ — the diagnosis that produced the spec
Coverage map, 33-gap register, decision register (D-01 resolved: three
modules), and the Tier 0-5 backlog (Tier 1 now done).

## Execution order
1. Append ADR-0018 (formerly ADR-015) ledger event (owner, 2 min). DONE 2026-07-20.
2. Convert harness smoke -> real GATE 0 (real fixtures, live git, real judge).
3. PASS -> M2 knowledge-layer build unblocks per 01_spec/03 par.9.
   Parallel: powered gold set (n>=50); Open Items 23-29.

## v7.5 delta
Internet-research alignment pass: 01_spec/10_Community_Practice_Alignment.md maps
2026 community practice (LLM-as-judge calibration, CaMeL/Rule-of-Two injection
defense, Graphiti bi-temporal memory, non-persistable checkpoint regions,
MCP/A2A standards) onto AQueen with ALIGNED/ADOPT/REJECT verdicts. Adopted items
applied: M1 par.4.3 (judge calibration discipline) + par.6.1 (Rule of Two, taint
propagation, egress, OWASP skeleton); M2 par.9.7 (bi-temporal edges, no-LLM-at-
retrieval, LongMemEval sanity); 08_Spec par.8 (non-persistable regions);
Open Items 46-49 (originally numbered 30-33; renumbered at adoption, AB#765).

## v7.5 addition
01_spec/10_Community_Landscape_2026.md — internet-research annex: what the field
converged on (memory engines, judge security, tool-call authorization, durable
execution, protocols) and the 13 spec deltas adopted (Action Authorizer,
capability tokens, OS-level sandboxing, replay-safety suite, graph-gated M2
retrieval, hard token budgets, GCG-attack fixtures, A2A Agent Cards, MCP-first).

## v7.6 addition
01_spec/11_Community_Landscape_2026_Part2.md — research pass II: evaluation
methodology (world-state grading, judge-bias evidence, contamination hygiene),
orchestration patterns (supervisor-validated, blackboard failure-mode fixtures),
two-phase constrained judging for local models, and a dated GATE T compliance
checklist (EU AI Act high-risk enforceable 2026-08-02; NYC LL144 enforcement
tightening). Items 34-38 added; open register now at 38.

## v7.7 addition
01_spec/12_Community_Landscape_2026_Part3.md — research pass III: skill-library
self-improvement (falsifiable skill-admission gate for the Evolution analyzer),
OTel GenAI observability (pinned semconv, content-in-events), tamper-evident
logging standards (CT-family Merkle logs, DSSE checkpoints, external witness
anchoring, inclusion-proof audit API), CHAP watchlist, Colorado SB 26-189.
Items 39-42; register at 42.

## v7.8 addition
01_spec/13_Community_Landscape_2026_Part4.md — research pass IV: spec-driven
development (EARS notation adopted for acceptance criteria; Spec Kit
constitution mapping; spec-anchored positioning; Contract<->SpecKit adapter),
cascade routing economics (cost-per-verified-completion metric, tuned
thresholds, local KV-prefix caching), entity-resolution design (three-tier
merge cascade + community-detection clustering — Item 24 resolved).
Items 43-44; register at 44.

## v7.9 addition
01_spec/14_Community_Landscape_2026_Part5.md — research pass V: context-file
conventions (vault format resolved: filesystem-as-memory + frontmatter + capped
index; AGENTS.md projection; auto-generated context banned per ETH data;
150-instruction budget) and agent auth standards (capability tokens aligned to
OAuth tuple + audience binding; identity-intersection rule; JIT consent via
Human Gate; MCP OAuth 2.1 for any remote surface). Items 26+30 designs closed;
item 45 added; register at 45. Research saturation reached.

## v8.0 addition — RESEARCH-COMPLETE RELEASE
01_spec/15_Community_Landscape_2026_Part6.md — final research pass: quantization
floors for judges (Q8_0 minimum; (model,quant) bake-off pairs; sub-7B/sub-Q8
disqualified), local speech capture for M3 (whisper.cpp+pyannote pinned;
transcripts asr_derived never ground truth; audio-offset provenance),
multi-tenant isolation resolved (Postgres RLS + transaction-scoped signed
tenant context; leak fixtures). Items 18/24/26/30 research-resolved.
Research program CLOSED — six passes, 18 domains, zero invariants overturned.
