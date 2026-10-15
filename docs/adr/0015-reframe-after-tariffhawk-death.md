# ADR 0015 — AQueenApp reframed after Tariff Hawk's death: research artifact, not internal-capability-on-a-deadline

- Status: **Superseded by [ADR-0016](0016-one-system-three-modules.md)** (2026-09-25) — the option-D-vs-option-B fork below was answered on **2026-07-06**: one system, three modules (M1 engine / M2 knowledge / M3 talent app), the bet re-pointed at M3. The **2026-09-30 review trigger is retired — nothing is owed on that date.** The protected asset (honesty-primary eval spine), the kill criteria, and the O2 tripwire all carry forward into ADR-0016 unchanged. Body below preserved as the historical record. _Original status:_ **Accepted** — supersedes [ADR-0012](0012-commercial-frame-internal-capability.md).
- Date: 2026-06-30
- Deciders: Serg (via a `/ceo-senior` strategic-decision pass)
- Relates to: [ADR-0012](0012-commercial-frame-internal-capability.md) (the frame this replaces), [ADR-0011](0011-tariffhawk-as-domain-consumer.md) (the domain-pack API whose consumer is now gone), memory `project_tariffhawk_vertical_bet` (the kill), `project_aqueenapp_runtime`

## Context

ADR-0012 committed AQueenApp as an **internal capability (O1)** with **Tariff Hawk as its tripwire-gated first consumer (O3)**, declining O2 (OSS framework) and O4 (standalone spike). That decision rested on **one binding constraint**, stated explicitly: *the solo founder's bandwidth is locked on Tariff Hawk's 12–18mo spike-and-acquire.* Every rejection followed from it — O2/O4 were declined because they would divert the locked TH bet, and O1's entire value was "accelerate my other work," where the other work **was** Tariff Hawk. ADR-0012 gated its own promotion on AB#509: one clean *unattended* real chore that nets time saved, hard deadline W27 (~2026-07-02).

**New information (the revisit trigger ADR-0012 itself named):** Tariff Hawk was **KILLED + ARCHIVED on 2026-06-09** (a free equivalent shipped by an incumbent; see memory `project_tariffhawk_vertical_bet`). ADR-0012's *Review trigger* section explicitly listed "Tariff Hawk reaching its outcome and freeing bandwidth" as a condition to revisit. It reached its outcome.

Both halves of ADR-0012's premise are therefore void:
- **O1's first consumer is gone** — the promotion gate (AB#509) would measure a time-saving on work that no longer exists.
- **The binding constraint dissolved** — "don't divert the locked TH bet" was the sole reason O2/O4 were declined; there is no locked bet to divert.

This is not a parameter that drifted; it is the load-bearing frame collapsing. Per Grove, continuing the old playbook (run the gate, chase O1 promotion) is itself the mistake — the metric that signalled "winning" (does it accelerate TH?) no longer means anything. The sunk-cost test is decisive: *deciding today, TH already dead, would we build an internal runtime to accelerate TH?* No.

## Decision

**AQueenApp is reframed from "internal capability on a promotion deadline" to a research artifact with a live O2 tripwire (option D).** The AB#509 / W27 O1-promotion gate is **retired** — it proves ROI for a consumer that no longer exists.

Concretely:
- **No promotion treadmill, no drift guard.** Both existed to serve the O1/O3-for-TariffHawk frame. Work on AQueenApp continues only when it is genuinely the most valuable/interesting thing, with no obligation to prove a deadline ROI.
- **Protect the one real asset:** the **honesty-primary evaluation spine** — false-completion as a first-class metric, deterministic re-verification of the agent's completion claims, over-rejection/under-rejection calibration (see the 2026-06-30 GATE-A held-out verification, AB#733), and MAST failure-mode mapping. This is differentiated: mainstream agent frameworks (LangGraph, AutoGen, CrewAI) measure *did the pipeline run*, not *did the agent lie about finishing*. That IP is why the answer is not "archive."
- **O2 stays OPEN, not pursued.** A thesis-out / OSS-for-credibility play on the "bounded local decisions under contract + honesty-primary eval" wedge is kept alive as a tripwire, not launched — launching is semi-irreversible and rests on an untested assumption (external pull).

## Runner-up (the named review trigger)

**Option B — re-point O1 at a new primary bet.** If the founder names a current #1 bet that AQueenApp would measurably accelerate, the internal-capability frame regains a job, aimed at the new target. This is *better* than D **if that bet exists**; it is not chosen now only because no post-TH primary bet has been named. Naming one flips D → B.

## Options considered

| Option | Verdict |
|---|---|
| **A. Persevere as-is** (run AB#509, chase O1 promotion) | Rejected — proves ROI for a dead consumer; sunk-cost gravity dressed as momentum. |
| **B. Re-point O1 at a new consumer** | Runner-up — correct *iff* a current primary bet exists; unknown, so it is the review trigger, not the decision. |
| **C. Reopen O2 (OSS/thesis-out) now** | Deferred to tripwire — semi-irreversible (publish-then-abandon burns credibility); load-bearing assumption (external pull) untested. |
| **D. Research artifact + O2 tripwire** | **Chosen** — stops the sunk-cost bleed while preserving the eval IP's option value; reversible. |
| **E. Archive** | Rejected — discards the eval IP for an attention saving D already captures more cheaply. |

## Consequences

**Positive:**
- Ends the sunk-cost gate-iteration immediately; no hours spent proving ROI for a dead consumer.
- Preserves the differentiated eval IP and keeps O2 reversible-open.
- Honest framing: AQueenApp is named as a research vehicle, not a force-multiplier with an unmet deadline.

**Negative:**
- No commercialization attention this cycle; if the OSS/eval-methodology window is time-sensitive (as `/critic-senior` warned in ADR-0012), demoting may miss it — mitigated by keeping the O2 tripwire live rather than declining it.
- "Research artifact" has no direct return; its value is optionality, which is harder to defend against a future "why are we still doing this."

## Kill criteria / drift guard

- Eval spine **and** runtime untouched for **60 days** AND no external pull signal → **archive**. (ADR-0012's "unused 30+ days → archive-or-reassess," extended to 60 given the IP value.)
- Any month where AQueenApp work exceeds the founder's actual #1 bet in hours, with no consumer → sunk-cost relapse; stop and re-run this ADR.

## O2 tripwire (upgrade condition)

A **credible external pull** — someone cites/requests the honesty-eval methodology, a paper/talk slot, or inbound on the "bounded local decisions under contract" thesis → promote **C** via a fresh `/ceo-senior` pass. Until then O2 is open, not pursued.

## Review trigger

**The moment the founder names a post-Tariff-Hawk #1 bet** (flips to B), **or 2026-09-30**, whichever first. Undated re-litigation is out of scope.
