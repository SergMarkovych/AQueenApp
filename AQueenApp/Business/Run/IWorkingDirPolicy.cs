namespace AQueen.App.Business.Run
{
    // Decides whether a run may work in a directory (AB#809). Checked on every run
    // start (RunFacade.StartRunAsync) and again before every drive, resumed runs
    // included (RunExecutionService.DriveRunAsync).
    public interface IWorkingDirPolicy
    {
        // False when no roots are configured: every existing directory is allowed.
        bool IsEnforced { get; }

        IReadOnlyList<string> AllowedRoots { get; }

        WorkingDirVerdict Evaluate(string workingDir);

        // True only for an existing directory the run may use.
        bool IsAllowed(string workingDir);
    }

    public static class WorkingDirPolicyExtensions
    {
        public static string OutsideRootsMessage(this IWorkingDirPolicy policy, string workingDir)
        {
            ArgumentNullException.ThrowIfNull(policy);
            return $"workingDir is outside the allowed roots: {workingDir} (allowed: {string.Join("; ", policy.AllowedRoots)})";
        }
    }
}
