# ADR 0012 — AQueenApp commercial frame: internal capability (Tariff Hawk a tripwire-gated consumer)

- Status: **Proposed** — leaning O1, pending an internal-value test (see *Validation gate*). Downgraded from Accepted on 2026-06-01 after a `/critic-senior` pass flagged the load-bearing assumption as untested.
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

Until the experiment runs, the ONLY firm commitment is the drift guard below (no `TariffHawkDomainPack` before a real Tariff Hawk need — which already exists independently as the ADR-tariffhawk-0001 tripwire). `/critic-senior` also surfaced that "O2 is a reversible future move" may be **false** — OSS-framework relevance is time-boxed; the window may not reopen after Tariff Hawk's spike — and that O2's value is credibility/inbound, not revenue, so it was dismissed on the wrong axis. Keep O2 genuinely open pending the test.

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
