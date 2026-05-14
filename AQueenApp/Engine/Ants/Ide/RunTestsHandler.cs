using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.Ants.Ide;

// run_tests handler. The command is determined by the contract's CommandBound
// (e.g. "dotnet test") — input is ignored beyond the empty {} validated by
// the SchemaValidator. Spawns a subprocess with:
//   - WorkingDirectory = contract.environment.workingDir
//   - UseShellExecute = false (no shell expansion, no command injection)
//   - ANTHROPIC_API_KEY filtered out of the child environment (defense in depth)
public sealed class RunTestsHandler : IActionHandler
{
    public ActionKind Kind => ActionKind.RunTests;

    public async Task<HandlerResult> ExecuteAsync(
        JsonElement input,
        ExecutionContract contract,
        CancellationToken ct)
    {
        // Pull the exact command from the contract's run_tests bound.
        var descriptor = contract.AllowedActions.First(a => a.Kind == ActionKind.RunTests);
        var commandBound = descriptor.Bounded.OfType<CommandBound>().FirstOrDefault()
            ?? throw new InvalidOperationException("run_tests has no CommandBound; contract is malformed.");

        var (program, arguments) = SplitCommand(commandBound.Command);

        var psi = new ProcessStartInfo
        {
            FileName               = program,
            Arguments              = arguments,
            WorkingDirectory       = contract.Environment.WorkingDir,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        };

        // Defense in depth: never leak the Anthropic key to the test subprocess.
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

        var output = new JsonObject
        {
            ["command"]  = commandBound.Command,
            ["exitCode"] = process.ExitCode,
            ["stdout"]   = stdout.ToString(),
            ["stderr"]   = stderr.ToString(),
        };

        return new HandlerResult(
            Ok: true,   // The handler ran. Pass/fail of the *tests* is in exitCode.
            Output: JsonSerializer.SerializeToElement(output),
            Error: null);
    }

    private static (string Program, string Arguments) SplitCommand(string command)
    {
        var trimmed = command.Trim();
        var firstSpace = trimmed.IndexOf(' ', StringComparison.Ordinal);
        if (firstSpace < 0)
        {
            return (trimmed, string.Empty);
        }
        return (trimmed[..firstSpace], trimmed[(firstSpace + 1)..]);
    }
}
