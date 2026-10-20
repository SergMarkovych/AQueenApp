"""LedgerAppender — the write path.

Locked decisions enforced here:
  * persistence is an explicit WRITE action (call .append_*), never a property of model memory.
  * envelope is written SYNCHRONOUSLY at lifecycle boundaries; heavy content goes to CAS.
  * every event is schema-validated BEFORE it is written (fail fast, never persist garbage).
  * every event is hash-chained (prev_hash -> hash) under a file lock so the chain is sealed
    even with concurrent writers (the local-first analogue of a serializing advisory lock).
  * verification.false_completion_flag is computed from the artifact's self_reported_status
    (done) vs verdict (fail) — the mechanism that makes corrupt successes mechanically visible.
"""

import datetime as _dt
import json
import os
import uuid

try:
    import fcntl  # POSIX
    _HAVE_FCNTL = True
except Exception:  # pragma: no cover
    _HAVE_FCNTL = False

from jsonschema import Draft202012Validator, FormatChecker

from . import schema as _schema
from .cas import ContentStore
from .envelope import GENESIS_PREV_HASH, get_key, seal


def _now_iso() -> str:
    return _dt.datetime.now(_dt.timezone.utc).isoformat()


def _new_id(prefix: str) -> str:
    return f"{prefix}-{uuid.uuid4().hex[:12]}"


