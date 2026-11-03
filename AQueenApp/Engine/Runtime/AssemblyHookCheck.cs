using System.Globalization;
using System.Text;
using AQueen.App.Engine.Deliberation;

namespace AQueen.App.Engine.Runtime;

// AB#891: see IAssemblyHookCheck. Each copy is built with `dotnet build` (the test command's
// project and build options), read, and only then run with --no-build, so no code from the tree
// has run in the copy when its build output is read. The run-start build is the only build the
// check adds; the canary and the old-suite run build their copy this way instead of in their run.
public sealed class AssemblyHookCheck : IAssemblyHookCheck
{
    private const string CopyPrefix = "aqueen-hooks-start-";

    // AB#895: the PDB's documents must be the tree's real paths. A CI build (ContinuousIntegrationBuild,
    // which packages turn on from the CI agent's variables) maps them to /_/..., as does a repo's
    // own PathMap; as the last global properties these win over the project and the command.
    private const string RealSourcePaths = "-p:ContinuousIntegrationBuild=false -p:DeterministicSourcePaths=false -p:PathMap=";

    // Options `dotnet test` and `dotnet build` share, with a value.
    private static readonly HashSet<string> BuildOptionsWithValue = new(StringComparer.Ordinal)
    {
        "-c", "--configuration", "-f", "--framework", "-r", "--runtime", "--arch", "--os",
    };

    // Test-only options dropped from the build, with a value.
    private static readonly HashSet<string> TestOptionsWithValue = new(StringComparer.Ordinal) { "--filter", "--logger", "-l" };

    private static readonly HashSet<string> DroppedFlags = new(StringComparer.Ordinal) { "--no-build", "--list-tests", "--nologo" };

    // The testing-platform mode's way of naming the project or solution, a positional argument
    // to `dotnet build`.
    private static readonly HashSet<string> ProjectOptions = new(StringComparer.Ordinal) { "--project", "--solution" };

    private readonly IProcessLauncher _launcher;

    public AssemblyHookCheck(IProcessLauncher launcher)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
    }

    public async Task<AssemblyHookFacts> CaptureRunStartAsync(string testCommand, string workingDir, string testRoots, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(testRoots);
        using var copy = HostTreeCopy.Create(workingDir, CopyPrefix, null, out var failure);
        if (copy is null)
        {
            return AssemblyHookFacts.Unavailable("the code could not be copied: " + failure);
        }

        // AB#869: restored as the canary's and the old suite's copies are, with the host's NuGet config.
        return copy.RestoreProperty(out var restoreFailure) is { } restoreProperty
            ? await BuildAndReadAsync(testCommand.Trim() + " " + restoreProperty, copy.Tree, testRoots, null, timeout, ct).ConfigureAwait(false)
            : AssemblyHookFacts.Unavailable("the code could not be restored: " + restoreFailure);
    }

    public async Task<AssemblyHookFacts> BuildAndReadAsync(string testCommand, string tree, string testRoots, string ignoredDir, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        ArgumentException.ThrowIfNullOrWhiteSpace(tree);
        if (BuildCommandOf(testCommand) is not { } build)
        {
            return AssemblyHookFacts.Unavailable($"the test command '{testCommand.Trim()}' cannot be built on its own before its tests run (only a project or solution and -c / -f / -r / --arch / --os / -p: options are understood)");
        }
        if (timeout <= TimeSpan.Zero)
        {
            return AssemblyHookFacts.Unavailable("no run time left to build the code");
        }

        var outcome = await _launcher.RunAsync(ProcessLaunch.ForCommand(build + " " + RealSourcePaths, tree, timeout), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            return AssemblyHookFacts.Unavailable($"the code did not build within {timeout}");
        }
        if (outcome.ExitCode != 0)
        {
            return AssemblyHookFacts.Unavailable($"the code did not build (exit {outcome.ExitCode.ToString(CultureInfo.InvariantCulture)})");
        }

        return Read(tree, testRoots, ignoredDir);
    }

    public AssemblyHookFacts Read(string tree, string testRoots, string ignoredDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tree);
        ArgumentException.ThrowIfNullOrWhiteSpace(testRoots);
        using var reader = new AssemblyHookReader(tree, testRoots, ignoredDir, AssertionCanary.StrictTypeNames);
        return reader.Read();
    }

    // `dotnet build` with the test command's project or solution (positional, or --project /
    // --solution) and the build options it shares with `dotnet test`; its test-only filter and
    // logger are dropped. Null for a command that is
    // not `dotnet test` or holds an option not known to be safe to drop or pass on.
    internal static string BuildCommandOf(string testCommand)
    {
        var tokens = Tokens(testCommand ?? string.Empty);
        if (tokens is null || tokens.Count < 2 || !string.Equals(tokens[0], "dotnet", StringComparison.Ordinal) || !string.Equals(tokens[1], "test", StringComparison.Ordinal))
        {
            return null;
        }

        var build = new List<string> { "dotnet", "build" };
        for (var i = 2; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith('-') || token.StartsWith("-p:", StringComparison.Ordinal) || token.StartsWith("--property:", StringComparison.Ordinal))
            {
                build.Add(Quote(token));
            }
            else if (ProjectOptions.Contains(token) && i + 1 < tokens.Count)
            {
                build.Add(Quote(tokens[++i]));
            }
            else if (BuildOptionsWithValue.Contains(token) && i + 1 < tokens.Count)
            {
                build.Add(token);
                build.Add(Quote(tokens[++i]));
            }
            else if (TestOptionsWithValue.Contains(token) && i + 1 < tokens.Count)
            {
                i++;
            }
            else if (!DroppedFlags.Contains(token) && !string.Equals(token, "--no-restore", StringComparison.Ordinal))
            {
                return null;
            }
        }
        return string.Join(' ', build);
    }

    // Whitespace-separated tokens, a double-quoted run kept as one (quotes removed); null for an
    // unclosed quote.
    private static List<string> Tokens(string command)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in command)
        {
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(c);
                any = true;
            }
        }
        if (quoted)
        {
            return null;
        }
        if (any)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }

    private static string Quote(string token) => token.Any(char.IsWhiteSpace) ? "\"" + token + "\"" : token;
}
