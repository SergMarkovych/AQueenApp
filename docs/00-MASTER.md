# AQueen — Master Index

> Single entry point to the canon. Start here.

Status: **v1 delivered** — the agent runtime loop runs end-to-end behind an
HTTP API, re-architected into the house web-service architecture
([ADR-0005](adr/0005-re-architect-as-web-service.md)).

Post-v1: the **verifiable-work spine** (measurement + durability, AB#523) is
built and **GATE-A passed honesty-primary** ([06-metrics-contract.md](06-metrics-contract.md),
AB#533) — the spine eliminates false-completion without regressing `pass^k`. The
**memory layer** write-side has shipped (AB#562/720); its read/recall,
false-completion attribution, and Verifier provenance re-check are open
(AB#745–747). Durability is hand-rolled and ratified ([ADR-0014](adr/0014-ratify-hand-rolled-durable-substrate.md)).

---

## 1. What AQueen is

AQueen is an implementation of the **Ant Queen** architecture — a three-layer
agent runtime that separates workflow orchestration from runtime agent behavior,
exposed as an ASP.NET Core web service.

The thesis: **autonomy is bounded local decisions during execution under an
explicit contract**, not retry-on-failure orchestration. Planner + Healer is a
self-improving workflow; autonomy only appears when the system observes the
environment and decides what to do next under success criteria it cannot
unilaterally rewrite.

AQueen began as a local CLI agent runtime and was re-architected into a web
service following the organization's house architecture — see
[ADR-0005](adr/0005-re-architect-as-web-service.md). The agent engine was
preserved; it moved behind an HTTP layer.

## 2. The three layers

```
+-------------------------------------------------------------+
|  Deliberation Layer                                         |
|    Queen  ->  Planner  ->  Critic  ->  TaskGraph            |
|    (thinking, planning, decomposition, success criteria)    |
+-------------------------------------------------------------+
                          |
                          v   ExecutionContract (sealed, immutable)
                          |
+-------------------------------------------------------------+
|  Runtime Adaptive Execution Layer                           |
|    Execution Ant  <->  Environment                          |
|    observe -> interpret -> decide -> act -> verify -> loop  |
|    (local, bounded, fast; writes ExecutionLedger)           |
+-------------------------------------------------------------+
                          |
                          v   ExecutionLedger (append-only)
                          |
+-------------------------------------------------------------+
|  Repair & Learning Layer                                    |
|    Critic  ->  Healer  ->  Memory / Process Improvement     |
|    (post-action; failure analysis; learning candidates)     |
+-------------------------------------------------------------+
```

Cross-cutting: the **Model Gateway** mediates every LLM call; the **Action
Sandbox** sits at the Ant boundary inside the runtime layer. Both live under
`AQueenApp/Engine/`; the HTTP surface (`RunsController` + `RunFacade` +
background `RunExecutionService`) sits in front of the Queen.

## 3. Roles

The spec defines six roles. King's responsibility is folded into Planner (see
[ADR-0004](adr/0004-king-folded-into-planner-at-v1.md)) — the role exists in the
canon, not in code.

| Role | In v1 code? | Responsibility |
|---|---|---|
| **Queen** | yes (`AQueen.App.Engine.Deliberation.Queen`) | Orchestrates a run: Planner → Ant → Critic; writes the run tree. |
| **King** | **no** (folded into Planner) | Dispatcher: mode selection; constructs the ExecutionContract; assigns the Ant. |
| **Planner** | yes (`Deliberation.Planner`) | Goal → sealed ExecutionContract. v1 planning is a fixed template; also carries King's role. |
| **Execution Ant** | yes — `IdeAnt`; `BrowserAnt` throws `NotImplementedException` | Runs the observe-decide-act-verify loop; writes the ledger. |
| **Critic** | yes (`Repair.Critic`) | Post-run ledger review; verdict `pass / concerns / fail` via one LLM call. |
| **Healer** | yes (`Repair.Healer`) | Post-failure: writes the failure artifact. No auto-rewrites at v1. |

## 4. Canon index

| File | Status | Purpose |
|---|---|---|
| [00-MASTER.md](00-MASTER.md) | current | This document. |
| [03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) | **canon** | The architectural spec — three layers, ExecutionContract, runtime loop, safety rules. Delivery-mechanism-agnostic; unchanged by the re-architecture. |
| [03-execution-truth.md](03-execution-truth.md) | **canon** | Typed schemas: `ExecutionContract`, `ExecutionLedgerEntry`, `FailureHandling`, `Outcome`. JSONL storage at `runs/<runId>/`. |
| [03-runtime-security.md](03-runtime-security.md) | **canon** | Model Gateway surface, Anthropic SDK translation, prompt caching, secret broker, audit log, retry policy, Action Sandbox enforcement. |
| [04-v0-plan.md](04-v0-plan.md) | **delivered** | What v1 ships, in HTTP-API framing. |
| [05-progress.md](05-progress.md) | **rolling** | Append-only journal of post-v1 work + live-run findings + ranked next steps. |
| [06-metrics-contract.md](06-metrics-contract.md) | **accepted** | The referee: `pass^k`, `false-completion-rate` (primary), auditability; the honesty-primary gate rule (AB#533). |
| `01-identity-layer.md` | **planned** (not yet written) | What an Ant *is* — persistence, capabilities, lineage. |
| `01-process-layer.md` | **planned** (not yet written) | Full workflow lifecycle, stage transitions, claim/outcome events. |
| `01-knowledge-layer.md` | **partially built, spec not yet written** | Memory layer WRITE-side shipped (AB#562/720): `MemoryEvent` append-only, single-writer `IMemoryWriter`, conflict-surfaced, provenance via `SourceRunId`, recorded post-verify. OPEN: cross-run recall (AB#746), FC attribution instrument (AB#745), Verifier provenance re-check (AB#747). |
| `02-critic.md` | **planned** (not yet written) | Critic review heuristics (v1 uses a single LLM call; see `Engine/Repair/Critic.cs`). |
| `02-pheromone.md` | **deferred indefinitely** (not written) | Inter-Ant coordination. v1 has one Ant. |
| [spec-v8/README.md](spec-v8/README.md) | **canon (imported, AB#765)** | The MASTER v8.0 specification bundle (2026-07-20), the system-level canon behind [ADR-0016](adr/0016-one-system-three-modules.md). It covers one system / three modules, invariants, and gates 0/A/B/C/T. Entry points: [system spec](spec-v8/01_spec/01_MASTER_v7_System.md), [M1 engine](spec-v8/01_spec/02_Module_M1_Engine.md), [M2 knowledge](spec-v8/01_spec/03_Module_M2_Knowledge.md), [M3 talent](spec-v8/01_spec/04_Module_M3_Talent.md), [open items](spec-v8/01_spec/05_Open_Items.md), [local-model context pack](spec-v8/01_spec/09_Local_Model_Context_Pack.md), [GATE 0 protocol](spec-v8/02_gate_documents/GATE0_attribution_dryrun_protocol.md), [gap analysis](spec-v8/04_gap_analysis/05_Implementation_Gap_Analysis_2026-07-21.md). The defects reconciled at adoption are listed in [spec-v8/ADOPTION.md](spec-v8/ADOPTION.md). Known recorded deviation: [ADR-0017](adr/0017-termination-precedence-deviates-from-spec-08.md) (spec 08 §3). |

> Namespace note: the three `03-*` specs were written when the engine lived in
> `AQueen.Host.*` / `AQueen.Core.*`. After the re-architecture the equivalents
> are `AQueen.App.Engine.*` (engine) and `AQueen.Types.*` (the typed records).
> The designs are unchanged — only the namespaces moved.

## 5. ADR index

| ADR | Status | Decision |
|---|---|---|
| [0001](adr/0001-dotnet-10-only-at-v1.md) | Accepted — superseded in part by 0005 | .NET 10 only; Python and React deferred. ("Local learning vehicle" framing superseded.) |
| [0002](adr/0002-claude-only-via-anthropic-sdk.md) | Accepted | Claude-only via the Anthropic .NET SDK; the Gateway is auth+audit+retry, not provider abstraction. |
| [0003](adr/0003-markdown-specs-co-located.md) | Accepted | Markdown specs co-located with code. |
| [0004](adr/0004-king-folded-into-planner-at-v1.md) | Accepted | King folded into Planner; extraction triggers documented. |
| [0005](adr/0005-re-architect-as-web-service.md) | Accepted | Re-architect as a web service in the house architecture; async run API (202 + poll). |
| [0006](adr/0006-hybrid-persistence.md) | Accepted | Hybrid persistence: EF run index over SQLite, JSONL ledgers on disk. |
| [0007](adr/0007-ollama-as-optional-provider.md) | Accepted — supersedes 0002 in part | Ollama as a second `IModelGateway` provider for local-model runs. |
| [0008](adr/0008-llama-cpp-as-third-provider.md) | Accepted | llama.cpp + speculative decoding as a third provider for token-heavy workloads. |
| [0009](adr/0009-semantic-quality-grading.md) | Accepted | Semantic quality grading of outcomes (SemanticGrader) alongside mechanical success. |
| [0010](adr/0010-ambiguous-goal-fixtures.md) | Accepted | Ambiguous-goal fixtures; contract widens the edit-bound for exploratory goals. |
| [0011](adr/0011-tariffhawk-as-domain-consumer.md) | Accepted | Tariff Hawk as the first `IDomainPack` consumer; runtime stays domain-agnostic. |
| [0012](adr/0012-commercial-frame-internal-capability.md) | Superseded by 0015 | Commercial frame: internal-capability (O1) leaning; gated on an unattended time-saving run. Gate retired 2026-06-30, never met. |
| [0013](adr/0013-claude-cli-as-fourth-provider.md) | Accepted | Claude CLI as a fourth provider for capability escalation on hard steps. |
| [0014](adr/0014-ratify-hand-rolled-durable-substrate.md) | Accepted | Keep the hand-rolled durable-execution substrate; supersede spec ADR-002 ("adopt an engine"); tripwire-gated. |
| [0015-a](adr/0015-reframe-after-tariffhawk-death.md) | Superseded by 0016 | Reframe after Tariff Hawk's death: research artifact, O2 tripwire; AB#509/W27 promotion gate retired. |
| [0015-b](adr/0015-l2-judge-emits-score-not-verdict.md) | Accepted | L2 judge emits a score, not a verdict (score-on-floor hybrid). Number collides with 0015-a. The collision is still open: AB#765 renumbered only the bundle claimant (now 0018), and renumbering this pair is a follow-up (see [spec-v8/ADOPTION.md](spec-v8/ADOPTION.md)). |
| [0016](adr/0016-one-system-three-modules.md) | Accepted | AQueen is ONE system of THREE modules (M1 engine / M2 knowledge / M3 talent app); commercial frame answered per-module; gate ladder 0/A/B/C/T replaces the promotion treadmill. |
| [0017](adr/0017-termination-precedence-deviates-from-spec-08.md) | Accepted | Termination precedence deviates from spec 08 §3: budgets and failure conditions still precede done, but a verified pass outranks the stall tripwires and terminal re-verify (AB#725) can promote a walled run to Success, except on resource caps (AB#794, which also adds `Outcome.PromotedFrom`); revisit when AB#767's no-progress stop is enabled. |
| [0018](spec-v8/02_gate_documents/ADR-0018_GATE-A_closure.md) | Accepted | GATE-A / ADR-0012 gate closure recorded as spent; honesty-primary baseline (false-completion 0% vs 10.2%, pass^k −4.6pp). This was bundle ADR-015, renumbered at adoption (AB#765). It lives in the imported spec bundle, not `adr/`. Its ledger event (`gate-72e080c878ab`) keeps the original `ADR-015` id. |
| [0021](adr/0021-durable-telegram-binding-and-resumable-pause.md) | Accepted | Persist the Telegram run binding (channel, topic, owner-bound, notified) and inbound receipts in the EF index; dedupe inbox replay by Comms message id; AwaitingInputTimedOut becomes a non-terminal `Paused` state, resumed by writing the answer into the journal (TTL, channel-scoped, no single-awaiter fallback). AB#807. |
| [0022](adr/0022-contract-compiler-in-live-run-path.md) | Accepted (amended by 0025 AD-1, AD-2) | Intent compiler in the live run path (AB#766), in three modes `Off \| Shadow \| Live`. It runs in the Queen's deliberation phase, never in the facade. Shadow ships first; Live becomes the default only after the acceptance gate. Planner stays the only scaffold builder and the `Off` fallback. Clarify goes to the owner channel and stops the run (Stopped, nothing guessed) when unanswered (`clarify_timeout`) or undeliverable (`clarify_undeliverable`); refuse ends the run Failed with a reason code from a closed catalogue. |
| [0023](adr/0023-risk-tiered-governance-lanes.md) | Accepted | Governance tiered by risk class (AB#715). Effective class = max(declared, deterministic floor). Effective `low` selects the Light lane, which keeps every deterministic check and skips only the LLM-judgment layers (L2 judge, SemanticGrader, Gate-1, divergence probe), covered by a post-hoc L2 audit (every accepted Light run while the owner hint is the only route to Low). Every other class runs the Full lane. Runner-up: a third orchestrator. |
| [0024](adr/0024-run-code-isolation.md) | Accepted | Run-code isolation (AB#845): every agent-executed command goes through one launcher, runs in a kill-on-close job object and, in Phase 3, as a dedicated low-privilege local user. The ledger HMAC key moves from HKCU into a host-only DPAPI store, and the run tree moves to a host-only dir. Four PRs, cheapest first: tree kill, secret move, run identity, then verified attestation for the Light lane. Runner-up: a container per run, which becomes the path for App Service. |
| [0025](adr/0025-feature-building-tasks.md) | Accepted (AD-1, AD-2 agreed by AB#766 with conditions) | Feature-building tasks (AB#860) as a regular SDLC flow for the owner (Requirements → Design → Build → Verify → Review → Ship, with Keep/Discard; "Fix a bug" stays a short path), on top of ADR-0022 `Live` behind `FeatureTasks:Enabled`. Underneath: each criterion maps to new agent-written tests that fail an assertion on the run-start behaviour (old code or a neutralised shim; compile-red never counts), pass at the end and execute the changed lines. The old suite is proven by test id: every baseline test ran and passed, and zero tests run is a failure. Build configuration is frozen. The judge scores the goal; prose-only criteria are judged (reject-only) and flagged. Add-only tests under the flag (amends 0022 §8). The goal reaches the Ant, Gate-1, critic and judge. An empty folder gets a host `dotnet new --no-restore` scaffold. An async, ledgered dry-run preview (amends 0022 Option C) catches vague goals before spend. First slice: FB2 with an owner-set kind and no preview. `Off` stays byte-identical, apart from a standalone zero-tests fix. Built so far (2026-10-28): Phase 0, Phase 1 (by AB#766), Keep / Discard, `create_file` and the assertion canary; nothing behind `FeatureTasks:Enabled` yet. |

## 6. Build phases

The project was built in two arcs: the original CLI runtime (Phases 0–3.3), then
the web-service re-architecture (Phases A–G). The CLI-arc history lives only in
the archived `D:\Git\AQueen` repo; this repo's history starts at the scaffold.

| Phase | Output |
|---|---|
| A — Scaffold | 7-project house solution via the `create-dotnet-app` skill. |
| B — Types | `AQueen.Core` → `AQueenTypes` (`AQueen.Types.*`); Core tests → MSTest. |
| C — Engine port | Agent engine → `AQueenApp/Engine/` (`AQueen.App.Engine.*`); DI wiring. |
| C2 — Runtime loop | `Planner` / `IdeAnt` loop / `Critic` / `Healer` / `Queen` implemented; `RunStore`; the end-to-end `RuntimeLoopTests`. |
| D — HTTP surface | `RunsController` + `RunFacade` + background `RunExecutionService`; async 202 + poll; Sample scaffolding removed. |
| E — Persistence | EF run index (`EfRunIndex`) over SQLite; `InitialRunIndex` migration; startup migrate. |
| F — Tests + docs | Host tests ported to MSTest; `docs/` moved into the repo. |
| G — ADRs + docs | ADR-0005 / 0006; ADR-0001 amended; this index + the v0-plan rewritten for the web-service framing. |

## 7. Reading order for newcomers

1. [../README.md](../README.md) — what AQueen is in one minute.
2. [04-v0-plan.md](04-v0-plan.md) — what v1 delivers and how the HTTP surface works.
3. [03-runtime-adaptive-execution.md](03-runtime-adaptive-execution.md) — the architectural canon.
4. [03-execution-truth.md](03-execution-truth.md) — the typed schemas everything binds to.
5. [03-runtime-security.md](03-runtime-security.md) — the two enforcement boundaries (Model Gateway, Action Sandbox).
6. [adr/](adr/) — the locked decisions, in numerical order; 0005 explains the re-architecture.

## 8. Open questions tracked at the project level

- **LLM-backed Planner.** v1 planning is a fixed template — fine while the goal
  is always "make the fixture's failing test pass." Real goal decomposition is a
  later concern.
- **Pricing table accuracy.** `ModelPricingTable` carries working approximations
  of Claude pricing; the source of truth is anthropic.com/pricing, updated by PR.
- **Token/cost budget defaults.** 200k tokens / $1.00 USD per run — starting
  defaults; real numbers come from observing actual runs.
- **WebApplicationFactory integration test.** The HTTP boot was verified
  manually; a full in-process HTTP test is not yet written.

## 9. Change discipline for this document

- New ADRs append to §5; superseded ADRs keep their row with Status updated.
- Spec status changes update both the Status column and the link in §4.
- This file is the single source of truth for project state.