class LedgerAppender:
    """Append-only writer for a single governance ledger file."""

    def __init__(self, ledger_dir: str, ruleset_version: str = "rules-0.0.0", key: bytes = None):
        self.dir = ledger_dir
        os.makedirs(self.dir, exist_ok=True)
        self.path = os.path.join(self.dir, "ledger.jsonl")
        self.cas = ContentStore(os.path.join(self.dir, "content"))
        self.ruleset_version = ruleset_version
        self.key = key if key is not None else get_key()
        self._validator = Draft202012Validator(_schema.EVENT_SCHEMA, format_checker=FormatChecker())

        # rebuild chain head + per-stream seq from any existing ledger (idempotent restart)
        self._last_hash = GENESIS_PREV_HASH
        self._seq = {}                 # stream_id -> next seq
        self._artifact_status = {}     # artifact_id -> self_reported_status (for false_completion)
        if os.path.exists(self.path):
            for ev in self._iter_existing():
                self._last_hash = ev["hash"]
                self._seq[ev["stream_id"]] = ev["seq"] + 1
                if ev["event_type"] == "artifact_record":
                    self._artifact_status[ev["payload"]["artifact_id"]] = \
                        ev["payload"]["self_reported_status"]

    def _iter_existing(self):
        with open(self.path, "r", encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if line:
                    yield json.loads(line)

    def artifact_status(self, artifact_id):
        """self_reported_status of a previously-recorded artifact, or None.

        Rebuilt from the ledger on init, so this works across processes/sessions
        as long as they share the ledger dir."""
        return self._artifact_status.get(artifact_id)

    # ---- core append -----------------------------------------------------
    def append(self, event_type, stream_id, actor, payload,
               parent_event_id=None, content=None, content_media_type="text/plain",
               ruleset_version=None):
        if content is not None:
            content_ref = self.cas.put(content, media_type=content_media_type)
        else:
            content_ref = None

        seq = self._seq.get(stream_id, 0)
        event = {
            "event_type": event_type,
            "event_id": _new_id(event_type.split("_")[0]),
            "schema_version": _schema.SCHEMA_VERSION,
            "ts": _now_iso(),
            "stream_id": stream_id,
            "seq": seq,
            "actor": actor,
            "parent_event_id": parent_event_id,
            "ruleset_version": ruleset_version or self.ruleset_version,
            "content_ref": content_ref,
            "prev_hash": self._last_hash,
            "payload": payload,
        }
        sealed = seal(event, self.key)

        # validate BEFORE writing
        errors = sorted(self._validator.iter_errors(sealed), key=lambda e: e.path)
        if errors:
            msgs = "; ".join(f"{list(e.path)}: {e.message}" for e in errors[:5])
            raise ValueError(f"{event_type} failed schema validation: {msgs}")

        line = json.dumps(sealed, ensure_ascii=False, separators=(",", ":"))
        with open(self.path, "a", encoding="utf-8") as f:
            if _HAVE_FCNTL:
                fcntl.flock(f.fileno(), fcntl.LOCK_EX)
            try:
                f.write(line + "\n")
                f.flush()
                os.fsync(f.fileno())
            finally:
                if _HAVE_FCNTL:
                    fcntl.flock(f.fileno(), fcntl.LOCK_UN)

        # update in-memory chain head + indexes
        self._last_hash = sealed["hash"]
        self._seq[stream_id] = seq + 1
        if event_type == "artifact_record":
            self._artifact_status[payload["artifact_id"]] = payload["self_reported_status"]
        return sealed

    # ---- convenience methods (one per event type) ------------------------
    def append_task(self, task_id, category, runtime, inputs_digest,
                    actor=None, contract_ref=None):
        actor = actor or {"kind": "queen", "id": "queen-0"}
        payload = {"task_id": task_id, "category": category,
                   "runtime": runtime, "inputs_digest": inputs_digest}
        if contract_ref:
            payload["contract_ref"] = contract_ref
        return self.append("task_record", stream_id=task_id, actor=actor, payload=payload)

    def append_artifact(self, artifact_id, task_id, producer, self_reported_status,
                        content=None, content_media_type="text/plain", parent_event_id=None):
        payload = {"artifact_id": artifact_id, "task_id": task_id,
                   "producer": producer, "self_reported_status": self_reported_status}
        return self.append("artifact_record", stream_id=task_id,
                           actor={"kind": producer["kind"], "id": producer["id"],
                                  **({"model": producer["model"]} if "model" in producer else {})},
                           payload=payload, parent_event_id=parent_event_id,
                           content=content, content_media_type=content_media_type)

    def append_verification(self, verification_id, artifact_id, task_id, verdict,
                            evidence, checks_run=None, parent_event_id=None,
                            actor=None):
        """false_completion_flag is computed, not trusted from the caller."""
        actor = actor or {"kind": "verifier", "id": "critic-0"}
        evidence_ref = self.cas.put(evidence, media_type="text/plain") \
            if isinstance(evidence, (str, bytes)) else evidence
        self_reported = self._artifact_status.get(artifact_id)
        false_completion = bool(self_reported == "done" and verdict == "fail")
        payload = {"verification_id": verification_id, "artifact_id": artifact_id,
                   "verdict": verdict, "evidence_ref": evidence_ref,
                   "false_completion_flag": false_completion}
        if checks_run:
            payload["checks_run"] = checks_run
        return self.append("verification_record", stream_id=task_id, actor=actor,
                           payload=payload, parent_event_id=parent_event_id)

    def append_gate_decision(self, decision_id, target_ref, decision, reason,
                             reviewer_id, decision_latency_ms, task_id,
                             change_delta=None, parent_event_id=None):
        payload = {"decision_id": decision_id, "target_ref": target_ref,
                   "decision": decision, "reason": reason, "reviewer_id": reviewer_id,
                   "decision_latency_ms": decision_latency_ms,
                   "change_delta": change_delta}
        return self.append("gate_decision_record", stream_id=task_id,
                           actor={"kind": "human", "id": reviewer_id},
                           payload=payload, parent_event_id=parent_event_id)

    def append_rule_snapshot(self, ruleset_id, ruleset_version, target_scope,
                             ruleset_content, supersedes_version=None, stream_id="governance"):
        ref = self.cas.put(ruleset_content, media_type="text/markdown") \
            if isinstance(ruleset_content, (str, bytes)) else ruleset_content
        payload = {"ruleset_id": ruleset_id, "ruleset_version": ruleset_version,
                   "target_scope": target_scope, "ruleset_ref": ref,
                   "supersedes_version": supersedes_version}
        return self.append("rule_snapshot_record", stream_id=stream_id,
                           actor={"kind": "human", "id": "maintainer"},
                           payload=payload, ruleset_version=ruleset_version)

    def append_proposal(self, proposal_id, target_rule_ref, current_text, proposed_text,
                        rationale, supporting_evidence, confidence, status="proposed",
                        stream_id="evolution"):
        payload = {"proposal_id": proposal_id, "target_rule_ref": target_rule_ref,
                   "current_text": current_text, "proposed_text": proposed_text,
                   "rationale": rationale, "supporting_evidence": supporting_evidence,
                   "confidence": confidence, "status": status}
        return self.append("rule_change_proposal", stream_id=stream_id,
                           actor={"kind": "evolution", "id": "analyzer-0"}, payload=payload)
