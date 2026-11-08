namespace AQueen.App.Engine.Runtime;

// Single source of truth for build / cache directory NAMES that the runtime
// must ignore. Lives in Runtime (the lower-level namespace) so both consumers
// can share it without the coupling pointing the wrong way: FileBaseline
// (AB#313) skips these so a src-only edit that only rebuilds bin/obj does not
// trip a FileUnchangedCheck("tests/**"), and ListFilesHandler filters them out
// of its directory listing. Keys are compared OrdinalIgnoreCase.
internal static class BuildArtifactDirs
{
    public static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        ".vscode",
        ".idea",
        "bin",
        "obj",
        "node_modules",
        ".venv",
        "__pycache__",
        ".pytest_cache",
        "dist",
        "build",
        ".next",
        ".cache",
    };

    // AB#887: the directories WorkingTreeFingerprint does not walk: Names without build/ and
    // dist/, which may hold a project (the NUKE build/_build layout) a resumed build reads.
    // The rest stay out: bin/ and obj/ are deleted by the resume purge, .git is hashed by its
    // own walk, and the IDE and tool caches (.vs is rewritten and locked while a solution is
    // open) are never consumed by a dotnet build.
    public static readonly HashSet<string> NotFingerprinted = new(
        Names.Where(n => !string.Equals(n, "build", StringComparison.OrdinalIgnoreCase) && !string.Equals(n, "dist", StringComparison.OrdinalIgnoreCase)),
        StringComparer.OrdinalIgnoreCase);

    // AB#887: the directories the resume purge (BuildOutputPurge.Everything) does not enter:
    // Names without build/ and dist/ (a NUKE build/_build project has its own obj/) and
    // without bin/ and obj/ (the output it clears). A bin/ under node_modules, a venv or an
    // IDE or tool cache is not .NET build output, and deleting it breaks what owns it.
    public static readonly HashSet<string> NotPurged = new(
        Names.Where(n => n is not ("build" or "dist" or "bin" or "obj")),
        StringComparer.OrdinalIgnoreCase);
}
