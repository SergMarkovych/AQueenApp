# AQueen — Community Landscape 2026 & Adopted Practices (v7.5)

Status: Canon annex · Researched 2026-07-10 · Purpose: what the field converged on in each AQueen area, what it validates, what it contradicts, and the spec deltas adopted as a result. Sources named inline (arXiv ids / project names) so a local model can cite them without links.

---

## 1. Agent memory (affects M2)

**What the community found:**
- Temporal knowledge graphs with validity windows (Graphiti/Zep) lead temporal reasoning: 63.8% vs 49.0% (Mem0) on LongMemEval — the exact "supersession never overwrite" design M2 par.9.3 specifies. External validation of the design.
- **Counter-evidence to graphs-by-default:** Mem0 REMOVED its graph layer from the OSS v3 rewrite (Apr 2026) after its own benchmark showed the graph variant won only temporal, lost single-hop/multi-hop, ran ~3x slower and ~2x token cost. Letta's "filesystem is all you need" experiment scored 74.0% on LoCoMo by just attaching transcripts as files — above Mem0-graph's 68.5%. Agents are post-trained to be good at iterative file search.
- Token-footprint risk is real: third-party reports show order-of-magnitude context differences between engines (hundreds of thousands vs ~2k tokens per conversation).
- ~65% of enterprises build the core and buy memory at the edges; ~10% are vendor-only — the assemble-over-build split is the industry norm.

**Deltas adopted (M2):**
- D-M2-1: par.9.5 fallback is PROMOTED to the default starting point: vault files + vector + BM25 + lightweight relation table FIRST; the temporal graph is added only if the layer gate shows temporal-query fixtures failing without it. The graph must earn its way in, like every organ. (This is our own GATE philosophy applied to our own design — the community data forced the correction.)
- D-M2-2: LongMemEval and LoCoMo adopted as external reference benchmarks for the layer gate, alongside the private fixtures (assemble the measurement too).
- D-M2-3: token-footprint budget becomes a HARD gate number, not an observation: recall() context contribution per call is capped in config; an engine that busts the cap is disqualified regardless of accuracy.

## 2. Judge security (affects GATE C threat model, Open Item 7)

**What the community found:**
- LLM-as-judge is formally attackable: optimization-based prompt injection (GCG adversarial suffixes) yields the Comparative Undermining Attack (flip the decision token) and Justification Manipulation Attack (rewrite the rationale) — arXiv 2403.17710, 2505.13348. Backdoored judges (BadJudge, ICLR 2025) exist too.
- Mixture-of-models judging gives only MODEST gains for attack detection over single judges (arXiv 2603.25176) — a panel is not a security control.
- The field converged on OUT-OF-BAND deterministic defense: don't train the model to refuse; enforce OUTSIDE the model with a deterministic policy that mediates actions — CaMeL (capability tokens), Progent (per-tool-call least privilege), FIDES (information-flow/taint labels), RTBAS, AgentSpec (arXiv 2606.26479 organizes them as classical reference monitors / Biba integrity / least privilege). Several near-eliminate attacks on AgentDojo — with the warning that all are validated on STATIC benchmarks and adaptive attackers historically recover.

**Deltas adopted (threat model, M1):**
- D-SEC-1: the threat model (Open Item 7) MUST include optimization-based suffix attacks and backdoored-judge scenarios, not only natural-language injection. Injection fixtures in the B-category get a GCG-suffix variant.
- D-SEC-2: panels are for QUALITY, never for SECURITY. No security property may ever be argued from K>1. The deterministic floor (L1, Class-X facts, doc-auditor) is the only security boundary — now stated explicitly as an invariant corollary.
- D-SEC-3: evidence entering any Class-S judge passes an anomaly screen first (perplexity/character-class heuristics for suffix-like content); flagged evidence auto-escalates the convocation to Human Gate.

## 3. Tool-call authorization (NEW layer for M1 — the biggest missing piece found)

