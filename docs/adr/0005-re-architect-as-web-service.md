# ADR 0005 — Re-architect AQueen as a web service in the house architecture

- Status: **Accepted**
- Date: 2026-05-15
- Deciders: Serg
- Supersedes (in part): [ADR-0001](0001-dotnet-10-only-at-v1.md)

## Context

AQueen was first built as a local CLI agent runtime: `AQueen.Core` (typed
contracts/ledger/gateway records) + `AQueen.Host` (console host running the
observe-decide-act-verify loop), 13 commits deep, with the runtime loop proven
end-to-end against the fixture.

The owner then decided AQueen must follow the organization's standard backend
architecture — the layout produced by the `create-dotnet-app` skill: a 7-project
solution (`Web API + AppTest + Types + Helper + NuGet + Tester + DevOps`) with
DI partial-class extensions, `Result<T>` facades, EF Core, and Azure-DevOps
pipeline placeholders.

The CLI runtime and the house Web-API shape are different *kinds* of project,
but the agent engine itself — the Gateway, Action Sandbox, Ants, and the
Deliberation/Repair roles — is delivery-mechanism-agnostic. It does not have to
be discarded; it can move behind an HTTP layer.

## Decision

Re-architect AQueen as a **web service in the house architecture**, at a fresh
repository `D:\Git\AQueenApp`.

- `AQueen.Core` → `AQueenTypes` (assembly `AQueenMessages`), namespaces
  `AQueen.Types.*`. Records stay records — the execution-truth immutability
  invariants require it, even though the scaffold's Sample types are mutable.
- The agent engine moves into `AQueenApp/Engine/` (`AQueen.App.Engine.*`) as the
  **service layer** behind the HTTP surface — Gateway, Runtime/Action-Sandbox,
  Ants, Deliberation (Queen/Planner), Repair (Critic/Healer).
- HTTP surface: `RunsController` + `RunFacade`. The run API is **asynchronous** —
  `POST /api/runs` returns `202 Accepted` with a run id, the run executes on a
  background `IHostedService`, and `GET /api/runs/{runId}` is polled for status
  and the eventual `Outcome`. Agent runs take minutes (LLM calls + `dotnet test`
  subprocesses), so a synchronous request would time out.
- The seeded Sample CRUD entity is removed end to end; `AQueenHelper` retargets
  to a typed `RunHelper` client for the run API.

## What this supersedes

- ADR-0001's framing of AQueen as a **".NET-10-only local learning vehicle"** is
  superseded. AQueen is now a deployable web service. The .NET 10 target itself
  still holds; Python and React remain out of scope (no eval pipeline or
  operator console is in the v1 surface).
- ADR-0004 (King folded into Planner) **still holds** — the re-architecture did
  not add a second Ant type or execution mode.
- ADR-0002 (Claude-only via the Anthropic SDK) and ADR-0003 (Markdown specs in
  the repo) **still hold**.

## Consequences

- The agent loop, the contract/ledger/gateway type set, the Action Sandbox, the
  Model Gateway with its retry/audit, and the fixture are all preserved — the
  re-architecture re-homed them, it did not rewrite them.
- The v0-plan's "CLI demo" framing is rewritten for the HTTP-API framing (the
  failing-test → passing-test scenario becomes a `POST /api/runs` against the
  fixture path). See [04-v0-plan.md](../04-v0-plan.md).
- Persistence picks up an EF-backed run index — see [ADR-0006](0006-hybrid-persistence.md).
- The original `D:\Git\AQueen` repository is retained on disk **as an archive**.
  Its 13-commit history is not carried into `D:\Git\AQueenApp`; the new repo
  starts clean. Nothing was pushed to a remote, so the archive is the only
  record of the pre-re-architecture history.

## Reversal

Effectively irreversible — this is a structural commitment to the house
architecture. The agent engine could in principle be lifted back into a console
host, but there is no reason to: the HTTP surface is additive over the same
engine.
