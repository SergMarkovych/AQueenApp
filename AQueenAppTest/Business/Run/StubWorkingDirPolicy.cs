using AQueen.App.Business.Run;

namespace AQueen.Tests.Business.Run
{
    // Hand-rolled IWorkingDirPolicy for the facade tests (AB#809): a fixed verdict.
    // The real root/junction semantics are covered by WorkingDirPolicyTests — here
    // only the facade's handling of the verdict is under test.
    internal sealed class StubWorkingDirPolicy(bool allowed) : IWorkingDirPolicy
    {
        public static StubWorkingDirPolicy AllowAll { get; } = new(allowed: true);

        public bool IsEnforced => !allowed;

        public IReadOnlyList<string> AllowedRoots { get; } = [];

        public bool IsAllowed(string workingDir) => allowed;
    }
}
