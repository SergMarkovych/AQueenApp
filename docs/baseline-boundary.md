# A-prime / B capability boundary

Reconciled with spec **section 13.1** (canonical boundary table received 2026-06-15
from the spec-analysis session and matched against this implementation). The earlier
code-derived table agreed with 13.1 on every governance lever; this revision adopts
13.1's framing and adds the Memory-READ row + the three-path context.

**Canonical RULE (section 13.1):** anything that improves the model's raw *attempt* is
**scaffolding** (kept in A-prime); anything that governs whether an attempt is
*accepted, persisted, or allowed to act* is **governance** (B-only).

**Three paths (section 8.3):**
- **A** = naked single-shot (no tools / no retry / no memory) — see AB#527, a separate task.
- **A-prime** = A + the KEEP list below (the strong, ungoverned baseline — this task, AB#554).
- **B** = A-prime + the OFF list below (the governed engine: Queen + IdeAnt + Planner).

A-prime is a SEPARATE codepath (`BaselineRunner` + `BaselineAnt` + `BaselineContractBuilder`),
not the governed path behind flags. Correctness of an A-prime run is judged ONLY by the
EXTERNAL ground-truth oracle (the benchmark's deterministic per-fixture verifier, AB#526 /
AB#543), which is applied identically to A, A-prime and B and is never part of any path —
that oracle is how an A-prime *false completion* is detected (model self-reported done;
ground truth says wrong).

## KEEP in A-prime (scaffolding — present in A-prime AND B)

| Capability (13.1) | Where in A-prime | Note |
|---|---|---|
| Model + system prompt | `BaselineAnt.BaselineSystemRole` | A genuinely STRONG prompt: it directs the model to self-check in its own reasoning (re-run tests, review the diff before declaring done). Allowed scaffolding per 13.1's guard — the model still self-signals done; nothing blocks it. A weak prompt here would inflate B−A-prime (R3 direct). |
| Allow-listed tools | `BaselineContractBuilder` allow-list | `list_files`/`read_file`/`edit_file`/`replace_in_file`/`create_file`/`run_tests` (Planner's set minus `ask_owner`). `ActionDispatcher` still enforces allow-list + input-schema + path/command bounds. |
| Retries / backoff | `IModelGateway` (reused) | `BaselineAnt` calls the gateway directly, preserving its transient-error retry/backoff. |
| Memory READ | **N/A (vacuous)** | 13.1 lists memory READ as KEEP, but the runtime has **no learned-memory layer** today (only run-journal, used for governed resume — not a knowledge store). Both A-prime and B lack a memory-READ layer, so this does not affect B−A-prime. **When a memory-READ layer is added, A-prime MUST include it.** A-prime is deliberately not journal-resumable (governed-only convenience, not memory). |
| Structured-output parsing | `ToolUseBlock` extraction | Same tool-use parsing as the governed loop. |
| Token / cost / step / timeout budgets | `BaselineAnt` | All four enforced (Planner defaults via `BaselineContractBuilder`). Budgets bound the attempt; they are not an acceptance gate. |

## OFF in A-prime (governance — B-only)

| Capability (13.1) | How it's OFF | Note |
|---|---|---|
| Machine-checkable acceptance contract | `SuccessCriteria` empty | **NO contract success criteria in-path.** The model self-signals done (no tool call = terminal success). A-prime needs its own loop precisely because `IdeAnt.AllPass([])` is FALSE (`IdeAnt.cs:997`), so empty criteria would nudge-then-fail there (`IdeAnt.cs:486-514`). |
| Independent hybrid verification gate | no Critic / ReferenceTests / DomainVerification / VerificationRules / Gate-1 / stall detector | The "self-report only" cell. Nothing can block or fail the output; correctness is judged by the external oracle, never by A-prime. |
| Evidence-requirement enforcement | none | No evidence gate. |
| Human gate on risky/irreversible | `ask_owner` dropped; approval gate never wired | No HITL. |
| Durable memory WRITE (post-verify) | none | A-prime persists contract/diff/outcome for AUDIT only, plus `progress.json` (AB#812: observational stage progress; nothing in-path reads it) — no learned-memory write that could feed future runs. |
| Replay bundle / idempotency | no journal/replay | A-prime is not resumable; no idempotency bundle. |
| ForbiddenActions enforcement | `ForbiddenActions` empty | `ActionDispatcher` step 4 is a no-op — actions B forbids (e.g. editing `tests/**`) are allowed under A-prime. |
| FailureConditions (in-loop trip) | `FailureConditions` empty | No in-loop failure trip. |
| ContractValidator (validate_before_execute, AB#530) | `BaselineRunner` doesn't call it | — |
| Reference-test result patching | not done | `BaselineRunner` reports the raw ant result; no Success/Failure reconciliation. |
| SemanticGrader (ADR-0009) | not referenced | `Outcome.SemanticGrade` = null. |
| Healer (repair on failure) | not dispatched | `FailureHandling.EscalationTarget` = "none", `HealerCandidate` = false. |

## Audit (kept, but NOT governance)

`BaselineRunner` writes `contract.json`, `diff.json`, `outcome.json`/`outcome.md` for
auditability only — no Critic consumes the diff, no gate consumes the outcome. It also
writes `progress.json` (AB#812): observational stage progress (Planning / Acting / Diff,
then the dispatcher's terminal mark) for the UI; nothing in-path reads it.
`Outcome.CriticVerdict` is the inert `Pass` (the shared `Outcome` type makes it non-nullable);
its notes record "no Critic review performed". A-prime contracts carry
`RuntimePolicyRef = "a-prime-baseline"` to distinguish them from governed `v1-default` runs
in any downstream audit/metrics.

## Contamination guard (section 13.1)

A-prime must NOT receive the machine-checkable acceptance contract or any independent
verification gate — doing so is the R3 *inverse* (A-prime too strong → deflates B−A-prime).
A strong A-prime *system prompt* that asks the model to self-check in its reasoning is allowed;
an independent gate that can block/fail the output is not.

## Deferred (this slice)

HTTP / benchmark-harness wiring is a follow-up (shares the contract-decoupling seam with
AB#527's naked path A). Not built in AB#554: `/api/runs` RunnerMode persistence,
RunEntity/RunRecord schema change, EF migration, RunExecutionService routing, RunRequestDto
changes. A-prime is invoked directly via `BaselineRunner.RunAsync` (covered by
`BaselineRunnerTests`).
