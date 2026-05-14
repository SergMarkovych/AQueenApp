using System.Diagnostics;
using System.Text;

namespace AQueen.App.Engine.Runtime;

// Spawns a subprocess with the sandbox-safe defaults shared by the run_tests
// handler and the success-criteria verifier: no shell, no argument injection,
// ANTHROPIC_API_KEY scrubbed from the child environment.
internal static class ProcessRunner
{
    public sealed record ProcessOutcome(int ExitCode, string Stdout, string Stderr);

    public static async Task<ProcessOutcome> RunAsync(
        string command,
        string workingDir,
        CancellationToken ct)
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

        // Defense in depth: never leak the Anthropic key to the child process.
        psi.Environment.Remove("ANTHROPIC_API_KEY");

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

        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        return new ProcessOutcome(process.ExitCode, stdout.ToString(), stderr.ToString());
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
