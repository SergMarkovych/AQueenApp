# ADR 0006 — Hybrid persistence: EF run index over SQLite, JSONL ledgers on disk

- Status: **Accepted**
- Date: 2026-05-15
- Deciders: Serg

## Context

The web-service re-architecture ([ADR-0005](0005-re-architect-as-web-service.md))
needs to persist run state so `GET /api/runs/{runId}` can answer after the
background worker has moved on. Two things need to persist, and they have
different shapes:

1. **The run index** — one queryable row per run (id, status, goal, working
   directory, timestamps, the terminal outcome). Naturally relational; the house
   architecture is built around EF Core.
2. **The ExecutionLedger and model-call audit** — append-only JSONL streams,
   one file per run. The execution-truth spec (§5) is built around this format:
   one entry per line, partial-last-line tolerance, the file *is* the source of
   truth. Forcing these into relational rows would mean rewriting the spec and
   the `JsonlAuditor` / `RunStore` for no real gain.

The house default database provider is SQL Server. AQueen, however, is run
locally and as a learning vehicle — requiring a SQL Server install to start the
app is a disproportionate dependency.

## Decision

**Hybrid persistence:**

- **EF Core for the run index.** `AQueenContext` holds a single `Run` table
  (`RunEntity`): RunId (ULID, PK), Goal, WorkingDir, Status (string-converted),
  CreatedAt, CompletedAt, Error, and `OutcomeJson` (the full `Outcome` record
  serialized into one column). `EfRunIndex` implements `IRunIndex` over an
  `IDbContextFactory<AQueenContext>` — registered as a singleton, it resolves a
  short-lived context per operation, so there is no captive scoped-context
  dependency.
- **JSONL on disk for the ledgers.** `runs/<runId>/` keeps `contract.json`,
  `ledger.jsonl`, `outcome.json` + `outcome.md`, `model-calls.jsonl`, and
  `artifacts/` exactly as the execution-truth spec describes. `RunStore` and
  `JsonlAuditor` are unchanged by the re-architecture.
- **SQLite, not SQL Server.** `DbContextExtensions` uses `UseSqlite` with a
  `Data Source=aqueen.db` default. The app boots and migrates the database file
  on first run with no server install. This is a deliberate deviation from the
  house SQL Server default, justified by AQueen being a local tool.

## Consequences

- `Outcome` data is queryable at the row level (status, timestamps) and fully
  retrievable (the JSON column) without joining across a flattened schema.
- The execution-truth spec needs no changes — the ledger format is untouched.
- One EF migration ships: `InitialRunIndex`. `Program.cs` applies it on startup
  via the context factory, which also creates `aqueen.db` on first boot.
- `aqueen.db*` and `runs/` are runtime artifacts and are gitignored.
- Moving to SQL Server later is a `DbContextExtensions` one-liner plus a
  provider-specific migration; `EfRunIndex` and the entity are provider-agnostic.
- The in-memory `IRunIndex` implementation is retained for tests.

## Reversal

Low cost. The provider swap is isolated to `DbContextExtensions`. The hybrid
split itself (relational index + JSONL ledgers) is the load-bearing decision and
is not expected to reverse — collapsing ledgers into the database would require
superseding the execution-truth spec.
