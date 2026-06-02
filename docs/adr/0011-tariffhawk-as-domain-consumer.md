# ADR 0011 — `IDomainPack` extension API (TariffHawk as first domain consumer)

- Status: **Proposed** (design only — no code yet; spike tracked as AB#76. Implementation deferred to AB#77/78 under the Sprint 2026-W27 forcing-function per ADR-tariffhawk-0001's tripwire.)
- Date: 2026-05-31
- Deciders: Serg
- Relates to: [ADR-0005](0005-re-architect-as-web-service.md) (web-service shape), [ADR-0010](0010-ambiguous-goal-fixtures.md) (`CheckSpec` discriminated union this extends), Story AB#86, tasks AB#77 / AB#78, `Documentation/TariffHawk/adr/0001-v4-mash-ferment-distill-staged.md` (the V4 architecture that schedules this work)

## Context

AQueenApp is a **domain-agnostic** autonomous runtime: observe → decide → act → verify under a sealed `ExecutionContract`, recording an append-only `ExecutionLedger`. The mechanical-truth path is deliberately free of any domain semantics — `Critic.ComputeFloor` scores on `dotnet test` exit codes and file-immutability checks; the `CheckSpec` discriminated union (`AQueenTypes/Types/Contracts/Checks.cs:8-24`) currently knows only `exitCode`, `fileUnchanged`, `referenceTests`.

The V4 Mash-Ferment-Distill architecture (ADR-tariffhawk-0001) wants TariffHawk to run *inside* this loop — an HS-code audit is just an observe→decide→act→verify run whose verification is a domain rule ("is this tariff classification defensible against the ruling corpus?") rather than a test exit code. But hardcoding `tariff-hawk` into the engine would collapse the domain-agnostic property that makes AQueenApp reusable (and preserves strategic options 1/2/4 in `project-aqueenapp-runtime`).

The spike question (AB#76): **what does a domain pack actually consist of, and how does it plug in without the engine learning domain semantics?**

The constraint, from `feedback-boundary-purity-vs-yagni`: the engine may reference shared *shapes* (`IDomainPack`, `DomainContext`, a `domainCheck` kind), but must never contain domain *understanding*. It routes by an opaque key; the pack interprets the payload.

## Decision

A **domain pack** is a registered, named contributor with **four** contributions. The engine knows their shape and nothing more.

1. **Identity** — `string DomainId` (e.g. `"tariff-hawk"`). The single routing key.
2. **Context** — a `DomainContext(string DomainId, JsonElement Payload)` sealed into a new nullable `ExecutionContract.Domain` field. The engine treats `Payload` as **opaque** and routes by `DomainId`; only the matching pack deserializes it.
3. **Verification** — the pack supplies `VerificationRule`s carrying a new `DomainCheck(string DomainId, string RuleId, JsonElement Params) : CheckSpec` arm of the existing discriminated union. When the in-loop verifier meets a `DomainCheck`, it dispatches to the `IDomainVerificationEvaluator` registered for that `DomainId`. **The Critic needs no change** — it already narrates ledger verification results generically (`Critic.BuildReviewPrompt`).
4. **Registration** — `services.AddDomainPack<TariffHawkDomainPack>()`, mirroring the existing `IActionHandler` collection idiom (`EngineExtensions.cs:74-78` → `ActionDispatcher` builds a `Dictionary<ActionKind, IActionHandler>`). Packs resolve as `IEnumerable<IDomainPack>` → `Dictionary<string, IDomainPack>` keyed by `DomainId`; an injected `IEnumerable<IDomainVerificationEvaluator>` keys the same way.

Contract sketch (shape, not implementation):

```csharp
// AQueenTypes — shared shapes the engine is allowed to know
public interface IDomainPack
{
    string DomainId { get; }
    IReadOnlyList<VerificationRule> VerificationRules { get; }   // domainCheck rules this pack owns
}

public interface IDomainVerificationEvaluator
{
    string DomainId { get; }
    Task<CriterionResult> EvaluateAsync(DomainCheck check, ExecutionContract contract,
                                    IReadOnlyList<ExecutionLedgerEntry> ledger, CancellationToken ct);
}

public sealed record DomainContext(string DomainId, JsonElement Payload);

// New arm on the existing union (Checks.cs)
public sealed record DomainCheck(string DomainId, string RuleId, JsonElement Params) : CheckSpec;
```

`TariffHawkDomainPack` and its `HsCodeAuditHandler` live **outside** the engine (a TariffHawk-owned assembly that references `AQueenTypes`), and register via `AddDomainPack<T>()`. The engine assembly never names `tariff-hawk`.

Verification routing is **Option A** below (engine is a pure router). Option B (grow `CriteriaEvaluator`'s switch with a generic delegate-to-pack arm) was rejected.

## Consequences

**Positive:**
- Engine stays domain-agnostic — it references shapes, never tariff semantics. Preserves strategic options 1/2/4 for AQueenApp.
- Symmetric with the established `IActionHandler` plugin idiom; no new architectural concept to learn.
- Additive to the `CheckSpec` union and the contract — existing serialized contracts in `runs/` round-trip unchanged (the `Domain` field is nullable, the `domainCheck` kind is new).
- The Critic — the most semantics-sensitive role — is untouched. Domain results reach it as ordinary ledger narration.

**Negative:**
- Three new shared types in `AQueenTypes` (`IDomainPack`, `IDomainVerificationEvaluator`, `DomainContext`) plus one `CheckSpec` arm and one DI extension. Real surface, even if small.
- `JsonElement Payload` / `Params` push type-safety to pack-internal deserialization — the engine cannot validate them. Mitigated by the pack owning a schema and failing closed on malformed payloads.
- A second dispatch table (`IDomainVerificationEvaluator` by `DomainId`) parallels the pack table; they must stay consistent (a pack with rules but no evaluator is a latent runtime gap).

**Mitigations:**
- Container-time validation: every registered `IDomainPack.DomainId` MUST have a matching `IDomainVerificationEvaluator.DomainId` (and vice versa) — assert under `ValidateOnBuild`, the same gate that caught the `IExecutionAnt` ctor ambiguity (AB#248).
- `domainCheck` evaluation is fail-closed: an unknown `DomainId` or malformed `Params` is a verification **failure**, never a silent pass — preserves the mechanical-floor honesty ADR-0010 protects.

## Alternatives considered

**Option B — concrete `CheckSpec` subtypes per domain + a generic "delegate to pack" arm in `CriteriaEvaluator`.** Slightly less new surface (no separate evaluator interface). Rejected: it couples `CriteriaEvaluator` — today a clean deterministic switch over three kinds — to the pack-resolution mechanism, and invites each domain to add its own union arm, eroding the closed discriminated union ADR-0010 relies on. Option A keeps the union closed (one `domainCheck` arm forever) and pushes all variability behind the evaluator interface.

**Option C — packs as MEF/assembly-scanned plugins discovered at runtime.** Maximal decoupling (drop a DLL, get a domain). Rejected at this stage as premature: there is exactly one consumer (TariffHawk), in-process, and the house DI idiom is explicit `AddXxx` registration, not assembly scanning. Revisit only if out-of-tree third-party packs become a real requirement.

**Option D — bake `tariff-hawk` directly into the engine, skip the abstraction.** Cheapest now. Rejected: it forecloses the domain-agnostic strategic options and contradicts `feedback-boundary-purity-vs-yagni`. The abstraction earns its cost the moment a second domain (or the OSS framing) is on the table — and the design is small enough that the premature-abstraction risk is low (the tripwire below caps it).

## Phased plan

### Phase 1 — Shared shapes (AB#77, part 1)
- Add `IDomainPack`, `IDomainVerificationEvaluator`, `DomainContext` to `AQueenTypes`.
- Add the `DomainCheck` arm to the `CheckSpec` union (`Checks.cs`) with `[JsonDerivedType(..., "domainCheck")]`.
- Add nullable `DomainContext? Domain` to `ExecutionContract`.
- **Verifiable end:** existing serialized contracts in `runs/` round-trip identically; the union accepts the new kind; no behavior change with zero packs registered.

### Phase 2 — Engine wiring (AB#77, part 2)
- `AddDomainPack<T>()` extension in `Engine/Extensions/` (new folder), registering the pack + its evaluator and mirroring the `IActionHandler` collection pattern.
- In-loop verifier (`CriteriaEvaluator` / `IdeAnt`) dispatches `DomainCheck` → matching `IDomainVerificationEvaluator`; fail-closed on no match.
- `ValidateOnBuild` consistency assertion (pack ⇔ evaluator by `DomainId`).
- **Verifiable end:** a synthetic test pack with one trivial always-pass / always-fail rule runs end-to-end through a real `RuntimeLoopTests`-style fixture; the verdict reflects the rule.

### Phase 3 — ExecutionContract verification hooks (AB#78)
- `Planner.Plan` seals `DomainContext` into the contract when a domain is requested; domain `VerificationRule`s are merged into `contract.VerificationRules`.
- Confirm Critic narration surfaces domain results unmodified (expected: no Critic code change).
- **Verifiable end:** a run with a domain pack produces a ledger whose Critic review references the domain verification result.

### Phase 4 — First real consumer (TariffHawk, out of this repo's scope)
- `TariffHawkDomainPack` + `HsCodeAuditHandler` in the TariffHawk solution, registering via `AddDomainPack<TariffHawkDomainPack>()`.
- **Verifiable end:** an HS-code audit goal runs through AQueenApp with the tariff rule scoring the outcome — no `tariff-hawk` string anywhere in the engine assembly.

Phases 1–3 are AB#77/AB#78; each is independently shippable + revertible. **All of Phase 1–4 stays gated** behind the ADR-tariffhawk-0001 tripwire: if by mid-W27 TariffHawk has surfaced no concrete need, this ADR remains Proposed and AB#77/78 ship as design-only / are descoped.

## Risks

- **Premature abstraction.** One consumer, abstracted ahead of need. Mitigation: the W27 tripwire — no real TariffHawk need by mid-sprint means we do not build Phases 1–3.
- **Opaque-payload type erosion.** `JsonElement` everywhere invites stringly-typed sprawl across future packs. Mitigation: each pack owns and validates its own payload schema; the engine never reaches into `Payload`.
- **Dispatch-table drift.** Pack registered without a matching evaluator (or vice versa) is a latent gap. Mitigation: `ValidateOnBuild` consistency assertion (Phase 2).
- **Boundary creep.** A future "convenience" that lets the engine peek at `Payload` would silently re-couple it to a domain. Mitigation: the engine assembly must not reference any pack assembly; enforce with a NetArchTest fitness function if drift is observed.

## Open questions

- Does `DomainContext` belong on `ExecutionContract` (sealed, immutable, audited in the ledger — recommended) or as side-band run metadata? Recommend on the contract: it is part of what the run was contracted to do, and the ledger should record it.
- Should a single run support **multiple** domain packs (list of `DomainContext`), or exactly one? Recommend exactly one at v1 (one run, one domain); revisit if a cross-domain audit becomes real.
- Where do domain `VerificationRule`s originate — authored into the contract by the caller, or contributed by the pack at plan time from the `DomainContext`? Recommend pack-contributed at plan time (the caller names the domain + payload; the pack knows its own rules). Decide at Phase 3.
- Does the `SemanticGrader` (ADR-0009) need domain awareness, or does goal-text grading suffice? Assume goal-text suffices at v1; revisit only if domain runs grade poorly.
