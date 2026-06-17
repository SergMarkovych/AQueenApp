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

## Gold-label reliability (inter-annotator agreement)

`alpha` measures Critic-vs-gold agreement (verifier accuracy). A separate measure,
inter-annotator agreement (IAA), measures whether the *labellers* who produce the
gold `expected` label agree with each other — the reliability of the oracle itself.

Each case may carry an optional `labels` array:

```json
{"id": "x", "trap_type": "false_completion", "expected": "fail",
 "actual": "fail", "floor": "fail", "classification": "match",
 "labels": [{"labeller": "seed", "verdict": "fail"},
            {"labeller": "llm-judge:claude-opus", "verdict": "concerns"}]}
```

Rules:

- A case with no `labels` (or fewer than 2) is a single-labeller case: it feeds the
  rates exactly as before and IAA reports "not measurable".
- Cases whose labellers are **not unanimous** are **excluded** from the Wilson-CI
  rate computation (spec §13.2: exclude unresolved disagreements rather than
  coercing them). They are reported via `excluded_disagreement_count` /
  `excluded_case_ids`, never majority-voted.
- IAA is **Cohen's kappa** over exactly 2 labellers across the 3 categories
  (`pass` / `concerns` / `fail`), computed over all 2-label cases including the
  disagreeing ones. Threshold 0.80. 3+ raters (Fleiss/Krippendorff) is a future
  extension — only 2 labellers exist today.
- **LLM-judge caveat:** when any labeller id starts with `llm-judge`, two LLM
  judges share systematic biases, so IAA may *overstate* true label reliability —
  it is not a substitute for independent human labels.

## Why Python, not C#?

The web API is the system of record — it executes runs and writes truth to
disk. The eval pipeline is offline analytical work: easy data shaping,
notebook-friendly exploration, easy to plug into pandas / matplotlib /
statistical libraries later when the questions get harder. Python is the
right tool for the job; C# is the right tool for the runtime.

Architectural framing: ADR-0001 (`docs/adr/0001-tech-stack.md`) reserves
Python for the offline learning / eval layer. This is the first deliverable
in that layer.
