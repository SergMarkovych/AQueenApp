# ADR 0001 — .NET 10 only at v1 (defer Python and React)

- Status: **Accepted — superseded in part by [ADR-0005](0005-re-architect-as-web-service.md)**
- Date: 2026-05-13
- Deciders: Serg

> **Superseded in part (2026-05-15):** the "local learning vehicle" framing in
> this ADR no longer holds — AQueen was re-architected into a deployable web
> service (ADR-0005). The .NET 10 target and the "Python and React deferred"
> decision still stand; only the project-character framing changed.

## Context

The eventual AQueen target stack is **C# / .NET 10 + Python + React** (operator console, eval pipeline). For v1 the only demo is the failing-test → passing-test scenario (see [docs/04-v0-plan.md](../04-v0-plan.md)). That demo needs: typed contracts, a runtime loop, file I/O, a process runner (`dotnet test`), an HTTP client for Anthropic, and JSONL writing. All of those are first-class .NET.

Adding Python now buys nothing — there is no ledger volume to analyze and no eval pipeline to run. Adding React now buys nothing — there is no human checkpoint UI and no multi-run dashboard.

## Decision

v1 ships in **C# / .NET 10 only**. No Python project. No React project. No JavaScript toolchain.

The eventual three-language stack remains the target. It will be introduced when the load demands it:

- `aqueen-learning/` (Python) is introduced when there are ≥ N ledgers worth analyzing and a concrete eval question.
- `AQueen.Console.Web/` (React) is introduced when there is a multi-run dashboard requirement or a human checkpoint UX requirement.

## Consequences

- Single-language repo at v1 — simpler toolchain, faster iteration, easier CI later.
- Operator UX at v1 is CLI only. The fixture demo runs via `dotnet run` or as a test entry point.
- All model calls route through `AQueen.Host/ModelGateway` regardless. When Python lands, it calls the same gateway over HTTP. This keeps ADR-0002 stable.
- No premature multi-project split inside .NET either. v1 ships `AQueen.Core` + `AQueen.Host` + two test projects. New projects appear only when a real reason exists to split.

## Reversal

This ADR is cheap to reverse once we have actual reasons. The trigger for adding Python/React is a documented requirement (ledger-analysis question or UI workflow), not a hypothetical "we might want it."
