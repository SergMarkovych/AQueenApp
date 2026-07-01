namespace AQueen.Types.Gateway;

// Why a provider was skipped or failed during a fallback traversal. ErrorClass is
// the thrown exception's type name when the provider was actually called and threw;
// it is null for pre-call refusals (circuit-open, budget-exhausted).
public sealed record ProviderFailure(string ProviderName, string Reason, string ErrorClass);
