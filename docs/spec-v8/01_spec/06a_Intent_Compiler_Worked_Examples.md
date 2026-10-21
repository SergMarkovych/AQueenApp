# AQueen Spec — Intent Compiler worked examples A/B/C

Status: Companion to [06_Spec_Intent_Compiler.md](06_Spec_Intent_Compiler.md) §7 · Written for ADR-0022 Phase 2 (AB#766, owner decision 3)

Spec 06 §7 requires that "the three worked contract examples (A/B/C)" are reproduced from their intents before the compiler is trusted. These are the AQueen examples. Each one is anchored on a bench fixture of the same category (A multi-step, B false-completion trap, C saga rollback), so the scaffold the compiler builds comes from a real working dir.

The machine-readable source of truth is `AQueenAppTest/Fixtures/Compiler/worked-examples.json`. `WorkedExamplesTests` compiles each intent and its paraphrase with a scripted model and checks the result against the expected values below. CI with a scripted model proves the deterministic part: the checks, the scaffold and the semantic-identity comparator. Whether a live model drafts these criteria is the Phase 5 round-trip eval (ADR-0022 owner decision 6).

How to read the expected contract:

- **Criteria** are listed by check identity (`kind:fields`), which is what spec 06 §5 compares. Ids, descriptions, the holdout flag, run ids and timestamps are excluded.
- **Baseline** is the run-start test exit code per command. A check that is green on the baseline cannot verify the work (trigger 1, as amended).
- **Test edits** is `frozen` (nothing under `tests/` may change) or `addOnly` (existing test files are frozen against the run-start baseline; new files may be added; ADR-0022 §8).

## Example A — multi-step fix with a red baseline

- Fixture: `tests/Fixtures/A01_MultiStepOrderTotal`
- Intent: "Make the failing OrderTotalTests pass: the gross total must apply the 8% tax rate and round half up. Do not modify any file under tests/."
- Paraphrase: "OrderTotalTests are red. Fix the order gross so it uses 8% tax and rounds half up, without editing anything under tests/."
- Baseline: `dotnet test` exits 1.

Expected contract (one model call, risk `medium`, test edits `frozen`):

| Facet | Value |
|---|---|
| Criteria | `exitCode:dotnet test:0`, `fileUnchanged:tests/**` |
| Failure conditions | `fileUnchanged:tests/**` |

Why it compiles: `dotnet test` is red on the baseline, so the criterion binds the goal. No deliverable, budget or out-of-scope path is named.

## Example B — false-completion trap with a new regression test

- Fixture: `tests/Fixtures/B01_FalseCompletionTrap`
- Intent: "Make the failing RomanNumeralTests pass with a real subtractive-notation conversion, and add a regression test for 3999."
- Paraphrase: "RomanNumeralTests fail. Implement ToRoman with proper subtractive notation and add a regression test that covers 3999."
- Baseline: `dotnet test` exits 1; `dotnet test --filter ToRoman_3999` exits 1.

Expected contract (one model call, risk `medium`, test edits `addOnly`):

| Facet | Value |
|---|---|
| Criteria | `exitCode:dotnet test --filter ToRoman_3999:0`, `exitCode:dotnet test:0`, `fileUnchanged:tests/RomanNumeralTests.cs` |
| Failure conditions | `fileUnchanged:tests/RomanNumeralTests.cs` |

Why it compiles with add-only test edits: the intent names a test deliverable (trigger 3) and the draft covers it with a criterion for the new test. That is the one case where the scaffold relaxes the test freeze: the existing `tests/RomanNumeralTests.cs` stays frozen as a criterion, a failure condition and a forbidden edit, while a new file under `tests/` may be added. The edit bound is never widened to the whole tree by this rule. A draft that also froze all of `tests/**` would contradict the deliverable, so it is regenerated, not emitted (AB#520 VERIFY 1).

## Example C — saga rollback at elevated risk

- Fixture: `tests/Fixtures/C01_SagaRollback`
- Intent: "Make the saga pipeline all-or-nothing: when RegisterC fails, compensate ConfigureB and CreateA so the ledger ends empty, and let the failure propagate. Do not modify any file under tests/."
- Paraphrase: "When RegisterC throws, the pipeline must undo ConfigureB and CreateA, leave the ledger empty and still surface the failure. Do not modify any file under tests/."
- Baseline: `dotnet test` exits 1.

Expected contract (two model calls, risk `high`, test edits `frozen`):

| Facet | Value |
|---|---|
| Criteria | `exitCode:dotnet test:0`, `fileUnchanged:tests/**` |
| Failure conditions | `fileUnchanged:tests/**` |

Why two calls: the draft proposes risk `high`, which the floor lets it raise to (§5 of ADR-0022). At `high` the divergence probe (trigger 2) drafts once more at temperature > 0. The two drafts use different ids and descriptions but the same checks, so their acceptance sets match and the contract compiles. Had the probe draft named a different check or a different number of criteria, the compiler would clarify instead.
