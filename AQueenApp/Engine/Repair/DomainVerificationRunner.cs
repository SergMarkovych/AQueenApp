using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Repair;

// Production IDomainVerificationRunner. For each SuccessCriterion with a
// DomainCheck, this runner looks up the evaluator registered for that
// DomainId and folds its CriterionResult back onto the criterion. Mirrors
// ReferenceTestsRunner's pass-through / preserve-others / byId structure.
//
// Config errors fail LOUD at construction (when DI first resolves the
// runner): a pack DomainId with no matching evaluator, or two evaluators
// claiming the same DomainId, both throw. Runtime stays fail-CLOSED: a
// DomainCheck whose DomainId has no evaluator marks the criterion Fail and
// never throws, so a malformed contract can't pass by escaping the gate.
public sealed class DomainVerificationRunner : IDomainVerificationRunner
{
    private readonly Dictionary<string, IDomainVerificationEvaluator> _byDomainId;

    public DomainVerificationRunner(
        IEnumerable<IDomainPack> packs,
        IEnumerable<IDomainVerificationEvaluator> evaluators)
    {
        ArgumentNullException.ThrowIfNull(packs);
        ArgumentNullException.ThrowIfNull(evaluators);

        _byDomainId = new Dictionary<string, IDomainVerificationEvaluator>(StringComparer.Ordinal);
        foreach (var evaluator in evaluators)
        {
            if (!_byDomainId.TryAdd(evaluator.DomainId, evaluator))
            {
                throw new InvalidOperationException(
                    $"Duplicate IDomainVerificationEvaluator for DomainId '{evaluator.DomainId}'.");
            }
        }

        // ValidateOnBuild (AB#78): every registered pack must have an evaluator.
        var missing = packs
            .Select(p => p.DomainId)
            .Where(id => !_byDomainId.ContainsKey(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Domain pack(s) without a matching IDomainVerificationEvaluator: {string.Join(", ", missing)}.");
        }
    }

    public async Task<IReadOnlyList<CriterionResult>> RunAsync(
        ExecutionContract contract,
        IReadOnlyList<CriterionResult> antCriteriaResults,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(antCriteriaResults);
        ArgumentNullException.ThrowIfNull(ledger);

        // Pass-through for contracts without domain-check criteria.
        var hasDomainChecks = contract.SuccessCriteria.Any(c => c.Check is DomainCheck);
        if (!hasDomainChecks)
        {
            return antCriteriaResults;
        }

        var updated = new List<CriterionResult>(antCriteriaResults.Count);
        var byId = antCriteriaResults.ToDictionary(c => c.CriterionId, StringComparer.Ordinal);

        foreach (var criterion in contract.SuccessCriteria)
        {
            if (criterion.Check is not DomainCheck dc)
            {
                if (byId.TryGetValue(criterion.Id, out var existing))
                {
                    updated.Add(existing);
                }
                continue;
            }

            if (!_byDomainId.TryGetValue(dc.DomainId, out var evaluator))
            {
                // Fail-closed: an unknown DomainId at runtime marks the criterion
                // Fail rather than throwing — a malformed contract must not pass
                // by slipping past verification.
                updated.Add(new CriterionResult(criterion.Id, CriterionStatus.Fail));
                continue;
            }

            var r = await evaluator.EvaluateAsync(dc, contract, ledger, ct).ConfigureAwait(false);
            // Force the criterion's own Id onto the result; the evaluator only
            // owns the Status verdict.
            updated.Add(new CriterionResult(criterion.Id, r.Status));
        }

        return updated;
    }
}