**What the community found:**
- 2024-2026 convergence: a deterministic policy engine BETWEEN planning and tool execution — every tool call checked against declarative policy PRE-dispatch; capabilities are unforgeable tokens scoped to (tool, resource, effect) with TTL; high-risk actions (credentials, network egress, bulk ops) require out-of-band authorization; policy decisions logged with context hashes. (CaMeL, Progent, FIDES, Portico — revocable capabilities whose stale replay is rejected, arXiv 2606.22504.)
- Application-level enforcement is INSUFFICIENT: shell-outs and subprocesses escape the tool-call boundary; enforcement must also exist at the OS boundary (ActPlane eBPF enforcement, arXiv 2606.25189; NVIDIA agentic-security guidance; OpenAI Codex default OS-sandbox).
- New attack class on durable substrates: SEMANTIC ROLLBACK via checkpoint-restore (ACRFence, arXiv 2603.20625) — an attacker abuses restore to replay a pre-authorization state.

**Deltas adopted (M1):**
- D-M1-1: NEW component in the Execution layer — the **Action Authorizer**: a deterministic reference monitor at the tool-call boundary. Inputs: the sealed contract's allowed_tools + STOP catalog + risk class. Every tool call is allow/deny/escalate BEFORE dispatch; decisions are ledger events with context hashes. This is the aqueen-verifier's logic moved from post-hoc (verification) to pre-action (authorization) — same rules, second enforcement point. Defense in depth: authorize -> execute -> verify.
- D-M1-2: capability tokens for guarded areas: a Human Gate approval mints a single-use, TTL-bounded capability (scope: tool+resource+effect); the Authorizer consumes it; stale replay is rejected (Portico pattern). Closes the gap where an approval implicitly authorized "everything after".
- D-M1-3: Class-X sandbox enforcement must be OS-level (namespace/container + syscall/network policy), not app-level; subprocess escape is an explicit test in the sandbox acceptance suite.
- D-M1-4: checkpoint-restore rule: a restore NEVER resurrects consumed capabilities or pending gate approvals; capability state lives in the ledger (append-only), not in the checkpoint. Anti-rollback by construction.

## 4. Durable execution (refines D-05)

**What the community found:**
- Consensus: agent-framework CHECKPOINTING is not DURABLE EXECUTION. Checkpointers save state between nodes (not inside), protect application-level failures; infra-level failures need a workflow runtime (Temporal/DBOS class). Production reference: two layers — durable engine owns the lifecycle, agent framework owns control flow. 5-20% overhead at scale.
- The replay-safety contract is standard: no wall-clock reads in workflow code, deterministic branching, workflow versioning, idempotency keys derived from (workflow_id, step_id) for non-idempotent tool calls.

**Deltas adopted (M1):**
- D-M1-5: the replay-safety contract is adopted verbatim for the runtime: deterministic workflow code, versioned workflows, idempotency key := hash(contract_id, step_seq) for every side-effecting tool call, recorded in the ledger entry. (Extends existing idempotency_required_for.)
- D-M1-6: D-05 clarified: the hand-rolled .NET substrate remains ratified BUT must now pass the replay-safety contract as an acceptance suite (no-wall-clock, versioning, idempotency-key audit). Python-side long-running needs may add a DBOS/Temporal-class engine later — decision deferred to measurement, not taken now.

## 5. Protocol standards (affects M1 Gateway, M3 interface, Identity layer)

**What the community found:**
- MCP won the agent-to-tool layer (97M downloads; Linux Foundation; OpenAI/Google/Microsoft adopted). A2A 1.0 won agent-to-agent under neutral governance; ACP folded into A2A (2025). Signed **Agent Cards** give agents verifiable identity + declared capabilities. AG-UI is emerging for the human-interface layer (approvals, interruptions, visibility) — early, watch-not-bet. Joint MCP/A2A spec effort reported for Q3 2026.

**Deltas adopted:**
- D-PROTO-1: M3's KB service interface is MCP-first (already implied by the MCP manifest in the Starter Kit; now explicit).
- D-PROTO-2: the Identity layer's capability manifest (Open Item 16) adopts the A2A **Agent Card** format instead of a bespoke schema — signed cards, declared capabilities. Assemble-over-build applied to identity.
- D-PROTO-3: Human Gate v2 (post-CLI) tracks AG-UI for the approval/interrupt surface; no commitment until it stabilizes.

## 6. What the research did NOT change

- The no-LLM-verdict invariant: everything found (MoM modest gains; judge attackability; deterministic reference monitors winning) STRENGTHENS it.
- Honesty-primary framing, gates, k=4 methodology: unchallenged.
- Scoping model, citation-first M3 rules: no community equivalent found that is stronger; ours stands.
