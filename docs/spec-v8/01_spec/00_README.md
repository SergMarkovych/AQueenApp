# AQueen MASTER v8.0 — Full Specification Bundle (2026-07-10, v7.4)

Complete canon: system spec + three module specs + three Tier-1 detailed specs + gate documents + live open-items register + local-model context pack.

| File | Contents |
|---|---|
| 01_MASTER_v7_System.md | System level: identity charter (one system / three modules), invariants, module boundaries + scoped bridge envelope, gates 0/A/B/C/T, metrics contract, precedence. |
| 02_Module_M1_Engine.md | Governance engine: roles, Task Contract + born-verifiable rule, councils (ACP), runtime, Gateway v2 requirements, Dual-Gate, benchmark, evolution ledger, security. |
| 03_Module_M2_Knowledge.md | Knowledge layer: two-store design, scoped Evidence Memory port, verify-then-remember, scoping model (par.8), retrieval & graph construction (par.9), acceptance gates. |
| 04_Module_M3_Talent.md | Talent app: product structure, citation-first rules, M1+M2 consumption, stack, compliance gate. |
| 05_Open_Items.md | Live register: 49 items with statuses (1,2,4,5,6 marked DONE/protocol-ready). |
| 06_Spec_Intent_Compiler.md | Tier 1.1: compile interface, 5 ambiguity triggers, refusal criteria, round-trip property, acceptance. |
| 06a_Intent_Compiler_Worked_Examples.md | Worked contract examples A/B/C for doc 06 §7 (ADR-0022 Phase 2), backed by `AQueenAppTest/Fixtures/Compiler/worked-examples.json`. |
| 07_Spec_Human_Gate.md | Tier 1.2: routing table, queue schema, approve/reject/amend/defer semantics, timeout=reject, SLAs, CLI-first interface. |
| 08_Spec_Termination_Progress.md | Tier 1.3: done-predicate, ledger-observable no-progress + tripwire, precedence order, guard placement, saga compensation. |
| 09_Local_Model_Context_Pack.md | Regenerated ~3k-token context pack matching v7.3 (supersedes the v6-era pack). |
| ADR-0018_GATE-A_closure.md (formerly ADR-015, renumbered AB#765) | Gate closure: spent gate recorded, honesty-primary baseline, ready-to-append ledger event. |
| GATE0_attribution_dryrun_protocol.md | Executable 48h protocol: 12 injectors, blind deterministic attributor, pre-registered PASS/COND/FAIL bars. |

## Use with local models
Paste 09 (context pack) + the one file relevant to the task. All plain markdown, self-contained.

## Execution order
1. Append ADR-0018 (formerly ADR-015) ledger event. 2. Build GATE 0 harness (Block 1) and run the 48h protocol. 3. If PASS: M2 build unblocks per 03 par.9. In parallel: powered gold set; items 23-27.
