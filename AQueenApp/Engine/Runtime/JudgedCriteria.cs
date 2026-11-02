using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 and D6 (AB#876). On an "Add a feature" run with FeatureTasks:Enabled on, a prose-only
// criterion is Judged: no machine check grades it, it does not block in-loop convergence, and the
// judge's score for it can only reject the run (Critic). Every other run grades it as before.
//
// The machine floor, one rule with FeatureProof.ProvableCriteria: the goal is machine-proven by a
// feature criterion, a test command other than the old-suite check. The old-suite check (tests-pass)
// stands in for the goal only in a contract that states no goal criterion of its own, which is the
// Planner's scaffold (AB#875). A contract with prose criteria and no feature criterion has nothing
// the tests prove about the goal, so it is never accepted: each judged criterion fails with
// NoMachineCriterion.
internal static class JudgedCriteria
{
    public const string NoMachineCriterion = "a feature needs at least one requirement the tests can prove";

    public static bool IsJudged(SuccessCriterion criterion, bool judgeProse)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        return judgeProse && criterion.ProseOnly;
    }

    // provable: FeatureProof.ProvableCriteria of the contract.
    public static bool LacksMachineCriterion(ExecutionContract contract, IReadOnlyList<SuccessCriterion> provable)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(provable);
        return contract.SuccessCriteria.Any(c => c.ProseOnly)
            && !provable.Any(c => c.Check is ExitCodeCheck { RequireBaselineTests: false });
    }

    public static IReadOnlyList<CriterionResult> ApplyMachineFloor(
        IReadOnlyList<CriterionResult> criteria, ExecutionContract contract, IReadOnlyList<SuccessCriterion> provable)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        return LacksMachineCriterion(contract, provable)
            ? [.. criteria.Select(c => c.Status == CriterionStatus.Judged ? new CriterionResult(c.CriterionId, CriterionStatus.Fail, NoMachineCriterion) : c)]
            : criteria;
    }
}
