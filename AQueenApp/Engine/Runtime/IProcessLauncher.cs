using System.Text;

namespace AQueen.App.Engine.Runtime;

// AB#845 / ADR-0024 D1: the one way the host starts a process. Every agent-executed command
// (run_tests and the loop's verify runs, criterion commands, the --list-tests listing,
// reference tests, the Claude CLI gateway and delegate) goes through it; the host runs no
// git of its own (AB#851). The launcher owns the environment (host secrets scrubbed, build servers off), the
// time limit, output capture and the process containment: the command's whole tree is
// killed when it exits, times out, is cancelled, or the host stops.
public interface IProcessLauncher
{
    // A timeout returns TimedOut (ExitCode -1). Cancellation, and a host that stops while the
    // command runs, throw OperationCanceledException. A program that cannot be started throws
    // Win32Exception.
    Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct);
}

// No shell: FileName is resolved by the OS (PATH), and the arguments are either Arguments,
// passed verbatim, or ArgumentList, each element quoted as one argument. Never both.
public sealed record ProcessLaunch
{
    public required string FileName { get; init; }

    public string Arguments { get; init; }

    public IReadOnlyList<string> ArgumentList { get; init; } = [];

    // Null: the host's current directory.
    public string WorkingDirectory { get; init; }

    // Required and positive: no command runs unbounded.
    public required TimeSpan Timeout { get; init; }

    // Written to the child's stdin, which is then closed. Null: stdin is closed at once.
    public string StandardInput { get; init; }

    // Null: the console's output code page, as Process uses by default.
    public Encoding OutputEncoding { get; init; }

    // The variables the child starts from. Null: the host's environment.
    public IReadOnlyDictionary<string, string> Environment { get; init; }

    // Variables of that environment to withhold from the child. Default: the AB#818 /
    // AB#831 repo-code allowlist (everything ChildEnvironment.IsInherited refuses).
    public Func<string, bool> WithholdVariable { get; init; } = name => !ChildEnvironment.IsInherited(name);

    // Set on the child's environment after the scrub.
    public IReadOnlyDictionary<string, string> EnvironmentOverrides { get; init; }

    // "dotnet test --filter X": the first space splits the program from its arguments, which
    // are passed verbatim (the AB#843 criterion commands quote their own logger arguments).
    public static ProcessLaunch ForCommand(string command, string workingDir, TimeSpan timeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var trimmed = command.Trim();
        var firstSpace = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return new ProcessLaunch
        {
            FileName = firstSpace < 0 ? trimmed : trimmed[..firstSpace],
            Arguments = firstSpace < 0 ? null : trimmed[(firstSpace + 1)..],
            WorkingDirectory = workingDir,
            Timeout = timeout,
        };
    }
}

// TimedOut: the launch hit its timeout and its process tree was killed; ExitCode is then -1.
public sealed record ProcessOutcome(int ExitCode, string Stdout, string Stderr, bool TimedOut = false);
