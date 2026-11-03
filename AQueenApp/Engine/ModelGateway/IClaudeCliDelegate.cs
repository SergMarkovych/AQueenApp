using AQueen.Types.Gateway;

namespace AQueen.App.Engine.ModelGateway;

// Runs the local claude CLI as a FULL autonomous agent to perform a bounded
// delegated sub-task inside a run's sandbox directory, and reports what it did.
//
// This is the OPPOSITE of ClaudeCliModelGateway (ADR-0013), which walls the CLI at
// --max-turns 1 / --tools "" so it never acts. Here the CLI is invoked with its real
// Edit/Bash tools enabled (--dangerously-skip-permissions) so it actually performs the
// task — contained to the sandbox by running with WorkingDirectory = sandboxDir and
// passing NO --add-dir. See AB#545. Fake-able for tests via IClaudeCliProcess.
// Each run that reaches the CLI writes one ModelCallAuditRow for the call (AB#823).
public interface IClaudeCliDelegate
{
    Task<DelegateResult> RunAsync(string taskPrompt, string sandboxDir, DelegateCallContext call, CancellationToken ct);
}
