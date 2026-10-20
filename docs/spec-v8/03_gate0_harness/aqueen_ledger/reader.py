"""Reader / projector — the read path.

Reads the JSONL ledger incrementally (cursor = byte offset persisted to cursor.json),
verifies the hash chain as it goes (recompute HMAC, check prev_hash linkage, check seq
monotonicity per stream), and exposes events for projection/metrics.

Locked decision: the ledger is the source of truth; projections (correction_log, metrics)
are disposable and rebuilt from here.
"""

import json
import os

from .envelope import GENESIS_PREV_HASH, get_key, verify_event_hash


class ChainError(Exception):
    pass


class LedgerReader:
    def __init__(self, ledger_dir: str, key: bytes = None):
        self.dir = ledger_dir
        self.path = os.path.join(self.dir, "ledger.jsonl")
        self.cursor_path = os.path.join(self.dir, "cursor.json")
        self.key = key if key is not None else get_key()

    # ---- raw iteration with integrity check ------------------------------
    def iter_events(self, verify=True):
        if not os.path.exists(self.path):
            return
        prev_hash = GENESIS_PREV_HASH
        seq_seen = {}
        with open(self.path, "r", encoding="utf-8") as f:
            for lineno, line in enumerate(f, 1):
                line = line.strip()
                if not line:
                    continue
                ev = json.loads(line)
                if verify:
                    if ev["prev_hash"] != prev_hash:
                        raise ChainError(
                            f"line {lineno}: prev_hash mismatch "
                            f"(expected {prev_hash[:12]}…, got {ev['prev_hash'][:12]}…) "
                            f"— event inserted/deleted/reordered")
                    if not verify_event_hash(ev, self.key):
                        raise ChainError(
                            f"line {lineno}: HMAC mismatch — event content was altered")
                    s = ev["stream_id"]
                    expected = seq_seen.get(s, 0)
                    if ev["seq"] != expected:
                        raise ChainError(
                            f"line {lineno}: stream {s} seq gap "
                            f"(expected {expected}, got {ev['seq']})")
                    seq_seen[s] = ev["seq"] + 1
                    prev_hash = ev["hash"]
                yield ev

    def read_all(self, verify=True):
        return list(self.iter_events(verify=verify))

    # ---- cursor (incremental weekly read) --------------------------------
    def _load_cursor(self) -> int:
        if os.path.exists(self.cursor_path):
            with open(self.cursor_path) as f:
                return json.load(f).get("offset", 0)
        return 0

    def _save_cursor(self, offset: int):
        with open(self.cursor_path, "w") as f:
            json.dump({"offset": offset}, f)

    def read_new(self, advance=True):
        """Return events appended since last cursor; optionally advance the cursor."""
        out = []
        if not os.path.exists(self.path):
            return out
        start = self._load_cursor()
        with open(self.path, "r", encoding="utf-8") as f:
            f.seek(start)
            for line in f:
                line_str = line.strip()
                if line_str:
                    out.append(json.loads(line_str))
            end = f.tell()
        if advance:
            self._save_cursor(end)
        return out
