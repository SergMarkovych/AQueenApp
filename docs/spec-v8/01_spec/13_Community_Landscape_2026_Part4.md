# AQueen — Community Landscape 2026, Part IV (v7.8)

Status: Canon annex · Researched 2026-07-10 · Fourth pass: spec-driven development (intent compiler), model routing/cascade economics (panel cost), entity resolution (M2 par.9.3 / Item 24). Sources inline.

---

## 1. Spec-Driven Development — the intent compiler has a mainstream twin (affects spec 06, Item on intent compiler)

**What the community found:**
- SDD went mainstream in 2025-2026 as the direct answer to "vibe coding": the spec is the primary executable artifact; code is regenerable output. GitHub Spec Kit (open source, ~93k stars, 30+ agent integrations incl. Claude Code and Codex), AWS Kiro (spec-native IDE), BMAD-METHOD, Tessl, OpenSpec. Reported effects: ~3-10x first-pass success on non-trivial tasks; order-of-magnitude fewer regenerate-from-scratch cycles (GitHub internal); 40-hour features in <8 human-hours (AWS cases).
- The converged workflow is Specify -> Plan -> Tasks -> Implement, with **explicit human approval between phases** and a **constitution** — an immutable rules file applying to every change in every session (Spec Kit's persistent contract between developer and agent).
- **EARS notation** (Easy Approach to Requirements Syntax): five sentence patterns that turn fuzzy requirements into testable, AI-parseable acceptance statements — the field's standard for machine-checkable criteria authoring. Kiro generates acceptance criteria in EARS automatically.
- Spec Kit has a **/clarify** step that BLOCKS progression to planning on missing clarifications unless explicitly skipped — the same refuse-or-clarify discipline as spec 06.
- Honest field caveats: agents still ignore or over-follow spec instructions; verbose multi-file specs are tedious to review; drift does not disappear ("executable code remains the source of truth requiring maintenance" — Thoughtworks); maturity levels distinguished: spec-first < spec-anchored < spec-as-source, with **spec-anchored** the pragmatic 2026 recommendation.

**Deltas adopted:**
- D-SDD-1: **EARS adopted** as the authoring notation for Task Contract acceptance criteria (spec 06 gains a par.: the compiler emits/accepts criteria in EARS patterns; ubiquitous/event/state/optional/unwanted-behavior forms map 1:1 to check_refs). This standardizes what "machine-checkable" reads like for humans AND local models.
- D-SDD-2: **the Constitution mapping made explicit**: AQueen's system invariants + STOP catalog ARE the constitution in Spec Kit's sense; when AQueen tasks are executed via Claude Code/Codex under Spec Kit scaffolding, the constitution file is generated FROM the canon (single source), never hand-maintained in parallel.
- D-SDD-3: **AQueen's position stated**: AQueen is spec-anchored, not spec-as-source (the ledger and code remain truth; contracts are anchored artifacts). The community's maturity language is adopted for clarity.
- D-SDD-4: interop note: Task Contract <-> spec.md/plan.md/tasks.md is a mechanical mapping worth a thin adapter (Item), letting AQueen govern Spec-Kit-driven runs without changing either side.

## 2. Model routing & cascades — panel economics get a discipline (affects Gateway v2, ACP cost budget §7)

**What the community found:**
- The production consensus is a **tiered cascade**: rules first (<1 ms), embedding classifier for the ambiguous middle (~5 ms), cheap-model-first with **validated escalation** for the long tail; RouteLLM-class results: ~95% of frontier quality while sending only 14-26% of calls to the strong model (75-85% cost cut on routed traffic). A 2026 cascaded framework retains 97-99% of the strongest model's accuracy (arXiv 2606.27457).
- The one dominant warning: **a router with only one of its two objectives instrumented drives the other into the ground** — escalation thresholds must be set from a held-out eval measuring BOTH cost and quality, and re-tuned as inputs change. Also: "a cheap model that hallucinates 30% of the time is more expensive than an expensive model with a 2% error rate" — measure cost per USEFUL output, not per token.
- Caching is the multiplier (provider prompt caching discounts up to ~90%).

**Deltas adopted:**
- D-ROUTE-1: **risk-class routing formalized as a cascade** in Gateway v2: K and member composition per risk class IS AQueen's router; the community discipline is imported — escalation thresholds (risk_class boundaries, sigma_max) are tuned on the held-out benchmark measuring false-completion AND cost, never set by feel. This was already ACP §7's spirit; it is now the named mechanism.
- D-ROUTE-2: **cost-per-verified-completion** becomes the Gateway's cost metric (not tokens): total panel cost divided by verdicts that survive the gate. A cheap judge that inflates escalations or false passes shows up immediately.
- D-ROUTE-3: local prompt-prefix caching (llama.cpp/Ollama KV-cache reuse for the shared rubric+evidence prefix across K judges) added as a Gateway v2 requirement — the local-first equivalent of provider caching; the rubric prefix is identical across panel members by construction.

## 3. Entity resolution — Item 24's method arrives (affects M2 par.9.3, M3 person graph)

**What the community found:**
- The production pattern is a **cascading matcher**: Tier 1 deterministic rules (exact IDs, definite non-matches — ~40% of decisions, free), Tier 2 ML/embedding similarity (~55%), Tier 3 LLM only for edge cases (~5%), with chain-of-thought explanations attached to LLM matches. Cost/latency/accuracy balanced by construction.
- **Transitive closure is dangerous** for clustering matches into entities (A~B, B~C does not imply A~C at scale); graph clustering (Louvain-class) cuts weak edges automatically and prevents over-merging.
- Schema-aware validation between the LLM extractor and the graph is called "the only reliable way to prevent hallucinated extractions from entering and propagating" — independent confirmation of the extraction-through-Dual-Gate design (M2 par.9.4).
- Failure to deduplicate is named "the most common cause of silent data-quality degradation at scale."

**Deltas adopted:**
- D-ER-1: **Item 24 resolved as a design** — the merge pipeline is a three-tier cascade mirroring AQueen's own philosophy: deterministic rules decide when they can; embeddings score the middle; the LLM only PROPOSES on edge cases (with bounded rationale), and per M2 par.9.3 borderline proposals go suspect -> Human Gate. Thresholds tuned on a labeled merge set (the calibration method Item 24 asked for).
- D-ER-2: **clustering rule**: entity clusters are formed by community detection over the match graph (weak-edge cutting), never by naive transitive closure. An over-merge (two people fused) remains a MEMORY-class fault with its GATE 0 injector.
- D-ER-3: LLM match decisions carry the pair, the score, and the rationale as content-addressed evidence — a merge is auditable like any verdict.

## 4. Net effect

Fourth pass: the intent compiler gains a mainstream notation (EARS) and ecosystem interop (Spec Kit constitution mapping); the panel gets router economics with the cost-per-verified-completion metric; and the last open calibration question (entity merge, Item 24) closes with the field's cascade+clustering pattern. Still nothing overturned — SDD's whole movement is the industry converging on AQueen's founding premise: intent must be compiled into verifiable contracts before agents act.
