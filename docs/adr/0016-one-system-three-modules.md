# ADR 0016 — AQueen is ONE system of THREE modules (M1 engine / M2 knowledge / M3 talent app)

- Status: **Accepted** — supersedes [ADR-0015](0015-reframe-after-tariffhawk-death.md).
- Date: 2026-09-25 (recorded). **Decision date: 2026-07-06** (owner-confirmed), canonized in the MASTER v8.0 spec 2026-07-10.
- Deciders: Serg (owner confirmation against the `D:/ideas` vision corpus; register item **D-01**)
- Relates to: [ADR-0015](0015-reframe-after-tariffhawk-death.md) (the frame this replaces), [ADR-0012](0012-commercial-frame-internal-capability.md) (the retired promotion gate), [ADR-0014](0014-ratify-hand-rolled-durable-substrate.md) (unaffected, but see D-05 below), memory `project_aqueenapp_runtime`, evolution `backlog_aqueenapp_vertical_play`, ADO **AB#787** (this ADR), **AB#765** (bundle relocation + ADR renumbering)

## Context

ADR-0015 (2026-06-30) retired the AB#509 / W27 promotion gate after Tariff Hawk's death and reframed AQueenApp as **option D — a research artifact with a live O2 tripwire**. It named **option B** (re-point at a new primary bet) as the runner-up and set a **review trigger: the founder names a post-Tariff-Hawk #1 bet, or 2026-09-30, whichever first.**

That fork was answered six days later, and the repo was never told.

On **2026-07-06** the owner confirmed, against the `D:/ideas` vision corpus, that the three parallel tracks — the .NET control plane, the Python talent SaaS, and the knowledge layer — are **not competing visions but one product**. The decision was canonized on 2026-07-10 as the Identity Charter of the MASTER v8.0 specification:

> **AQueen is ONE system composed of THREE modules.** The earlier corpus described them as three competing "visions"; that framing is retired.
> — `01_spec/01_MASTER_v7_System.md:7` ("Identity Charter (resolves D-01)")

and restated as closed in the same bundle:

> D-01 is RESOLVED: one system, three modules (M1 engine / M2 knowledge / M3 talent app).
> — `01_spec/05_Open_Items.md:3`

The bundle also states, explicitly, that this resolves the question ADR-0012 had been waiting on:

