# Task Contract — schema + validator

The canonical JSON-Schema form of the ExecutionContract (the "Task Contract") plus a
validator implementing the **validate-before-execute** gate. Ported from the AQueen
package (execution-plan steps 8–10) under AB#530.

| File | What |
|---|---|
| `task_contract.schema.json` | JSON Schema 2020-12; `additionalProperties:false` everywhere; `if/then` forces `check_ref` on deterministic/test criteria |
| `validate_contract.py` | schema validation + semantic check (≥1 machine-checkable acceptance criterion; warns on `requires_verification:false`) |
| `examples/` | A = multistep-tool, B = false-completion-trap, C = saga-rollback (also the three benchmark categories) |

Run the selftest (no model needed):

```
pip install jsonschema
python validate_contract.py --selftest
python validate_contract.py examples/contract_A_multistep_research.json
```

The C# runtime type lives in `AQueenTypes/Types/Contracts/ExecutionContract.cs`; this
schema is its machine-checkable spec form. **Pending (AB#530):** wire
`validate_before_execute` into the engine so a run cannot start on an invalid contract.
Metrics this enforces toward: see `docs/06-metrics-contract.md`.
