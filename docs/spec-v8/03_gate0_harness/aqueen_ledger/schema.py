"""AQueen Evolution Ledger — canonical event schema (single source of truth).

One combined JSON Schema (draft 2020-12) for the common envelope + a discriminated
`oneOf` over the six event-type payloads. We keep the schema as a Python dict here
and dump it to schemas/aqueen_event.schema.json so the .json can never drift / contain
hand-typed JSON errors.

Locked decisions (see AQueen_Persistence_3lens_decision.md):
  FORMAT  : JSONL append-only, draft 2020-12, OTel gen_ai.*-aligned naming, content_ref not inline.
  WHAT    : six event types; verification.evidence_ref is MANDATORY; false_completion_flag present.
  INTEGRITY: every event carries prev_hash + hash (HMAC-SHA256 chain).
"""

SCHEMA_VERSION = "0.1.0"

EVENT_TYPES = [
    "task_record",
    "artifact_record",
    "verification_record",
    "gate_decision_record",
    "rule_snapshot_record",
    "rule_change_proposal",
]

_hash64 = {"type": "string", "pattern": "^[0-9a-f]{64}$"}

_ref_obj = {
    "type": "object",
    "additionalProperties": False,
    "required": ["sha256", "store_path"],
    "properties": {
        "sha256": _hash64,
        "store_path": {"type": "string", "minLength": 1},
        "media_type": {"type": "string"},
        "bytes": {"type": "integer", "minimum": 0},
    },
}

_payload_task = {
    "type": "object",
    "additionalProperties": False,
    "required": ["task_id", "category", "runtime", "inputs_digest"],
    "properties": {
        "task_id": {"type": "string", "minLength": 1},
        "contract_ref": {"type": "string"},          # Task Contract instance id / hash
        "category": {"enum": ["A", "B", "C"]},        # private-benchmark task class
        "runtime": {"enum": ["claude_code", "codex", "ollama"]},
        "inputs_digest": _hash64,
    },
}

_payload_artifact = {
    "type": "object",
    "additionalProperties": False,
    "required": ["artifact_id", "task_id", "producer", "self_reported_status"],
    "properties": {
        "artifact_id": {"type": "string", "minLength": 1},
        "task_id": {"type": "string", "minLength": 1},
        "producer": {
            "type": "object",
            "additionalProperties": False,
            "required": ["kind", "id"],
            "properties": {
                "kind": {"enum": ["ant", "executor", "healer", "system"]},
                "id": {"type": "string", "minLength": 1},
                "model": {"type": "string"},
                "version": {"type": "string"},
            },
        },
        # The agent's own claim. Joined against verdict to detect false-completion.
        "self_reported_status": {"enum": ["done", "failed", "partial"]},
    },
}

_payload_verification = {
    "type": "object",
    "additionalProperties": False,
    "required": ["verification_id", "artifact_id", "verdict", "evidence_ref", "false_completion_flag"],
    "properties": {
        "verification_id": {"type": "string", "minLength": 1},
        "artifact_id": {"type": "string", "minLength": 1},
        "verdict": {"enum": ["pass", "fail", "uncertain"]},
        "checks_run": {
            "type": "array",
            "items": {
                "type": "object",
                "additionalProperties": False,
                "required": ["name", "result"],
                "properties": {
                    "name": {"type": "string"},
                    "result": {"enum": ["pass", "fail", "skip"]},
                    "detail": {"type": "string"},
                },
            },
        },
        # evidence-or-it-didn't-happen: a verdict with no evidence is void.
        "evidence_ref": _ref_obj,
        # self_reported == done AND verdict == fail
        "false_completion_flag": {"type": "boolean"},
    },
}

_payload_gate = {
    "type": "object",
    "additionalProperties": False,
    "required": ["decision_id", "target_ref", "decision", "reason", "reviewer_id", "decision_latency_ms"],
    "properties": {
        "decision_id": {"type": "string", "minLength": 1},
        "target_ref": {"type": "string", "minLength": 1},   # artifact_id or proposal_id under review
        "decision": {"enum": ["approve", "reject", "edit"]},
        "reason": {"type": "string", "minLength": 1},        # the gold signal — must not be empty
        "change_delta": {
            "type": ["object", "null"],
            "additionalProperties": False,
            "properties": {
                "edit_distance": {"type": "integer", "minimum": 0},
                "summary": {"type": "string"},
            },
        },
        "reviewer_id": {"type": "string", "minLength": 1},
        "decision_latency_ms": {"type": "integer", "minimum": 0},  # fatigue proxy
    },
}

