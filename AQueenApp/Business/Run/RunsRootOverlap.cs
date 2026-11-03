namespace AQueen.App.Business.Run
{
    // IWorkingDirPolicy.EvaluateRunsRootOverlap's answer (AB#820). Overlaps: the folder is the
    // runs root, sits inside it, or contains it (its configured path or its real one).
    // Unresolvable: the folder's path cannot be resolved, so no overlap can be ruled out; it is
    // refused too, with its own reason.
    public enum RunsRootOverlap
    {
        Clear,
        Overlaps,
        Unresolvable,
    }
}
