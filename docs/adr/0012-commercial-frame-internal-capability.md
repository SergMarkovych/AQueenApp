# ADR 0012 — AQueenApp commercial frame: internal capability (Tariff Hawk a tripwire-gated consumer)

- Status: **Superseded by [ADR-0015](0015-reframe-after-tariffhawk-death.md)** (2026-06-30) — Tariff Hawk was KILLED+ARCHIVED 2026-06-09, collapsing this ADR's binding premise (bandwidth locked on TH; TH as O1's first consumer). The AB#509/W27 promotion gate is retired; AQueenApp is reframed as a research artifact with a live O2 tripwire. Body below is preserved as the historical record. _Original status:_ **Proposed** — leaning O1. Internal-value test ran 2026-06-04 (AB#277 / PR #36): **capability confirmed, force-multiplier NOT yet** — the first real chore net-cost time and exposed 3 runtime defects (AB#313/314/315, now all Closed). The unattended gate ran 2026-06-12 (AB#509) — not met, but never *fairly* tested; one bounded final gate by W27. See *Validation gate → Result (2026-06-12)*.
- Date: 2026-05-31
- Deciders: Serg (via a `/ceo-senior` strategic-decision pass)
- Relates to: [ADR-0011](0011-tariffhawk-as-domain-consumer.md) (the domain-pack API whose drift prompted this decision), `Documentation/TariffHawk/adr/0001-v4-mash-ferment-distill-staged.md` (the W27 tripwire), memory `project-aqueenapp-runtime`

## Context

AQueenApp's commercial framing had been **explicitly undecided**. Four candidate frames were on the table, none chosen:

1. **Internal tool only** — a personal agent runtime that accelerates other work; no commercial intent.
2. **OSS framework** — release Apache 2.0 as an alternative to LangGraph / AutoGen / CrewAI on the "bounded local decisions under contract" thesis.
3. **Tariff Hawk's runtime** — make AQueenApp the agent loop inside Tariff Hawk.
4. **Standalone spike-and-acquire** — pursue a separate acquisition on its own (dev-tools / agent-platform acquirers).

The forcing function: ADR-0011 (the `IDomainPack` extension API, with `TariffHawkDomainPack` as first consumer) started crystallizing **option 3 in code** without a committed strategic choice. The API was deliberately built domain-agnostic to preserve options 1/2/4 — but "defer" was no longer neutral, because code was quietly accreting an option-3 commitment.

**Binding constraint:** the founder is solo, and that bandwidth is **already committed to Tariff Hawk's locked 12–18mo spike-and-acquire**. AQueenApp competes with Tariff Hawk for the same scarce resource — founder hours. It is not capital-constrained (no-pay MVP, nothing external at stake) and not tech-constrained. This single constraint collapses the option space before any scoring.

## Decision

**AQueenApp is an internal capability (option 1).** Tariff Hawk may be its first consumer (option 3) — but **only through the domain-agnostic seam, and only if the W27 tripwire fires.** Options 2 (OSS framework) and 4 (standalone spike-and-acquire) are **declined this cycle.**

Rationale, by the binding constraint:
- **O4 eliminated** — a solo founder cannot run two simultaneous spike-and-acquire bets; it forecloses focus on the locked Tariff Hawk bet (the classic spread-thin failure).
- **O2 declined** — outside view: a solo, unfunded entrant into a crowded category (LangGraph/LangChain-backed, AutoGen/Microsoft, CrewAI/funded, plus a graveyard of dead solo frameworks) has no credible path to mattering, and the sustained maintenance burden diverts the locked bet. Near-one-way door (public release + abandonment burns credibility).
- **O1 + tripwire-gated O3** — O1 and O3 are not mutually exclusive: O3 is just O1 with a named first consumer. Committing O1 as the standing frame, with O3 reachable only via the tripwire, **dissolves the drift worry** — ADR-0011 serves O1 (a clean extension API is good internal-tool hygiene) and becomes O3 only when Tariff Hawk proves a concrete need.

