using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025: whether the sealed contract lets the run add a new test file, asked of the same
// policy the sandbox enforces (ADR-0025 AD-1): the contract carries discovered test roots and the
// run may add tests. Without a policy the contract alone answers (it carries test roots only when
// the policy built it add-only).
internal static class ContractTestAdditions
{
    public static bool Allowed(ExecutionContract contract, ITestEditPolicy policy = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return policy?.AllowsNewTests(contract) ?? TestEditRules.RootsOf(contract) is not null;
    }
}
