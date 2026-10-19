namespace AQueen.App.Business.Run
{
    // Decides whether a run may work in a directory (AB#809). Every run start goes
    // through RunFacade.StartRunAsync, which asks this after the exists-check.
    public interface IWorkingDirPolicy
    {
        // False when no roots are configured: every existing directory is allowed.
        bool IsEnforced { get; }

        IReadOnlyList<string> AllowedRoots { get; }

        bool IsAllowed(string workingDir);
    }
}
