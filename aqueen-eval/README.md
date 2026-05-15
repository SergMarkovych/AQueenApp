# aqueen-eval

Offline analysis of AQueen run trees — the Python side of the architecture.

The C# Web API writes one directory per run under `runs/<runId>/`:

```
runs/<runId>/
  contract.json      sealed execution contract
  outcome.json       terminal outcome (result, totals, critic verdict)
  outcome.md         human-readable summary
  ledger.jsonl       one row per executed step
  model-calls.jsonl  one row per model call (audit, hashes-only by default)
```

`aqueen-eval` parses those trees in bulk and produces a markdown report of
run statistics, action kinds, verification outcomes, and per-model token /
latency stats.

## Install (editable, dev)

```powershell
cd D:\Git\AQueenApp\aqueen-eval
python -m pip install -e ".[dev]"
```

Requires Python 3.12+. Runtime has zero external dependencies (stdlib only);
`pytest` is only needed to run the test suite.

## Usage

```powershell
# Default: stdout
aqueen-eval summary D:\Git\AQueenApp\AQueenApp\runs

# Write to a file
aqueen-eval summary D:\Git\AQueenApp\AQueenApp\runs -o report.md
```

Or as a module:

```powershell
python -m aqueen_eval summary D:\Git\AQueenApp\AQueenApp\runs
```

## Run tests

```powershell
cd D:\Git\AQueenApp\aqueen-eval
python -m pytest
```

## Why Python, not C#?

The web API is the system of record — it executes runs and writes truth to
disk. The eval pipeline is offline analytical work: easy data shaping,
notebook-friendly exploration, easy to plug into pandas / matplotlib /
statistical libraries later when the questions get harder. Python is the
right tool for the job; C# is the right tool for the runtime.

Architectural framing: ADR-0001 (`docs/adr/0001-tech-stack.md`) reserves
Python for the offline learning / eval layer. This is the first deliverable
in that layer.
