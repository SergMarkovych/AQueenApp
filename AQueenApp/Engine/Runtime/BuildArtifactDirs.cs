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
}
