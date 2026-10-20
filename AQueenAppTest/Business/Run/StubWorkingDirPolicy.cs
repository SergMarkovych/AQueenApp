using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.Tests.Business.Run
{
    // Hand-rolled IWorkingDirPolicy for the facade / executor tests (AB#809): a fixed
    // verdict. The real root/junction semantics are covered by WorkingDirPolicyTests —
    // here only the caller's handling of the verdict is under test. Unconfigured is
    // the real policy with no roots (guard off: any existing directory), the
    // production default for callers that are not testing the guard.
    internal sealed class StubWorkingDirPolicy(WorkingDirVerdict verdict) : IWorkingDirPolicy
    {
        public static IWorkingDirPolicy Unconfigured { get; } =
            new WorkingDirPolicy(Options.Create(new RunWorkspaceOptions()));

        public bool IsEnforced => true;

        public IReadOnlyList<string> AllowedRoots { get; } = [@"X:\allowed"];

        public WorkingDirVerdict Evaluate(string workingDir) => verdict;

        public bool IsAllowed(string workingDir) => verdict == WorkingDirVerdict.Allowed;

        // Path identity is not part of the stubbed verdict: the real resolution.
        public string ResolveRealPath(string workingDir) => Unconfigured.ResolveRealPath(workingDir);
    }
}
