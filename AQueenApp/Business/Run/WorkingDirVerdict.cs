namespace AQueen.App.Business.Run
{
    // IWorkingDirPolicy.Evaluate's answer (AB#809). OutsideRoots is decided before
    // any existence probe, so a caller learns nothing about directories it may not use.
    public enum WorkingDirVerdict
    {
        Allowed,
        NotFound,
        OutsideRoots,
    }
}
