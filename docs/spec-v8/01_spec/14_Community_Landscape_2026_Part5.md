# AQueen — Community Landscape 2026, Part V (v7.9)

Status: Canon annex · Researched 2026-07-10 · Fifth pass: context-file conventions and context engineering (vault format, Item 26; skill files), agent identity & auth standards (capability tokens, Item 30; M3 multi-tenant, Item 18). Sources inline.

---

## 1. Context files & context engineering (affects Item 26 vault format, skill files, M2 vault)

**What the community found:**
- **AGENTS.md is converging as the cross-tool standard** (emerged 2025 from Sourcegraph/OpenAI/Google/Cursor/Factory; Linux Foundation maintained; most major tools support it natively — Claude Code still reads CLAUDE.md, symlink is the standard bridge). Precedence convention: user prompt > AGENTS.md > README.md; nearest file to the edited file wins in subdirectories.
- **Hard-won sizing rules with data:** frontier LLMs reliably follow only ~150-200 instructions — every line competes for that budget; documented "lost in the middle" failures (agents ignoring rules in long files); keep critical rules early, split when a file exceeds ~150-200 lines; @import-style recursive references (up to 5 levels) solve the one-giant-file problem.
- **The ETH study result is a warning shot:** LLM-AUTO-GENERATED context files gave NEGATIVE returns — 0.5-2% LOWER task success at >20% higher inference cost; human-curated files gave ~+4pp. Rules should respond to OBSERVED failure, not be generated speculatively. Stale structural sections (directory layouts) actively mislead.
- **Filesystem-as-memory is a proven production pattern:** the leading agents (Claude Code, Codex-class, Hermes) store memory as plain markdown files with an always-loaded small index (e.g. MEMORY.md capped at 200 lines / 25KB) plus one file per discrete memory; no vector DB, no embedding store required — read/write/edit tools plus a markdown convention plus prompt discipline. YAML frontmatter + per-directory scoping is the common schema. Git as the audit/diff baseline appears in the wild.
- Claude-class agents now have four memory layers: static context file, auto-memory index, a programmatic memory tool, and per-subagent stores; compaction discipline: compact proactively at ~70% context fill.

**Deltas adopted:**
- D-CTX-1: **Item 26 (vault file format) RESOLVED as design**: one markdown file per claim/skill with YAML frontmatter (claim_id, scope, provenance refs, validity window, basis label), plus a per-scope always-loaded INDEX.md hard-capped (200 lines) — the filesystem-as-memory pattern, which also independently justifies the D-M2-1 files-first decision (the field's strongest agents already run on exactly this substrate).
- D-CTX-2: **anti-speculation rule for evolution artifacts**: skill/guardrail/context files are written only in response to observed, ledger-evidenced failures or verified successes — never speculatively generated. (The ETH negative-returns result becomes the empirical backing for the existing analyzer discipline; auto-generated context is now explicitly banned, not just discouraged.)
- D-CTX-3: **budget rule**: any always-loaded context artifact (index, constitution, contract preamble) counts against a ~150-instruction budget tracked as config; exceeding it is a lint failure. Critical rules first — ordering is part of the artifact's acceptance test.
- D-CTX-4: interop: the vault emits an AGENTS.md-compatible projection per scope (generated from canon, D-SDD-2 pattern), with CLAUDE.md as a symlink — one authoritative source, tool-specific projections.

## 2. Agent identity & authorization standards (affects Item 30 capability tokens, Item 16 identity, Item 18 multi-tenancy, M3)

**What the community found:**
- **MCP mandates OAuth 2.1 + PKCE for remote servers** (since the 2025-11 spec), and the **2026-07-28 spec revision** (final ships in ~2.5 weeks from this document) tightens it further: MCP servers are formally OAuth 2.1 resource servers; Protected Resource Metadata (RFC 9728) is a MUST; **Resource Indicators (RFC 8707) are a MUST for clients** — a token is explicitly bound to the one server it is meant for, preventing a malicious server from replaying tokens meant for another; Client ID Metadata Documents replace Dynamic Client Registration as the preferred registration path; the protocol-level session is removed (stateless core).
- The field's security reality check: only ~8.5% of public MCP servers implement OAuth 2.1; 25% have NO auth; 53% run on long-lived static keys — while the public server registry grew 7x in 14 months. Access control is the #1 cited MCP builder challenge.
- **The identity-intersection rule** is the emerging foundation of multi-user agent security: an agent's effective authority = strict INTERSECTION of the agent's own baseline permissions and the requesting human's permissions, evaluated per tool call over the (user, agent, scopes, audience, tenant, task, expiry) tuple. Just-in-time consent (MCP URL Elicitation SEP) pauses execution for granular mid-task grants instead of blanket onboarding consent.
- PKCE protects the exchange but does NOT authenticate the client; strong non-human identity comes from **infrastructure-asserted identity** (workload identity / SPIFFE-class attestation) plus ephemeral scoped tokens; mTLS/DPoP binding closes bearer-token theft.

**Deltas adopted:**
- D-AUTH-1: **capability tokens (Item 30) aligned to standards**: AQueen's Human-Gate-minted capabilities adopt the OAuth-shaped tuple — (subject=agent, on_behalf_of=human, scope=tool+resource+effect, audience=one target, tenant/scope, task_id=contract_id, expiry, single-use) — with audience binding as the local equivalent of RFC 8707 Resource Indicators. Portico-style stale-replay rejection stays.
- D-AUTH-2: **identity-intersection rule adopted as an Authorizer rule**: effective authority at every tool call = contract's allowed_tools INTERSECT the invoking human's standing permissions (from the Identity layer). A contract can never grant what its human principal lacks.
- D-AUTH-3: **just-in-time consent maps to the Human Gate**: a mid-run capability request is a gate item of kind `contract_checkpoint` (spec 07 already carries the kind); blanket pre-approval of guarded areas is banned — consistent with the existing no-loophole rule.
- D-AUTH-4: **M3/remote surface (GATE T)**: if the KB service is ever exposed remotely, it is an MCP OAuth 2.1 resource server per the 2026-07-28 spec (RFC 9728 metadata + RFC 8707 resource indicators), never static API keys; per-tenant audience binding composes with the hard tenant wall (M2 par.8).
- D-AUTH-5: watch (not adopt): Web Bot Auth (IETF draft) for cryptographic bot identity; SPIFFE-class workload attestation if AQueen agents ever run off the local machine. Local-first means infrastructure-asserted identity is currently trivial (same host) — the delta activates only with remote execution.

## 3. Net effect

Fifth pass closes two more open items by importing settled community designs: the vault file format (Item 26 — filesystem-as-memory with frontmatter + capped index) and the capability-token shape (Item 30 — OAuth-tuple with audience binding). The context-engineering evidence (negative returns on auto-generated files; ~150-instruction budgets) converts existing analyzer discipline into hard rules. Agent-auth standards land exactly where AQueen's invariants already pointed: short-lived, scoped, audience-bound, single-use authority with human-in-the-loop grants. Saturation is now genuine — remaining unknowns are empirical (GATE 0, bake-offs, budgets), not researchable.