The real risk is not the ADR-0011 API; it is **letting the W27 tripwire slip** — building `TariffHawkDomainPack` before Tariff Hawk has a real HS-code-audit need.

## Validation gate (added 2026-06-01 after /critic-senior)

The load-bearing assumption is **"AQueenApp's internal force-multiplier value is real and being realized"** — and it has only been *demonstrated* (v1 demo: fix a failing test), never realized on real work. That is load-bearing, unverified, and cheap to test, so it gates this decision:

- **Experiment (by W27):** point AQueenApp at ONE genuine chore on a live repo — a real failing test in `cross-rulings-bench` or AQueenApp itself, not a fixture — and measure whether it completes it AND saves time vs doing it by hand.
- **Pass** → promote this ADR to Accepted (O1 confirmed).
- **Fail** → O1 is a hobby-in-disguise; the honest fork is O2-for-credibility, a thin **thesis-out / framework-in** publication, or archive — re-run `/ceo-senior` on those; do NOT default to "internal capability."

**Result (2026-06-04 — AB#277 / PR #36).** The experiment ran AQueenApp on a real `cross-rulings-bench` chore (not the demo fixture). It **initially FAILED**, exposing three blocking runtime-verification defects the single-project demo had masked — AB#313 (build-artifact false "tests modified" abort), AB#314 (stale terminal Stop criteria), AB#315 (collateral edits). After fixes (PR #36), the same chore **reports Success**, 246/246 tests green. **Verdict: split.**
- The **capability** half is now **CONFIRMED** — AQueenApp runs a real repo chore correctly (once the defects the real run exposed are fixed).
- The **force-multiplier** half is **NOT yet confirmed** — this first real run *net-cost* time (it required a human debugging session to fix three defects), and AB#315 (the 14B model still makes collateral edits) is open, so the runtime isn't yet trustworthy for *unattended* real chores. This is the `/critic-senior` premortem confirmed: "the runtime was always almost-ready."

**Refined gate (supersedes the Pass/Fail above).** Neither promote nor reject yet. Promote to Accepted only after **(a)** PR #36 merges and AB#315 closes, then **(b)** one clean *unattended* real chore that nets time-saved (the tool *accelerates* work, not merely completes-after-debugging). If that stalls past W27 or fails, fall to the O2 / thesis-out / archive fork. Status stays **Proposed**.

Until that refined gate is met, the ONLY firm commitment is the drift guard below (no `TariffHawkDomainPack` before a real Tariff Hawk need — which already exists independently as the ADR-tariffhawk-0001 tripwire). `/critic-senior` also surfaced that "O2 is a reversible future move" may be **false** — OSS-framework relevance is time-boxed; the window may not reopen after Tariff Hawk's spike — and that O2's value is credibility/inbound, not revenue, so it was dismissed on the wrong axis. Keep O2 genuinely open pending the test.

**Result (2026-06-12 — AB#509: gate (b) attempted, NOT met, but never *fairly* tested).** Gate condition (a) is now MET — PR #36 merged and AB#313/314/315 are all Closed. Gate (b), the unattended time-saving run, was built (harness `tools/bench/run-unattended-chore.ps1`, `/critic-senior`-reviewed, merged in #59) and run three times against a real `cross-rulings-bench` chore. All three failed the gate — but each was confounded, so this is **not yet a fair test**:

- **Run 1** (qwen2.5-coder:7b, latent-bug chore): a *false* success — 0 edits, bug unchanged, because the Planner's auto-derived criteria (`tests-pass` + `tests-untouched`) were already satisfied by a buggy-but-green repo and even *forbade* the test the goal asked for (→ AB#520, AB#521).
- **Run 2** (7b, a fair red-test chore): genuine failure — the 7b looped `run_tests` 20× and never investigated or edited. Model floor (→ AB#519).
- **Run 3** (qwen2.5-coder:14b, same chore): the model **investigated correctly** (read the failing test, identified the target class) but the run **crashed on a missing Comms dependency** (`localhost:5080` refused → unhandled exception), not on anything the model did (→ AB#518).

The encouraging read: the blocker moved **outward from the model** each run — by run 3 the model was doing the right things, and the remaining blockers are cheap runtime/criteria fixes (AB#518–521), not intelligence.

**Final gate (the AB#510 call, 2026-06-12 — supersedes the refined gate above; hard deadline W27 = 2026-07-02).** Neither promote nor archive; status stays **Proposed**. Run ONE clean, fair test: fix **AB#518** (Comms-notify robustness) so a run completes with Comms down, then one unattended run with a capable model (14b/Claude) on a fair test-driven chore, harness-verified (AB#521).

- **Pass** (a real fix that nets time saved) → promote to **Accepted** (O1).
- **Fail, or not done by W27** → the gate is spent: fork to **O2 (OSS-for-credibility)** or archive — **no further internal iteration, no default-to-internal.**

This is one *bounded* iteration (≈1 day), not open-ended — the hard W27 date and the "no further iteration on fail" rule are the kill discipline. Load-bearing assumption: AB#518 + a capable model is enough; if the 14b *still* can't fix a fair chore after AB#518, that is the real fail signal. Tracked as ADO **AB#510**; backlog **AB#518–521**.

## Consequences

**Positive:**
- Preserves optionality (O2/O4 remain *future* moves; nothing here forecloses them irreversibly) while ending the passive code-drift toward O3.
- Keeps the solo founder's bandwidth on the one locked bet (Tariff Hawk); names the opportunity cost explicitly.
- Two-way door: AQueenApp can always be commercialized later if its internal-capability value proves out and bandwidth frees.

**Negative:**
- AQueenApp gets no commercialization attention this cycle — if the OSS-framework window is real and time-sensitive, declining O2 now may miss it.
- "Internal capability" has Low direct $ return; its value is leverage on other work, which is harder to measure than revenue.

**Mitigations:**
- The decline of O2/O4 is reversible — revisit if bandwidth frees (e.g. Tariff Hawk reaches its acquire outcome) or if AQueenApp's thesis gains external pull.
- The drift guard (below) keeps O3 honest so the domain-agnostic property — which preserves O2/O4 — is not eroded by a hardcoded Tariff Hawk coupling.

## Alternatives considered

- **O3 explicit (runner-up)** — deliberately make AQueenApp *the* Tariff Hawk runtime, accepting coupled release cadences. Rejected as the *primary* frame because it prematurely couples a still-optional capability to one product; kept as the runner-up to switch to if the W27 tripwire fires and the coupling proves load-bearing.
- **O2 OSS framework** — rejected on outside-view grounds (crowded, funded incumbents, solo-unsustainable) and constraint grounds (diverts the locked bet).
- **O4 standalone spike** — rejected: no solo capacity for a second simultaneous acquire bet.
- **O0 keep deferring** — rejected because, post-ADR-0011, deferring is not free: code was accreting an unexamined O3 commitment. An active O1 commitment with a drift guard is strictly better than passive defer.

## Kill criteria / drift guard

- **Mid-W27 (~2026-07-02):** if Tariff Hawk has surfaced no concrete domain-pack need, AB#77/78 drop to design-only (the ADR-tariffhawk-0001 tripwire). Honoring this is what keeps the frame in O1, not O3.
- Building `TariffHawkDomainPack` *before* a real Tariff Hawk HS-code-audit need exists → drift into O3; stop.
- AQueenApp goes unused for accelerating real work 30+ days → O1's load-bearing assumption ("it's a force-multiplier") is false; archive-or-reassess, do not commercialize.

## Review trigger

**2026-06-29** (Sprint W27 start — the domain-pack implementation decision point), with a lighter check at the 2026-06-24 review. Undated re-litigation is out of scope; revisit only at these triggers or on genuinely new information (e.g. a credible acquirer approach, or Tariff Hawk reaching its outcome and freeing bandwidth).