> The identity question ADR-0012 was waiting on is resolved by MASTER v7 D-01 … The "internal vs commercial" fork is restated per-module: M1 = capability/infrastructure (no standalone commercialization claim); M3 = the commercial surface, gated by GATE T (buyer validation + compliance).
> — `02_gate_documents/ADR-015_GATE-A_closure.md:19` (now in repo as [`docs/spec-v8/02_gate_documents/ADR-0018_GATE-A_closure.md`](../spec-v8/02_gate_documents/ADR-0018_GATE-A_closure.md), renumbered by AB#765)

Until now this lived **only** in harness memory (`memory/project_aqueenapp_runtime.md`), in `evolution/backlog_aqueenapp_vertical_play.md`, and in the out-of-repo v8.0 bundle at `D:/ideas/AQueen_ALL_v8.0/AQueen_complete/`. The evolution entry flagged the gap itself — *"ADR-0012 … should be closed/superseded to record the one-product talent-vertical decision"* — and nobody did it.

**The cost of not writing it down.** Two separate sessions (2026-09-11 and 2026-09-25) read ADR-0015's 2026-09-30 review trigger, fused it with ADR-0012's dead promotion gate, and invented a live gate "needing a real chore named." Both spent effort selecting chores for a gate that had been retired three months earlier. A reader of the repo alone could not tell that the D-vs-B fork was already answered.

## Decision

**Record D-01 as repo canon: AQueen is one system of three modules, built in dependency order, enforced by gates — not a product with an undecided commercial frame.**

| Module | Name | Role | Status (as of this ADR) |
|---|---|---|---|
| **M1** | Governance Engine | Control plane: Task Contract → governed execution → deterministic verification → hash-chained ledger. Domain-agnostic. **This repo.** | PARTIALLY BUILT (.NET runtime + Python verifier spine) |
| **M2** | Knowledge Layer | Shared memory/evidence substrate: canonical vault + durable ledger, verify-then-remember, suspect-by-default reads. Serves M1 and M3. | DECIDED, not built — blocked on GATE 0 |
| **M3** | Talent Intelligence Application | First domain consumer: cited person-graph, "find me a person, with evidence." Sits on top of M1+M2. | SPECCED, not built — gated by GATE T |

Consequences that bind:

- **Dependency rule.** M3 depends on M1 and M2; M2 depends on M1's ledger; M1 depends on nothing. Build order **M1 → M2 → M3**, enforced by the gate ladder, not by intent.
- **The commercial question is answered per-module, not per-product.** **M1 makes no standalone commercialization claim** — it is capability/infrastructure. **M3 is the commercial surface** — wedge decided 2026-06-07, pricing locked $200/seat/mo, ~90%+ gross margin worked example, buyer-validation experiment designed with pass-bars (`01_spec/04_Module_M3_Talent.md:42`; bundle ADR-008 / AB#435 / AB#423) — and it cannot go live before **GATE T** (buyer-validation pass-bars + EU AI Act / NYC LL144 compliance). The O1-vs-O2 fork ADR-0012 posed, and the D-vs-B fork ADR-0015 posed, are both dissolved: each asked one question of the whole product where the answer differs by module.
- **Polyglot rule.** .NET owns execution facts (runtime, sealed contract, runtime ledger); Python owns judgment and evolution (verifier reference implementation, evolution ledger, KB layer); one event-envelope schema bridges them. The `.NET`↔`Python` split is the intended architecture, **not two rival products**.
- **One metric governs all three modules:** false-completion rate (primary), pass^k at k=4 as a −5pp non-regression guardrail. M1 calls the failure false-completion, M2 calls it serving a stale fact as truth, M3 calls it fabrication. Same defect, three costumes.

### What replaces the 2026-09-30 review trigger

ADR-0015's review trigger asked *"has the founder named a post-TH #1 bet — flip D to B?"* **That question is retired: the bet was named on 2026-07-06, and it is M3 on top of M1+M2.** There is nothing for 2026-09-30 to decide, and **no chore is owed on that date**.

What governs instead is the gate ladder (`01_spec/01_MASTER_v7_System.md` §4):

| Gate | Question | Blocks |
|---|---|---|
| **GATE 0** | Attribution dry-run passed? (48h protocol; can the benchmark attribute a false completion to spec / memory / verification source?) | M2 build; all ACP ablations |
| **GATE A** | Spine beats single-agent baseline on the 50-task benchmark, false-completion primary, pass^k ≥ −5pp? **Recorded: 0% vs 10.2%, pass^k −4.6pp → honesty-primary framing is canon.** | Coordination organs |
| **GATE B** | Does each organ individually beat prior baseline? | That organ staying in the tree |
| **GATE C (ACP)** | Panel beats single judge AND council threat model exists AND local scorer bake-off done? | Council default-on |
| **GATE T (M3)** | Buyer-validation pass-bars met AND compliance gate cleared? | Talent app go-live |

A gate is a **precondition on the next build step**, not a deadline on the project. That is the substantive difference from ADR-0012's promotion treadmill, and the reason ADR-0015's "no promotion treadmill" clause survives intact.

### Carried forward from ADR-0015, unchanged

- **The protected asset** is still the honesty-primary evaluation spine — false-completion as a first-class metric, deterministic re-verification of the agent's completion claims, over/under-rejection calibration, MAST failure-mode mapping. Under this ADR it is no longer merely "the reason not to archive"; it is **the shared guarantee all three modules inherit**, and what makes M3 credible at all ("a talent product that fabricates is a lawsuit, not a business").
- **Kill criteria** (`0015` § Kill criteria): eval spine **and** runtime untouched 60 days AND no external pull → archive; any month where AQueenApp hours exceed the actual #1 bet's with no consumer → sunk-cost relapse, stop and re-run. *Status at this ADR: not tripped — last commit `e9ea64b`, 2026-09-08.* The second criterion now reads differently and must be applied with care: M3 **is** the consumer, so "no consumer" means M3 is not being built — not that no consumer was ever named.
- **The O2 tripwire** (credible external pull on the honesty-eval methodology → fresh `/ceo-senior` pass) stays open, not pursued.

### Register bookkeeping

- **D-02** — *"record the spent gate as spent before any new build work."* **Closed by ADR-0015**, which retired the AB#509 / W27 gate on sound grounds. The v8.0 bundle's Open Decisions register (v1.0, 2026-07-06) still lists D-02 as open because it was written without sight of ADR-0015. No further action.
- **D-03** — the `.NET`↔`Python` seam ownership (canonical contract instance, ledger of record, verifier) — **still open**, and the key design question for M2/M3. The polyglot rule above constrains it but does not settle which side owns the *canonical* contract instance.
- **D-05** — hand-rolled vs adopted durable substrate ([ADR-0014](0014-ratify-hand-rolled-durable-substrate.md) vs the bundle's Control-Plane ADR-002) — **still open**, untouched here. One must supersede the other explicitly.

## Consequences

**Good.** The repo can now answer "what is this and what is it for" without harness memory. The per-module commercial framing retires a question that had been re-litigated three times (ADR-0012 O1/O2, ADR-0015 D/B, and twice informally in September). Gates replace deadlines, which matches how the work has actually proceeded since July.

**Costly.** The canonical specification still lives **outside the repo** at `D:/ideas/AQueen_ALL_v8.0/AQueen_complete/`, so this ADR cites paths a repo-only reader cannot open — the same class of defect it exists to fix, one level up. Relocation is **AB#765**. Until that lands, this ADR is the pointer, not the spec. _(Update 2026-10-20: AB#765 adopted the bundle into the repo at [`docs/spec-v8/`](../spec-v8/README.md). The reconciliation edits are listed in [`docs/spec-v8/ADOPTION.md`](../spec-v8/ADOPTION.md). Bundle-relative paths cited in this ADR resolve under `docs/spec-v8/`.)_

**Unresolved.** M2 is blocked on GATE 0, which has preliminary passes only (the true GATE 0 run is AB#764). M3 is specced but unbuilt, and its compliance surface (EU AI Act high-risk employment, enforceable 2026-08-02; NYC LL144) is real and gating. Naming the bet does not mean the bet is running.

## Review trigger

**GATE 0's true run reaching a verdict** (AB#764) — it unblocks or continues to block M2, which is the next real decision. Failing that, **2026-12-31**. The kill criteria above run continuously and do not wait for a review.

## Notes for the reader

- Two files in this directory both claim **ADR-0015** (`0015-reframe-after-tariffhawk-death.md`, this ADR's predecessor, and `0015-l2-judge-emits-score-not-verdict.md`). A third claimant exists in the v8.0 bundle (`ADR-015_GATE-A_closure.md`). Renumbering is scoped to **AB#765**; this ADR takes 0016 to avoid adding a fourth collision. _(Update 2026-10-20: AB#765 renumbered the bundle claimant to **ADR-0018**. The two repo-internal 0015 files remain; see `docs/spec-v8/ADOPTION.md`.)_
- The vision corpus that grounded the 2026-07-06 confirmation now sits at `D:/ideas/old/AQueen_redesign_analysis/` (created 2026-07-06, filed under `old/` on 2026-07-21 when the v8.0 bundle superseded it). Being in `old/` marks superseded *evidence*, not a reversed decision — v8.0 carries the same frame forward.