_payload_rule_snapshot = {
    "type": "object",
    "additionalProperties": False,
    "required": ["ruleset_id", "ruleset_version", "target_scope", "ruleset_ref"],
    "properties": {
        "ruleset_id": {"type": "string", "minLength": 1},
        "ruleset_version": {"type": "string", "minLength": 1},
        "target_scope": {"enum": ["identity", "voice_rules", "knowledge"]},
        "ruleset_ref": _ref_obj,
        "supersedes_version": {"type": ["string", "null"]},
    },
}

_payload_proposal = {
    "type": "object",
    "additionalProperties": False,
    "required": ["proposal_id", "target_rule_ref", "current_text", "proposed_text",
                 "rationale", "supporting_evidence", "confidence", "status"],
    "properties": {
        "proposal_id": {"type": "string", "minLength": 1},
        "target_rule_ref": {"type": "string", "minLength": 1},
        "current_text": {"type": "string"},
        "proposed_text": {"type": "string"},
        "rationale": {"type": "string"},
        "supporting_evidence": {"type": "array", "items": {"type": "string"}},  # event_ids
        "confidence": {"type": "number", "minimum": 0, "maximum": 1},
        # proposed by analyzer; only Human Gate moves it to approved/applied.
        "status": {"enum": ["proposed", "approved", "rejected", "applied"]},
    },
}

_PAYLOAD_BY_TYPE = {
    "task_record": _payload_task,
    "artifact_record": _payload_artifact,
    "verification_record": _payload_verification,
    "gate_decision_record": _payload_gate,
    "rule_snapshot_record": _payload_rule_snapshot,
    "rule_change_proposal": _payload_proposal,
}


def _branch(event_type, payload_schema):
    return {
        "properties": {
            "event_type": {"const": event_type},
            "payload": payload_schema,
        }
    }


EVENT_SCHEMA = {
    "$schema": "https://json-schema.org/draft/2020-12/schema",
    "$id": "https://aqueen.local/schemas/aqueen_event.schema.json",
    "title": "AQueen Evolution Ledger Event",
    "type": "object",
    "unevaluatedProperties": False,
    "required": [
        "event_type", "event_id", "schema_version", "ts", "stream_id", "seq",
        "actor", "ruleset_version", "prev_hash", "hash", "payload",
    ],
    "properties": {
        "event_type": {"enum": EVENT_TYPES},
        "event_id": {"type": "string", "minLength": 1},
        "schema_version": {"type": "string", "pattern": r"^\d+\.\d+\.\d+$"},
        "ts": {"type": "string", "format": "date-time"},
        "stream_id": {"type": "string", "minLength": 1},
        "seq": {"type": "integer", "minimum": 0},
        "actor": {
            "type": "object",
            "additionalProperties": False,
            "required": ["kind", "id"],
            "properties": {
                "kind": {"enum": ["queen", "king", "ant", "verifier", "healer",
                                   "human", "evolution", "system"]},
                "id": {"type": "string", "minLength": 1},
                "model": {"type": "string"},
                "version": {"type": "string"},
            },
        },
        "parent_event_id": {"type": ["string", "null"]},   # causal link across async boundaries
        "ruleset_version": {"type": "string", "minLength": 1},
        "content_ref": {
            "oneOf": [{"type": "null"}, _ref_obj]
        },
        "prev_hash": _hash64,
        "hash": _hash64,
        "payload": {"type": "object"},
    },
    "allOf": [
        {"oneOf": [_branch(t, _PAYLOAD_BY_TYPE[t]) for t in EVENT_TYPES]}
    ],
}


def dump_schema(path):
    import json
    with open(path, "w", encoding="utf-8") as f:
        json.dump(EVENT_SCHEMA, f, ensure_ascii=False, indent=2)
        f.write("\n")
    return path
