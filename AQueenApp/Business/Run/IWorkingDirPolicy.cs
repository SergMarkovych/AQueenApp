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

        // AB#821: the directory's identity, so two spellings of one directory compare
        // equal: full path, \\?\ / \\.\ device prefix removed, trailing separator
        // trimmed, and every symlink / junction in the chain chased to its target (the
        // resolution Evaluate checks containment on). Independent of the roots. Null
        // for a blank path or one that cannot be resolved. Does not unify aliases a
        // path string cannot reveal (a loopback UNC share, an 8.3 short name); projects
        // refuse network paths (WorkingDirPolicy.IsNetworkPath) for that reason.
        string ResolveRealPath(string workingDir);

        // AB#820: true when the directory's real path is the runs root (RunsRootPath), sits
        // inside it, or contains it: a run there could edit its own ledger, journal, outcome
        // and audit files. Independent of the allowed roots, so it holds with the guard off.
        // A path that cannot be resolved counts as overlapping (fail closed).
        bool OverlapsRunsRoot(string workingDir);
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
