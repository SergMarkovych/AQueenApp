
## Smoke-run ledger observation (honest note)
All 48 smoke verdicts are `pass` and 0 false-completion flags fired. Correct
and expected: the injected faults live in recall context / manifests /
thresholds, which the L1 verifier does not see - only the attributor does.
The smoke therefore proves ATTRIBUTION, not the false-completion join. On real
fixtures the same faults cause held-out checks to fail -> verdict=fail ->
false_completion=True at the appender; that join is already proven separately
by the adapter's own critic-demo (cli.py critic-demo, scenario 4).

## v8.0 — smoke -> REAL conversion (2026-07-20)
- `gate0/fixtures.py` — three REAL git fixture repos built per run (A clean fix /
  B wrong-fix trap / C scope violation), actual code + pytest tests.
- `gate0/collect.py` — LIVE evidence: the collector runs git and pytest itself;
  execution facts, never agent claims. Only `self_reported_status` comes from
  the agent (so the false-completion join has both sides).
- `gate0/judge.py` — pluggable L2: StubJudge (deterministic) and OllamaJudge
  (two-phase generation per doc 11 D-GW-1; format=json-schema; Q8_0 floor per
  doc 15 D-QUANT-1). `--judge ollama --model qwen2.5:7b-instruct-q8_0`.
- `run_gate0_real.py` — full pipeline; result in gate0_real_result.json.
- RESULT (stub judge, k=4): 48/48 attribution, 0 cross, 0 inconclusive,
  144-event chain valid, **false_completion_flag computed on 32/48 records**
  (B/C fixtures: claimed done, live tests/scope said otherwise) — the appender
  join is now exercised for real, closing the smoke run's honest caveat.
- `adr015_ledger/` — ADR-0018 (bundle ADR-015, renumbered AB#765; `docs/spec-v8/02_gate_documents/ADR-0018_GATE-A_closure.md`) GATE-A closure appended as a schema-valid
  gate_decision event (chain ok). Note: the "append verbatim" JSON in the ADR
  doc predates schema strictness; `append_gate_decision(...)` is canonical.
- Remaining for the true 48h GATE 0: run with `--judge ollama` on the target
  machine (real local model), extend fixtures beyond the pricing task to the
  private benchmark's A/B/C set, and let it run wall-clock 48h per protocol.
