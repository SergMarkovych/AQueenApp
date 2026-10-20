using AQueen.Types.Enums;

namespace AQueen.Types.Contracts;

// The LLM-supplied subset of an ExecutionContract emitted by the
// intent -> Task Contract compiler (AB#531). v1 is intentionally minimal:
// the model proposes only the Goal and the SuccessCriteria; the
// ContractCompiler fills every other field via Planner.BuildContract's
// defaults. The nested CheckSpec polymorphism (discriminated on "kind")
// already makes the success criteria cleanly System.Text.Json-deserializable.
public sealed record ContractDraft(
    string Goal,
    IReadOnlyList<SuccessCriterion> SuccessCriteria,
    RiskClass? RiskClass = null);
