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

    // AB#887: the directories the resume checks leave out, a narrower set than Names because
    // build/ and dist/ may hold a project (the NUKE build/_build layout) and a resumed build
    // reads what is there. WorkingTreeFingerprint does not walk these: bin/ and obj/ are
    // deleted by the resume purge, node_modules is not .NET source, and .git is hashed by its
    // own walk.
    public static readonly HashSet<string> NotFingerprinted = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "bin",
        "obj",
        "node_modules",
    };

    // AB#887: the directories the resume purge (BuildOutputPurge.Everything) does not enter.
    // A bin/ there is a package's or a venv's own, not .NET build output, and deleting it
    // breaks the package.
    public static readonly HashSet<string> NotPurged = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        ".venv",
    };
}
