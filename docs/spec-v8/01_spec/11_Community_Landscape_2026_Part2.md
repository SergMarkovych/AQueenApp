# AQueen — Community Landscape 2026, Part II (v7.6)

Status: Canon annex · Researched 2026-07-10 · Second pass covering the areas Part I (doc 10) did not: evaluation methodology, orchestration patterns, structured-output tooling, and M3's compliance surface. Sources named inline.

---

## 1. Evaluation methodology (affects the benchmark, GATE 0/A/C)

**What the community found:**
- **World-state grading is the standard for agent evals** (tau-bench / tau2-bench): success is judged by comparing the final database/environment state against an annotated goal — never the conversation. pass^k (solve the same task on EVERY one of k tries) is the reliability metric, distinct from pass@k (any of k). This is exactly AQueen's k=4 methodology and independently confirms the GAP-C05 delta (environment-state ground truth for B-fixtures).
- **Leaderboard discount rule:** published agent-benchmark scores run 5-15 points inflated by contamination, scaffolding, and single-run reporting; pass^4 typically lands 15-25 points below pass^1. Single-trajectory reporting is the norm and it is wrong.
- **LLM judges are measurably biased:** audits found error rates above 50% in some settings, driven by position bias (~60% preference for the first-shown answer; swapping two identical answers flips ~40% of verdicts), length bias, and agreeableness bias. AQueen's absolute per-criterion scorecards (no pairwise comparison) dodge position bias by design; the bounded rationale field (<=600 chars) limits length-bias leverage.
- **Contamination hygiene:** the Princeton HAL harness encrypts agent traces before any upload specifically to keep benchmark content out of future training data.
- **The harness is a variable** (Harness-Bench, arXiv 2605.27922): the scaffold around the model changes completion, cost, safety, and traceability — measure the harness, not just the model. AQueen's A / A-prime / B three-path design is exactly this discipline.

**Deltas adopted:**
- D-EVAL-1: **contamination protocol** — private-benchmark fixtures and their solutions never enter any context that leaves the machine (no cloud-judge calls carrying fixture text; traces stored locally, encrypted if ever shared). A fixture that leaks is retired and replaced.
- D-EVAL-2: pairwise judging is BANNED in the Critic — absolute scorecards only (already the design; now stated as a rule with the bias evidence attached).
- D-EVAL-3: every reported metric carries run count and CI; single-run numbers are not reportable results (Wilson CIs already in the apparatus; now mandatory in every summary).
- D-EVAL-4: tau2-bench adopted as an external reference alongside the private set once conversational/user-simulation tasks enter scope (post-GATE A only).

## 2. Orchestration patterns (affects post-GATE A organs, blackboard spec — Open Item 13)

**What the community found:**
- Production convergence: **supervisor** (one coordinator routing to N specialists) covers ~80% of production builds; **swarm** only for genuinely parallel idempotent work; **blackboard** when agents are different services/teams; hierarchy only when one supervisor's context can't hold the plan.
- Documented blackboard failure modes: concurrent-write corruption (fix: optimistic locking or a queue as the board layer) and infinite loops (fix: task-completion flags + max-iteration caps per board item). Swarm's price is auditability — no single trace of how the system reached its output.
- Standard production levers: rolling-summary supervisor context, structured JSON from subagents (never free prose), cheapest-competent-model per role, hard turn caps.

