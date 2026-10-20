using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Repair;

// ReferenceTests:HoldoutRoots / AllowedCommands enforcement (AB#818).
//
// Source: must be an absolute local path (relative, UNC, \\?\ and \\.\ device paths
// are refused), and its real path (every symlink / junction chased, as for
// RunWorkspace roots) must sit inside the real path of a holdout root. It must not be
// the working dir, inside it, or contain it.
//
// Command: split on whitespace exactly as ReferenceTestsRunner starts it. The first
// token must equal an allowlisted executable (case-insensitive on Windows, so a
// path-qualified "C:\x\dotnet.exe" or "./dotnet" never matches "dotnet") and the second
// its verb (ordinal). Every further argument is refused if it contains a shell
// metacharacter or control char, a "..", a ':' (drive letters, URLs, alternate data
// streams), or any '='/','-separated part starting with '/' or '\' (rooted / UNC).
public sealed class ReferenceTestsPolicy : IReferenceTestsPolicy
{
    private static readonly StringComparison ExecutableComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly string[] _holdoutRoots;
    private readonly (string Executable, string Verb)[] _allowedCommands;

    public ReferenceTestsPolicy(IOptions<ReferenceTestsOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value ?? new ReferenceTestsOptions();
        _holdoutRoots = [.. (value.HoldoutRoots ?? []).Where(root => !string.IsNullOrWhiteSpace(root))];
        AllowedCommands = ReferenceTestsOptions.EffectiveAllowedCommands(value);
        _allowedCommands = [.. AllowedCommands
            .Select(entry => ReferenceTestsOptions.TryParseCommand(entry, out var executable, out var verb) ? (executable, verb) : default)
            .Where(entry => entry.executable is not null)];
    }

    // No holdout roots: every request is refused. For call sites built without DI.
    public static ReferenceTestsPolicy Disabled { get; } = new(Options.Create(new ReferenceTestsOptions()));

    public bool IsEnabled => _holdoutRoots.Length > 0;

    public IReadOnlyList<string> HoldoutRoots => _holdoutRoots;

    public IReadOnlyList<string> AllowedCommands { get; }

    public ReferenceTestsVerdict Evaluate(string source, string command, string workingDir)
    {
        if (!IsEnabled)
        {
            return ReferenceTestsVerdict.Refuse(
                $"reference tests are disabled: {ReferenceTestsOptions.SectionName}:{nameof(ReferenceTestsOptions.HoldoutRoots)} is not configured");
        }

        var sourceRefusal = SourceRefusal(source, workingDir, out var realSource);
        if (sourceRefusal is not null)
        {
            return ReferenceTestsVerdict.Refuse(sourceRefusal);
        }

        var commandRefusal = CommandRefusal(command, out var executable, out var arguments);
        if (commandRefusal is not null)
        {
            return ReferenceTestsVerdict.Refuse(commandRefusal);
        }

        return ReferenceTestsVerdict.Allow(new ReferenceTestsInvocation(realSource, executable, arguments));
    }

    private string SourceRefusal(string source, string workingDir, out string realSource)
    {
        realSource = null;
        if (string.IsNullOrWhiteSpace(source))
        {
            return "referenceTestsSource is empty";
        }

        if (!Path.IsPathFullyQualified(source))
        {
            return $"referenceTestsSource must be an absolute path: {source}";
        }

        if (source.StartsWith(@"\\", StringComparison.Ordinal)
            || source.StartsWith("//", StringComparison.Ordinal)
            || WorkingDirPolicy.IsNetworkPath(source))
        {
            return $"referenceTestsSource must be a local path, not a network or device path: {source}";
        }

        realSource = WorkingDirPolicy.RealPathOf(source);
        if (realSource is null)
        {
            return $"referenceTestsSource could not be resolved: {source}";
        }

        var resolvedSource = realSource;
        if (!_holdoutRoots.Any(root => WorkingDirPolicy.RealPathOf(root) is { } realRoot && WorkingDirPolicy.IsSameOrUnder(resolvedSource, realRoot)))
        {
            return $"referenceTestsSource is outside {ReferenceTestsOptions.SectionName}:{nameof(ReferenceTestsOptions.HoldoutRoots)}: {source}";
        }

        var realWorkingDir = WorkingDirPolicy.RealPathOf(workingDir);
        if (realWorkingDir is null)
        {
            return "the run's working dir could not be resolved";
        }

        if (WorkingDirPolicy.IsSameOrUnder(realSource, realWorkingDir) || WorkingDirPolicy.IsSameOrUnder(realWorkingDir, realSource))
        {
            return $"referenceTestsSource must be outside the working dir and must not contain it: {source}";
        }

        return null;
    }

    private string CommandRefusal(string command, out string executable, out IReadOnlyList<string> arguments)
    {
        executable = null;
        arguments = null;
        var tokens = (command ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        var allowed = string.Join(", ", AllowedCommands);
        if (tokens.Length < 2)
        {
            return $"referenceTestsCommand is not an allowed command (allowed: {allowed})";
        }

        var exe = tokens[0];
        var verb = tokens[1];
        var match = Array.Find(_allowedCommands, entry => string.Equals(entry.Executable, exe, ExecutableComparison) && string.Equals(entry.Verb, verb, StringComparison.Ordinal));
        if (match.Executable is null)
        {
            return $"referenceTestsCommand is not an allowed command (allowed: {allowed})";
        }

        for (var i = 2; i < tokens.Length; i++)
        {
            var argumentRefusal = ArgumentRefusal(tokens[i]);
            if (argumentRefusal is not null)
            {
                return $"referenceTestsCommand argument {i - 1} {argumentRefusal}";
            }
        }

        executable = match.Executable;
        arguments = tokens[1..];
        return null;
    }

    private static string ArgumentRefusal(string argument)
    {
        if (ReferenceTestsOptions.ContainsShellMetacharacter(argument))
        {
            return "contains a shell metacharacter";
        }

        if (argument.Contains("..", StringComparison.Ordinal))
        {
            return "contains '..'";
        }

        if (argument.Contains(':', StringComparison.Ordinal))
        {
            return "contains ':'";
        }

        if (argument.Split('=', ',').Any(part => part.StartsWith('/') || part.StartsWith('\\')))
        {
            return "names a rooted or network path";
        }

        return null;
    }
}
