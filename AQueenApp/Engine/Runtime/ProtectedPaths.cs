using AQueen.App.Business.Run;

namespace AQueen.App.Engine.Runtime;

// AB#818: files no agent write tool may touch, whatever the contract's editable
// glob says ("**" included). aqueen-fixture.json at the working-dir root decides
// what the NEXT run copies and executes, so an agent able to edit it could arm a
// later run.
//
// Matched on the file name at the working-dir root, case-insensitively. The path is
// normalized first: Path.GetFullPath expands an 8.3 short name (AQUEEN~1.JSO) and
// drops trailing dots / spaces, an alternate data stream suffix (":$DATA") is cut,
// and the parent directory is also compared on its real path so a junction back to
// the working dir is caught. A path that cannot be normalized is treated as
// protected.
//
// AB#850: .git at any depth is protected too, the directory and everything under it
// and a ".git" file (a gitdir: pointer to another repo). Repo config there names
// programs git runs (core.fsmonitor, hooks, filter drivers), and no agent action needs
// to write it. Each segment is compared with its stream suffix and trailing dots /
// spaces cut, on the lexical path and again on the real path of the parent, so a link
// into a .git directory is caught.
//
// AB#861: build and test configuration at any depth is protected too: *.props, *.targets,
// *.sln, *.slnx, *.slnf, *.runsettings, *.user (<project>.csproj.user is imported by
// Microsoft.Common.CurrentVersion.targets), global.json, nuget.config and Directory.Build.rsp,
// by the file name's last segment (stream suffix and trailing dots / spaces cut), case-
// insensitively. MSBuild and VSTest pick them up without being asked, so a root
// Directory.Build.targets with <Compile Remove="tests/..."/> makes dotnet test exit 0 with
// no test run, and no agent fix needs to write one. That includes the generated
// obj/*.nuget.g.props / .targets MSBuild imports; IsBuildOutput tells callers that diff a
// build's own writes which of those the build produced. Project files (*.csproj) are
// deliberately not here: a fix may add a PackageReference, so ProjectShapes guards what an
// edit there may change instead.
//
// AB#895: and the testing platform's run configuration: testconfig.json, *.testconfig.json and
// a project's Properties/launchSettings.json, which `dotnet test` on that platform applies to
// the test app (variables such as DOTNET_STARTUP_HOOKS, extra arguments) without being asked.
//
// tests/ (where ReferenceTestsRunner mirrors the hidden suite) is deliberately not
// on this list: ambiguous-goal contracts expect the agent to author tests there,
// the runner overwrites it at run end anyway, and the standard contract already
// forbids tests/** through its ForbiddenActions.
internal static class ProtectedPaths
{
    internal const string FixtureMarkerFileName = "aqueen-fixture.json";

    private const string GitDirName = ".git";

    private static readonly string[] WorkingDirRootFiles = [FixtureMarkerFileName];

    private static readonly char[] SegmentSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private const string LaunchSettingsFileName = "launchSettings.json";

    private const string LaunchSettingsDirName = "Properties";

    private static readonly string[] BuildConfigExtensions = [".props", ".targets", ".sln", ".slnx", ".slnf", ".runsettings", ".user", ".testconfig.json"];

    private static readonly string[] BuildConfigFileNames = ["global.json", "nuget.config", "Directory.Build.rsp", "testconfig.json"];

    private static readonly string[] BuildOutputDirNames = ["bin", "obj"];

    internal static bool IsProtected(string workingDir, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        string fullPath;
        string root;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(workingDir, relativePath));
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        if (IsInGitDir(root, fullPath))
        {
            return true;
        }

        var name = SegmentName(Path.GetFileName(fullPath));
        if (IsBuildConfigName(name, SegmentName(Path.GetFileName(Path.GetDirectoryName(fullPath) ?? string.Empty))))
        {
            return true;
        }

        if (!WorkingDirRootFiles.Any(protectedName => string.Equals(name, protectedName, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null)
        {
            return false;
        }

        if (string.Equals(Path.TrimEndingDirectorySeparator(parent), root, WorkingDirPolicy.PathComparison))
        {
            return true;
        }

        var realParent = WorkingDirPolicy.RealPathOf(parent);
        var realRoot = WorkingDirPolicy.RealPathOf(root);
        return realParent is null
            || realRoot is null
            || string.Equals(realParent, realRoot, WorkingDirPolicy.PathComparison);
    }

    // AB#867: a project file, by its last path segment's extension ending in "proj"
    // (.csproj, .fsproj, .vbproj, .proj, ...), the *.*proj pattern MSBuild and dotnet test
    // use to find a project in a folder. Editing one stays allowed (see above); adding one
    // is frozen build configuration under ADR-0025 D2, so create_file refuses it.
    internal static bool IsProjectFile(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        var name = SegmentName(relativePath.Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty);
        var extension = Path.GetExtension(name);
        return extension.Length >= ".proj".Length
            && extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase);
    }

    // AB#861: a build or test configuration file, by its last path segment (AB#895: and, for a
    // launch profile, the one before it).
    internal static bool IsBuildConfig(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        var segments = relativePath.Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0
            && IsBuildConfigName(SegmentName(segments[^1]), segments.Length > 1 ? SegmentName(segments[^2]) : string.Empty);
    }

    // AB#861: a build configuration file under a bin/ or obj/ directory, as a build writes
    // them (obj/<project>.nuget.g.props). Only for callers that diff a tree a build ran in.
    internal static bool IsBuildOutput(string relativePath)
        => IsBuildConfig(relativePath)
            && relativePath
                .Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries)
                .SkipLast(1)
                .Any(segment => BuildOutputDirNames.Any(dir => string.Equals(SegmentName(segment), dir, StringComparison.OrdinalIgnoreCase)));

    private static bool IsBuildConfigName(string name, string parent)
        => BuildConfigFileNames.Any(file => string.Equals(name, file, StringComparison.OrdinalIgnoreCase))
            || BuildConfigExtensions.Any(ext => name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            || (string.Equals(name, LaunchSettingsFileName, StringComparison.OrdinalIgnoreCase) && string.Equals(parent, LaunchSettingsDirName, StringComparison.OrdinalIgnoreCase));

    // A path that cannot be resolved to its real location is treated as inside .git.
    private static bool IsInGitDir(string root, string fullPath)
    {
        if (HasGitSegment(Path.GetRelativePath(root, fullPath)))
        {
            return true;
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null)
        {
            return false;
        }

        var realParent = WorkingDirPolicy.RealPathOf(parent);
        var realRoot = WorkingDirPolicy.RealPathOf(root);
        return realParent is null
            || realRoot is null
            || HasGitSegment(Path.GetRelativePath(realRoot, realParent));
    }

    private static bool HasGitSegment(string relativePath)
        => relativePath
            .Split(SegmentSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => string.Equals(SegmentName(segment), GitDirName, StringComparison.OrdinalIgnoreCase));

    // A segment without an alternate data stream suffix or trailing dots / spaces.
    internal static string SegmentName(string segment)
    {
        var streamSeparator = segment.IndexOf(':', StringComparison.Ordinal);
        return (streamSeparator >= 0 ? segment[..streamSeparator] : segment).TrimEnd('.', ' ');
    }
}
