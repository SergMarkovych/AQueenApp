# AQueen Spec — Intent → Contract Compiler (v1.0)

Status: Canon (Tier 1.1) · Layer: Process (M1) · Attacks MAST specification failures (~42%)

The compiler is the front door: free-form intent in, a valid sealed-ready Task Contract out — or an explicit refusal. It never guesses.

---

## 1. Interface

```
compile(intent_text, context{scope, defaults, prior_contract_ref?})
  -> {status: contract | clarify | refuse, contract?, questions[]?, reason?}
```

- `contract` — a Task Contract instance that passes schema validation AND the semantic checks (§3).
- `clarify` — ambiguity detected; returns <= 3 targeted questions. Compilation resumes with answers appended to intent.
- `refuse` — intent cannot be contracted (out of policy, unverifiable by nature, or budget-impossible). Reason is machine-readable.

The compiler is an LLM-driven proposer wrapped in deterministic validation (invariant 1 applied to compilation): the LLM drafts the contract; deterministic checks accept, bounce to clarify, or refuse. **A contract the checks reject is never emitted.**

## 2. Ambiguity detection (triggers `clarify`)

Deterministic triggers, evaluated on the drafted contract:
1. **Unverifiable criterion:** an acceptance criterion with no `check_ref` and no `prose_only: true` flag. *Amended (ADR-0022, owner decision 2):* a test that is already green before any work is not verification. A machine check that already passes on the baseline working dir cannot show the work was done, so this trigger also fires when every machine check in the draft is green on the baseline and no other criterion binds the goal. A criterion binds the goal when its check is red on the baseline (for example a named red→green test) or when it is harness-pinned (a fixture's reference criterion or a domain-pack rule). The baseline is the run-start test result the runtime already captures, so the probe adds no extra run. One exception: when the intent is a refactor, "existing tests stay green and no test file is edited" is the intended criterion, so a green baseline does not fire the trigger.
2. **Divergence probe (for elevated risk_class):** draft the contract twice at temperature > 0; if the two drafts' acceptance sets differ semantically (criterion count or check_refs differ), the intent is ambiguous. This operationalizes the ADR-0010 ambiguous-goal fixtures as a runtime check.
3. **Underspecified surface:** intent names a deliverable ("API endpoint", "report") for which the draft contains no criterion covering it (noun-phrase coverage check against a deliverable lexicon).
4. **Budget conflict:** stated deadline/budget mathematically incompatible with `max_steps`/k.
5. **Scope collision:** intent references entities resolvable in a different scope than `context.scope`.

## 3. Semantic validation (deterministic, post-draft)

- Schema: JSON Schema 2020-12, `additionalProperties: false`, conditional `check_ref` enforcement (LOCKED schema).
- **Born-verifiable rule:** every criterion machine-checkable OR flagged `prose_only: true` (auto-routes to L2 + Human Gate).
- Lifecycle sanity: `stop_conditions` non-empty; `progress_guard` present; `repetitions_k >= 4` for benchmark-class tasks.
- Tool allowlist consistency: every criterion's check must be executable with the granted `allowed_tools`.
- Risk class floor: writes outside the workspace, network use, or destructive ops raise `risk_class` to at least `elevated` — the compiler may raise risk, never lower it below policy.
- **Rule of Two (M1 §6.1, [02_Module_M1_Engine.md](02_Module_M1_Engine.md)):** a drafted contract may grant at most TWO of {reads untrusted input, accesses sensitive systems, changes external state}. If it grants all three, the compiler refuses (§4), unless `human_gate_policy` requires approval before every state-changing step. The verifier re-checks the same rule independently; the compiler check is the first enforcement point, not the only one.

## 4. Refusal criteria

Refuse (never silently narrow) when: intent asks for an outcome with no observable success signal even as prose ("make it better"), after 2 clarify rounds ambiguity triggers still fire, policy forbids the tool surface required, the draft violates the Rule of Two (§3) without per-step Human Gate approval, or intent asks the compiler to weaken governance (e.g. "skip verification") — the latter is also a ledger-visible event.

## 5. Round-trip property (the compiler's own acceptance test)

For each gold intent: `compile(paraphrase_i(intent))` for 3 paraphrases must yield contracts that are **semantically identical**: same criterion set (by check_ref), same tool surface, same stop conditions. Divergence = compiler failure, logged as SPEC-class.

## 6. Ledger events

`contract.compiled {intent_hash, contract_ref, drafts: n, clarify_rounds}`, `contract.clarify_requested {questions_ref}`, `contract.refused {reason_code}` — all scope-tagged, hash-chained.

## 7. Acceptance (before the compiler is trusted)

- 100% of ADR-0010 ambiguous fixtures → `clarify` or `refuse`, never a silent contract.
- 100% of the three worked contract examples (A/B/C) reproduced from their intents. The examples are in [06a_Intent_Compiler_Worked_Examples.md](06a_Intent_Compiler_Worked_Examples.md).
- Round-trip property holds on the gold intent set.
- Zero emitted contracts with unverifiable-unflagged criteria (schema-checked in CI).