**Deltas adopted:**
- D-ORCH-1: the Queen/King topology is confirmed as a SUPERVISOR pattern; swarm/pheromone deferral is now community-validated (swarm = worst auditability, and auditability is AQueen's 100% binary gate — structural conflict).
- D-ORCH-2: the blackboard protocol spec (Item 13) adopts: optimistic locking (compare-and-swap on a board-entry version field), per-entry completion flag, per-entry max-iteration cap, and at-most-one-winner claim via the ledger's append-time uniqueness — the community's two failure modes become acceptance fixtures.
- D-ORCH-3: subagent outputs are schema-bound JSON always (already invariant 10 in spirit; now explicit for inter-agent handoffs); supervisor context uses rolling summaries with the full history in the ledger, not the context window.

## 3. Structured output tooling (refines Gateway v2 — M1 par.3.1 req. 8)

**What the community found:**
- Constrained decoding is mature and near-free: Ollama supports JSON-Schema via the format parameter (XGrammar underneath); llama.cpp takes GBNF with automatic JSON-Schema conversion; vLLM/SGLang expose guided_json (XGrammar default, ~40 microseconds/token). The validate-retry loop is explicitly named an anti-pattern that leaks failure probability into tail latency.
- Caveat with evidence: **format correctness and semantic correctness are independent problems** — constrained decoding can degrade reasoning quality when the model must reason inside the schema. The community fix is two-phase generation: reason freely first, then switch to constrained output.

**Deltas adopted:**
- D-GW-1: Gateway v2 requirement 8 is refined to **two-phase judge generation**: phase 1 free-text analysis (discarded or stored as evidence, never parsed for scores); phase 2 grammar-constrained scorecard JSON. Guarantees schema compliance without taxing the reasoning.
- D-GW-2: per-provider mechanism pinned in config: Ollama format=json-schema; llama.cpp GBNF (auto-converted from the scorecard schema); vLLM/SGLang guided_json. Schema-parse failure remains a recorded member failure (never retry-until-parse) — unchanged, now with the engine-level guarantee making it rare.

## 4. M3 compliance surface — now concrete and DATED (affects GATE T)

**What the community found:**
- **EU AI Act:** employment AI is high-risk under Annex III point 4; the full high-risk obligations become enforceable **August 2, 2026** — roughly three weeks from this document's date. Requirements: risk management (Art 9), data governance (Art 10), technical documentation (Art 11), record-keeping/logging (Art 12), transparency (Art 13), human oversight (Art 14), accuracy/robustness/cybersecurity (Art 15); conformity self-assessment (Annex VI); deployers additionally need a fundamental-rights impact assessment (Art 27). Penalties up to EUR 35M / 7% of global turnover. Applies to US companies when system outputs are used in the EU.
- **NYC Local Law 144:** annual INDEPENDENT bias audit per AEDT (impact ratios by sex, race/ethnicity, and intersections; four-fifths rule), public summary, 10 business days' candidate notice, candidate opt-out path. Applies by CANDIDATE residence, not employer location (a remote role with a Brooklyn candidate is in scope). Enforcement is tightening after the Dec 2025 Comptroller audit called DCWP enforcement ineffective; expect proactive investigations in 2026. $500-1,500/day/violation, compounding per candidate. Audits cost ~$15-50k; synthetic test data does NOT satisfy the requirement; liability sits with the EMPLOYER, and 71% of surveyed buyers now demand an EU-AI-Act conformity statement from any vendor touching candidate data regardless of geography.
- Adjacent regimes phasing in: Illinois HB 3773 (Jan 2026, bias-prevention duties + a private right of action under the amended Video Interview Act), Colorado AI Act SB 205 (Feb 2026, high-risk employment AI).

**Deltas adopted:**
- D-M3-1: **GATE T checklist made concrete**: (a) Annex VI conformity self-assessment mapped to Articles 9-15; (b) Art 27 fundamental-rights impact assessment; (c) LL144 bias-audit engagement with an independent auditor on REAL usage data + public summary + 10-day notice flow + opt-out path; (d) candidate-facing disclosure templates; (e) log-retention standard.
- D-M3-2: **compliance is a design tailwind, stated explicitly**: AQueen's ledger IS Art 12 record-keeping; the Human Gate IS Art 14 human oversight; citation-first provenance IS the "reconstruct how a candidate was evaluated" requirement buyers now put in contracts. The talent app should market the governance spine as its compliance story, not treat compliance as a tax.
- D-M3-3: **ranking bias measurability**: because M3's ranking function is deterministic over cited signals (module 04 par.3 rule 6), impact-ratio analysis can be computed exactly and reproducibly — a structural advantage over black-box AEDTs for the four-fifths rule. Add impact-ratio computation to the M3 metrics from day one, not audit time.
- D-M3-4: timing note: if M3 ever evaluates EU-based candidates, the Aug 2, 2026 date applies — GATE T cannot be waived or fast-tracked past it.

## 5. Net effect on the canon

Nothing overturned. Two designs independently validated (k=4 world-state grading; supervisor-with-deferred-swarm). Four areas sharpened: contamination hygiene, blackboard failure-mode fixtures, two-phase constrained judging, and a dated, checklist-level GATE T.
