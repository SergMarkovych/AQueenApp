"""Content-addressed store (CAS).

Locked decision: heavy content (full prompt/completion, artifacts, evidence blobs) is
NOT inlined into events. It is written to a CAS keyed by sha256, and the event carries
a small `content_ref` pointer instead. Benefits: small/diffable ledger, dedup for free
(same bytes -> same key), integrity (ref includes the hash), and privacy (raw payloads
live in one place you can apply retention/redaction policy to).
"""

import os

from .envelope import sha256_hex


class ContentStore:
    def __init__(self, root: str):
        self.root = root
        os.makedirs(self.root, exist_ok=True)

    def _path_for(self, digest: str) -> str:
        # shard by first 2 hex chars to avoid huge flat dirs
        sub = os.path.join(self.root, digest[:2])
        os.makedirs(sub, exist_ok=True)
        return os.path.join(sub, digest)

    def put(self, data, media_type: str = "application/octet-stream") -> dict:
        """Store bytes/str; return a content_ref dict suitable for an event."""
        if isinstance(data, str):
            data = data.encode("utf-8")
        digest = sha256_hex(data)
        path = self._path_for(digest)
        if not os.path.exists(path):          # dedup: write once
            with open(path, "wb") as f:
                f.write(data)
        return {
            "sha256": digest,
            "store_path": os.path.relpath(path, start=os.path.dirname(self.root)),
            "media_type": media_type,
            "bytes": len(data),
        }

    def get(self, digest: str) -> bytes:
        with open(self._path_for(digest), "rb") as f:
            return f.read()

    def verify(self, ref: dict) -> bool:
        try:
            return sha256_hex(self.get(ref["sha256"])) == ref["sha256"]
        except FileNotFoundError:
            return False
