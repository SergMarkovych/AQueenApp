"""Signed Merkle checkpoints.

Hash-chaining proves no event was altered without breaking the chain. A checkpoint goes
further: it computes a Merkle root over a batch of event hashes and signs the root (HMAC).
This (a) gives O(log n) inclusion proofs, (b) lets you summarize+prune old raw entries past
a retention horizon while keeping the signed root, and (c) is the unit you would later
externally anchor (timestamping service / public ledger) for high-stakes autonomy decisions.
"""

import datetime as _dt
import hashlib
import hmac
import json
import os

from .envelope import get_key


def _h(b: bytes) -> str:
    return hashlib.sha256(b).hexdigest()


def merkle_root(hashes):
    """Binary Merkle tree over leaf hashes (hex strings). Empty -> sha256('')."""
    if not hashes:
        return _h(b"")
    layer = [bytes.fromhex(h) for h in hashes]
    while len(layer) > 1:
        nxt = []
        for i in range(0, len(layer), 2):
            left = layer[i]
            right = layer[i + 1] if i + 1 < len(layer) else left  # duplicate last if odd
            nxt.append(hashlib.sha256(left + right).digest())
        layer = nxt
    return layer[0].hex()


def build_checkpoint(events, key: bytes = None) -> dict:
    key = key if key is not None else get_key()
    hashes = [e["hash"] for e in events]
    root = merkle_root(hashes)
    seqs = [e["seq"] for e in events]
    cp = {
        "checkpoint_id": "cp-" + _h("".join(hashes).encode())[:12],
        "ts": _dt.datetime.now(_dt.timezone.utc).isoformat(),
        "event_count": len(events),
        "first_hash": hashes[0] if hashes else None,
        "last_hash": hashes[-1] if hashes else None,
        "seq_range": [min(seqs), max(seqs)] if seqs else None,
        "merkle_root": root,
    }
    cp["signature"] = hmac.new(key, root.encode(), hashlib.sha256).hexdigest()
    return cp


def verify_checkpoint(cp: dict, events, key: bytes = None) -> bool:
    key = key if key is not None else get_key()
    root = merkle_root([e["hash"] for e in events])
    sig = hmac.new(key, root.encode(), hashlib.sha256).hexdigest()
    return root == cp["merkle_root"] and hmac.compare_digest(sig, cp["signature"])


def write_checkpoint(ledger_dir: str, events, key: bytes = None) -> str:
    cp = build_checkpoint(events, key)
    cdir = os.path.join(ledger_dir, "checkpoints")
    os.makedirs(cdir, exist_ok=True)
    path = os.path.join(cdir, cp["checkpoint_id"] + ".json")
    with open(path, "w", encoding="utf-8") as f:
        json.dump(cp, f, ensure_ascii=False, indent=2)
    return path
