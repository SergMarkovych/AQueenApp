# AQueen — Open Decisions Register (v1.0, 2026-07-06)

Decisions only the owner can make. Each blocks specific gaps. Format: question → options → what each option implies → recommendation basis (facts only; the call is yours).

---

## D-01 — Which AQueen? (blocks GAP-A01; blocks everything downstream)

**Question:** Are Vision A (.NET control plane, shipped), Vision B (Python talent SaaS, specced), and Vision C (knowledge layer, decided) one product, sequential bets, or divergent explorations?

**Options:**
- **Path A — ship the Control Plane's thin differentiator.** Finish Phase 0/1 honestly (contract + validated verifier + false-completion number on a powered gold set) and accept the spec's pre-committed outcome either way. End products: honesty middleware or an OSS agent-honesty benchmark.
- **Path B — build the talent vertical.** The only path with a business model ($200/seat, ~90% margin, designed buyer-validation experiment). Compliance surface (EU AI Act / NYC LL144) is real and gating.
- **Path C — A serves B.** The polyglot design realized: .NET governed engine under the Python KB layer, meeting at a defined boundary. Cost = designing the seam (D-03).
- **Path D — archive/harvest.** Extract durable-replay substrate, sandbox, dual-gate protocol, false-completion instrumentation as libraries; retire the product ambition.

**Fact worth weighing:** GATE-A's empirical result says the spine's real, proven value is honesty (0% vs 10.2% false completion), not capability lift. Path A and Path C are the two paths consistent with that evidence; Path B needs the same honesty spine underneath to be credible ("cited, verified, abstains").

## D-02 — Record the spent gate (blocks GAP-A02)

ADR-0012's W27 deadline (2026-07-02) passed with no recorded outcome across three validation attempts. The project's own rule forbids defaulting to "internal." **Decision needed:** record the gate as spent (and choose the resulting strategic baseline) before any new build work. This is a bookkeeping decision with strategic teeth — skipping it repeats the exact drift the gates exist to prevent.

## D-03 — The .NET ↔ Python seam (blocks GAP-A03, GAP-F03)

**Question:** at the boundary, which side owns (a) the Task Contract instance, (b) the ledger of record, (c) the verifier/Critic?

**Constraint set:** the .NET runtime is the execution source-of-truth today; the Python side owns the locked Dual-Gate reference implementation and the locked Evolution Ledger. A clean answer that matches the existing invariants: **.NET owns execution facts (runtime ledger), Python owns judgment and evolution (verification records, evolution ledger), and one envelope schema bridges them** — but ownership of the *canonical* contract instance must be picked explicitly.

## D-04 — Business intent (blocks GAP-A04)

Internal capability / OSS / commercial. Vision B is the only revenue path; Vision A explicitly declined commercialization. Determines whether multi-tenancy, compliance, and retention (GAP-D04) enter scope at all.

## D-05 — Durable substrate: hand-rolled or adopted (blocks GAP-F02)

ADR-0014 (ratify hand-rolled) vs Control-Plane ADR-002 (adopt Temporal/LangGraph/DBOS; CI-forbid hand-rolled replay). One must supersede the other explicitly. Relevant fact: the hand-rolled substrate is described in the code analysis as one of the genuinely well-engineered parts; the counterargument is maintenance cost and the assemble-over-build invariant.

## D-06 — ACP enablement preconditions (gates the council)

Per ACP §7 the council is off until it beats the single-judge baseline. This register adds two more preconditions surfaced by the gap analysis: a council threat model (GAP-D01) and a local scorer bake-off (GAP-E01). **Decision needed:** confirm these two as blocking preconditions alongside the benchmark gate.

## D-07 — Attribution methodology: assemble or invent (affects GAP-C01)

Public failure-attribution benchmarks now exist. **Decision needed:** run the 48-hour dry-run against an assembled methodology (recommended by the assemble-over-build invariant) or a bespoke one. Low-stakes decision, but it sets the dry-run's scope.
