# ADR-0018 — GATE-A / ADR-0012 Gate Closure (Honesty-Primary Baseline)

Status: **Accepted** · Date: 2026-07-10 · Supersedes: the open state of ADR-0012; reframes GATE-A per the recorded measurement.

> **Renumbered at repo adoption (2026-10-20, AB#765).** This document was **ADR-015** in the v8.0 bundle. That number collided with repo [ADR-0015](../../adr/0015-reframe-after-tariffhawk-death.md), a different document, so this one took 0018, the next free repo ADR number. The ledger record below and the event already appended keep the original identifiers (`"adr": "ADR-015"`, `decision_id="ADR-015-CLOSE"`, directory `03_gate0_harness/adr015_ledger/`). They were not rewritten, because the ledger is hash-chained and append-only. Read `ADR-015` in those identifiers as this document.

---

## Context

ADR-0012 ("commercial frame / internal capability") was held **Proposed** across three failed validation attempts (AB#277 split verdict; AB#509 not-met-but-never-fairly-tested; AB#510 final W27 push). Its own rule forbade defaulting to "internal" without an explicit decision. The W27 deadline (**2026-07-02**) passed with no recorded outcome. Meanwhile GATE-A produced a definitive empirical result (AB#533, `06-metrics-contract.md §3`):

- **False-completion rate: 0% (governed) vs 10.2% (naked baseline)** — the spine eliminates false completion.
- **pass^k: −4.6pp vs naked baseline** — the spine does not lift capability.
- Consequence already enacted in the metrics contract: pass^k demoted to a −5pp non-regression guardrail; **false-completion rate is the deciding metric**.

## Decision

1. **The gate is recorded as SPENT** as of 2026-07-02. No further extensions; the three-attempt history is closed.
2. **The strategic baseline is honesty-primary**: AQueen's proven value is making agents honest about success, not making them more capable. All subsequent component admissions are judged on the false-completion metric first, pass^k guardrail second.
3. **The identity question ADR-0012 was waiting on is resolved by MASTER v7 D-01**: one system, three modules (M1 engine / M2 knowledge / M3 talent app). The "internal vs commercial" fork is restated per-module: M1 = capability/infrastructure (no standalone commercialization claim); M3 = the commercial surface, gated by GATE T (buyer validation + compliance).
4. The 2026-07-02..2026-07-10 gap between deadline and this record is acknowledged as a process miss; the corrective rule: **a gate with a deadline auto-emits an ESCALATED ledger event on expiry** (Human Gate must close it explicitly).

## Consequences

- (+) Drift stops: no more building against an unresolved frame; every doc citing ADR-0012 "Proposed" now cites this ADR.
- (+) The −4.6pp pass^k regression becomes a tracked debt item (attribution pass over the existing 637 runs, Open Items #22), not an ambient anxiety.
- (−) Any future commercialization of M1 itself requires a new ADR with new evidence.

## Ledger event (append verbatim)

```json
{
  "kind": "gate_decision_record",
  "scope": "aqueen",
  "payload": {
    "gate": "GATE-A/ADR-0012",
    "decision": "spent_and_closed",
    "baseline": "honesty-primary",
    "evidence": {"false_completion": "0% vs 10.2%", "pass_k_delta": "-4.6pp", "source": "AB#533"},
    "decided_by": "owner",
    "adr": "ADR-015"
  }
}
```

## Execution record (2026-07-20)
APPENDED. Event gate-72e080c878ab, seq 0, chain-valid, in `03_gate0_harness/adr015_ledger/`.
The JSON block above predates schema strictness (actor.kind, payload shape);
the canonical form is `LedgerAppender.append_gate_decision(decision_id="ADR-015-CLOSE", ...)`
as recorded in the harness README. Status: CLOSED.
