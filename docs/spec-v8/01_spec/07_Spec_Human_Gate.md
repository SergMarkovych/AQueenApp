# AQueen Spec — Human Gate Protocol (v1.0)

Status: Canon (Tier 1.2) · Layer: Identity/Governance (M1) · The terminal authority in every invariant.

---

## 1. What routes to the gate

| Source | Trigger |
|---|---|
| Dual-Gate aggregation | verdict = `uncertain` |
| Council (ACP) | spread > sigma_max (escalation, doubles as spec-failure detector) |
| Council/analyzer | any `rule_change_proposal` (invariant 4) |
| Compiler | governance-weakening intent (refusal review) |
| M2 | borderline entity merges; suspect-flag disputes |
| Gate timers | any expired gate deadline (ADR-0018, formerly ADR-015, corrective rule: auto-ESCALATED) |
| Task Contract | `human_gate_policy` explicit checkpoints (risk-class driven) |

## 2. Queue data model (JSON Schema 2020-12, additionalProperties: false)

```json
{
  "gate_item_id": "uuid",
  "scope": "string",
  "kind": "verdict_uncertain | council_escalation | rule_change_proposal | compiler_refusal_review | memory_merge | expired_gate | contract_checkpoint",
  "subject_ref": "content hash of the thing being decided",
  "evidence_refs": ["sha256"],
  "created_seq": "int",
  "deadline": "iso8601 (policy per kind)",
  "priority": "gate_critical | elevated | routine",
  "status": "open | decided | expired"
}
```

## 3. Decision semantics

Allowed decisions: **approve | reject | amend | defer**.
- `approve` / `reject` — terminal; emits `gate_decision_record` (the golden signal).
- `amend` — approve with modifications; the amendment is content-addressed and the diff is part of the record (an amended rule proposal is a NEW proposal authored by the human).
- `defer` — one allowed re-queue with extended deadline; a second defer converts to `reject`.

**Timeout = reject. Never auto-accept.** An expired item emits `gate_decision_record{decision: reject, decided_by: timeout}`. This is the system-wide default; a Task Contract may set a stricter policy (e.g. abort run on any pending gate item) but never a looser one.

## 4. Decision record (already in ledger vocabulary; binding restated)

`gate_decision_record` carries: item ref, decision, decided_by (human id | timeout), rationale (bounded free text, <= 600 chars), evidence refs, seq. It is append-only, hash-chained, and is the **only** event type that can change rules or accept uncertain work.

## 5. SLAs and metrics (join the metrics contract)

- `gate_latency` — created_seq -> decision, per kind (report p50/p95).
- `escalation_precision` — share of council escalations a human confirms as genuine ambiguity (already an ACP metric; the gate is where it's measured).
- `timeout_rate` — expired/total; a rising timeout rate is a governance-capacity alarm, surfaced weekly.
- Queue depth by priority; gate_critical items page immediately (local notification), routine items batch daily.

## 6. Interface (minimal, local-first)

v1 is a CLI + one JSONL queue file per scope (`gate/queue.jsonl`), decisions appended via `gate decide <item_id> <decision>`; a read-only HTML digest is generated per day. No web service required before M3. All operations produce ledger events; the queue file is a read-model rebuildable from the ledger.

## 7. Acceptance

- Timeout fixture: an item past deadline yields reject-by-timeout, never accept.
- Tamper fixture: a decision without a matching queue item is rejected at append.
- Rule-change fixture: a `rule_change_proposal` reaching `applied` state without a `gate_decision_record{approve}` in its chain fails ledger replay validation (CI).
- Amend fixture: amended proposal hash differs from original and both are chained.
