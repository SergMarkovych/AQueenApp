"""Validator — schema + integrity gate for a ledger file.

Checks, in order:
  1. each line is schema-valid (draft 2020-12);
  2. the HMAC hash chain is intact (no edit/insert/delete/reorder);
  3. per-stream seq is monotonic with no gaps;
  4. every verification_record carries an evidence_ref (evidence-or-it-didn't-happen).
Returns a structured report; ok=True only if zero errors.
"""

import json
import os

from jsonschema import Draft202012Validator, FormatChecker

from . import schema as _schema
from .envelope import GENESIS_PREV_HASH, get_key, verify_event_hash


def validate_ledger(ledger_dir: str, key: bytes = None) -> dict:
    key = key if key is not None else get_key()
    path = os.path.join(ledger_dir, "ledger.jsonl")
    validator = Draft202012Validator(_schema.EVENT_SCHEMA, format_checker=FormatChecker())

    errors = []
    n = 0
    prev_hash = GENESIS_PREV_HASH
    seq_seen = {}

    if not os.path.exists(path):
        return {"ok": False, "events": 0, "errors": ["ledger.jsonl not found"]}

    with open(path, "r", encoding="utf-8") as f:
        for lineno, line in enumerate(f, 1):
            line = line.strip()
            if not line:
                continue
            n += 1
            try:
                ev = json.loads(line)
            except json.JSONDecodeError as e:
                errors.append(f"line {lineno}: invalid JSON ({e})")
                continue

            # 1. schema
            for err in sorted(validator.iter_errors(ev), key=lambda e: list(e.path)):
                errors.append(f"line {lineno}: schema {list(err.path)}: {err.message}")

            # 2. chain
            if ev.get("prev_hash") != prev_hash:
                errors.append(f"line {lineno}: prev_hash mismatch (chain broken)")
            if not verify_event_hash(ev, key):
                errors.append(f"line {lineno}: HMAC mismatch (content altered)")
            prev_hash = ev.get("hash", prev_hash)

            # 3. seq monotonic per stream
            s = ev.get("stream_id")
            expected = seq_seen.get(s, 0)
            if ev.get("seq") != expected:
                errors.append(f"line {lineno}: stream '{s}' seq expected {expected}, got {ev.get('seq')}")
            seq_seen[s] = ev.get("seq", expected) + 1

            # 4. evidence on verifications
            if ev.get("event_type") == "verification_record" and not ev.get("payload", {}).get("evidence_ref"):
                errors.append(f"line {lineno}: verification missing evidence_ref")

    return {"ok": len(errors) == 0, "events": n, "errors": errors}
