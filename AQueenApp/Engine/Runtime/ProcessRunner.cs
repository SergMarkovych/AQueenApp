using System.Diagnostics;
using System.Text;

namespace AQueen.App.Engine.Runtime;

// Spawns a subprocess with the sandbox-safe defaults shared by the run_tests
// handler and the success-criteria verifier: no shell, no argument injection,
// host secrets scrubbed from the child environment (ChildEnvironment).
internal static class ProcessRunner
{
    private static readonly TimeSpan KillReapTimeout = TimeSpan.FromSeconds(10);

    // TimedOut: a bounded run hit its timeout and its process tree was killed; ExitCode is
    // then -1.
    public sealed record ProcessOutcome(int ExitCode, string Stdout, string Stderr, bool TimedOut = false);

    // Unbounded: waits until the process exits; cancellation stops the wait only.
    public static Task<ProcessOutcome> RunAsync(
        string command,
        string workingDir,
        CancellationToken ct)
        => RunAsync(command, workingDir, timeout: null, ct);

    // AB#843: with a timeout the run is bounded. On timeout or cancellation the whole
    // process tree is killed (dotnet test leaves vstest and testhost children); a timeout
    // returns TimedOut, a cancellation then throws.
    public static async Task<ProcessOutcome> RunAsync(
        string command,
        string workingDir,
        TimeSpan? timeout,
        CancellationToken ct)
    {
        if (timeout is { } limit && limit <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "A bounded run needs a positive timeout.");
        }

        var psi = CreateStartInfo(command, workingDir);

        using var process = new Process { StartInfo = psi };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stderr.AppendLine(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (timeout is not { } bound)
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return new ProcessOutcome(process.ExitCode, stdout.ToString(), stderr.ToString());
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(bound);
        try
        {
            await process.WaitForExitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested)
        {
            await KillTreeAsync(process).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new ProcessOutcome(-1, stdout.ToString(), stderr.ToString(), TimedOut: true);
        }

        return new ProcessOutcome(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task KillTreeAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }

        using var reap = new CancellationTokenSource(KillReapTimeout);
        try
        {
            await process.WaitForExitAsync(reap.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The kill was sent; do not hang the caller on a process that will not report exit.
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string command, string workingDir)
    {
        var (program, arguments) = SplitCommand(command);

        var psi = new ProcessStartInfo
        {
            FileName = program,
            Arguments = arguments,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        // The child runs the repo's build and tests: never hand it the host's secrets.
        ChildEnvironment.Scrub(psi.Environment);
        return psi;
    }

    private static (string Program, string Arguments) SplitCommand(string command)
    {
        var trimmed = command.Trim();
        var firstSpace = trimmed.IndexOf(' ', StringComparison.Ordinal);
        return firstSpace < 0
            ? (trimmed, string.Empty)
            : (trimmed[..firstSpace], trimmed[(firstSpace + 1)..]);
    }
}
