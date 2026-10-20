"""Envelope: canonical serialization + HMAC-SHA256 hash chaining.

Why HMAC and not plain SHA-256: "append-only is not tamper-evident" — a plain hash
chain is forgeable by anyone who can rewrite the file (just recompute every hash).
Keying the chain with a secret (HMAC) means an attacker who can write the ledger file
still cannot produce valid hashes without the key. The key lives outside the ledger
(env var -> in prod: KMS/HSM).

The hash covers the *entire* event (every field except `hash` itself), including
`prev_hash`, so reordering, editing, or deleting any event breaks the chain.
"""

import hashlib
import hmac
import json
import os

GENESIS_PREV_HASH = "0" * 64
_DEV_KEY = b"AQUEEN-DEV-KEY-DO-NOT-USE-IN-PROD"


def get_key() -> bytes:
    """Chain key. Dev default is intentionally obvious; override with AQUEEN_LEDGER_KEY."""
    k = os.environ.get("AQUEEN_LEDGER_KEY")
    return k.encode("utf-8") if k else _DEV_KEY


def canonical(event: dict) -> str:
    """Deterministic serialization used as the hash pre-image.

    sort_keys + tight separators => stable bytes regardless of dict insertion order.
    The `hash` field is excluded (it is the output, not part of the pre-image)."""
    e = {k: v for k, v in event.items() if k != "hash"}
    return json.dumps(e, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def compute_hash(event: dict, key: bytes = None) -> str:
    key = key if key is not None else get_key()
    pre = canonical(event).encode("utf-8")
    return hmac.new(key, pre, hashlib.sha256).hexdigest()


def seal(event: dict, key: bytes = None) -> dict:
    """Return a copy of `event` with a valid `hash` set."""
    e = dict(event)
    e.pop("hash", None)
    e["hash"] = compute_hash(e, key)
    return e


def verify_event_hash(event: dict, key: bytes = None) -> bool:
    expected = compute_hash(event, key)
    return hmac.compare_digest(expected, event.get("hash", ""))


def sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()
