"""AQueen Evolution Ledger — local-first, append-only, hash-chained event ledger
for the Evolution / Durable-Ledger layer.

Public API:
    from aqueen_ledger import LedgerAppender, LedgerReader, compute_metrics, validate_ledger
"""

from .appender import LedgerAppender
from .reader import LedgerReader, ChainError
from .metrics import compute_metrics
from .validate import validate_ledger
from .checkpoint import build_checkpoint, verify_checkpoint, write_checkpoint, merkle_root
from .schema import EVENT_SCHEMA, EVENT_TYPES, SCHEMA_VERSION, dump_schema
from .critic_adapter import (CriticLedgerAdapter, aggregate_default, DUALGATE_SCHEMA,
                             DEFAULT_THRESHOLDS, dump_dualgate_schema)

__all__ = [
    "LedgerAppender", "LedgerReader", "ChainError", "compute_metrics", "validate_ledger",
    "build_checkpoint", "verify_checkpoint", "write_checkpoint", "merkle_root",
    "EVENT_SCHEMA", "EVENT_TYPES", "SCHEMA_VERSION", "dump_schema",
    "CriticLedgerAdapter", "aggregate_default", "DUALGATE_SCHEMA", "DEFAULT_THRESHOLDS",
    "dump_dualgate_schema",
]
