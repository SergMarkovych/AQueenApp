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

        // AB#820: Overlaps when the directory (its full path or its real path) is the runs root
        // (RunsRootPath: its configured path or its real path), sits inside it, or contains
        // it: a run there could edit its own ledger, journal, outcome and audit files.
        // Unresolvable when its path cannot be resolved. Independent of the allowed roots, so
        // it holds with the guard off.
        RunsRootOverlap EvaluateRunsRootOverlap(string workingDir);

        // AB#820: the runs root as configured (RunsRootPath.Full), for the refusal message.
        string RunsRoot { get; }
    }

    public static class WorkingDirPolicyExtensions
    {
        public static string OutsideRootsMessage(this IWorkingDirPolicy policy, string workingDir)
        {
            ArgumentNullException.ThrowIfNull(policy);
            return $"workingDir is outside the allowed roots: {workingDir} (allowed: {string.Join("; ", policy.AllowedRoots)})";
        }

        // AB#820: null when the folder is clear of the runs root; otherwise the code and the
        // reason, one each for an overlap and for a folder that cannot be resolved.
        public static WorkingDirRefusal RunsRootRefusal(this IWorkingDirPolicy policy, string workingDir)
        {
            ArgumentNullException.ThrowIfNull(policy);
            return policy.EvaluateRunsRootOverlap(workingDir) switch
            {
                RunsRootOverlap.Overlaps => new WorkingDirRefusal(
                    RunErrorCodes.WorkingDirHoldsRunRecords, WorkingDirPolicy.RunsRootOverlapMessage(policy.RunsRoot)),
                RunsRootOverlap.Unresolvable => new WorkingDirRefusal(
                    RunErrorCodes.WorkingDirUnresolvable, WorkingDirPolicy.UnresolvableMessage(workingDir)),
                _ => null,
            };
        }
    }
}
