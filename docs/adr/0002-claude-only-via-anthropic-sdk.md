# ADR 0002 — Claude-only via Anthropic SDK at v1

- Status: **Accepted**
- Date: 2026-05-13
- Deciders: Serg

## Context

The spec ([docs/03-runtime-adaptive-execution.md](../03-runtime-adaptive-execution.md) §15) mandates that Execution Ants have **no direct model access** — every model call must go through a Model Gateway. The Gateway's job at v1 is:

- mediate auth (API key handling)
- audit (every call logged with run id, task id, contract id, token count, cost)
- retry (on transient failures)
- enforce model-version pinning per ExecutionContract

The Gateway's job is **not** provider abstraction at v1. The eventual canon may grow to support multiple providers; v1 does not need that.

## Decision

v1 supports **exactly one model provider**: Anthropic Claude, via the official Anthropic .NET SDK (`Anthropic.SDK` or its successor at .NET 10).

Model selection is per-run, configured via the ExecutionContract field `modelProfileRef` which resolves to a Claude model ID (default: latest Sonnet at the time of run). The Gateway exposes a single typed surface:

```csharp
Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct);
```

`ModelRequest` and `ModelResponse` are AQueen-owned types, not Anthropic SDK types. The mapping happens inside the Gateway. This keeps the rest of the codebase ignorant of the SDK, so swapping or adding providers later is a Gateway-only change.

## Consequences

- Prompt caching is in scope (claude-api guidance applies — see Anthropic SDK prompt-caching docs).
- Tool-use is in scope at v1, since IDE Ant's allowed actions (`read_file`, `edit_file`, `run_tests`) are most cleanly expressed as Claude tool definitions.
- Secrets: the Anthropic API key lives in a single source (env var `ANTHROPIC_API_KEY` for local dev). No secret broker at v1 — see ADR-0003 and the runtime-security spec for the upgrade path.
- Cost accounting is a Gateway responsibility. Every ledger entry carries token usage and cost (extracted from Anthropic response metadata).

## Reversal

Adding a second provider requires:
1. Provider-neutral types in `AQueen.Core` (most already are).
2. A second Gateway implementation.
3. A routing strategy in `ModelGateway` (`modelProfileRef` already supports it).

This is straightforward. The decision lock is only "v1 does not pay for this complexity yet."
