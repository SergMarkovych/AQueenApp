namespace AQueen.App.Engine.ModelGateway;

// Thin seam over launching claude.exe so ClaudeCliDelegate stays unit-testable
// without shelling the real CLI. Distinct from IClaudeCliRunner: that seam is fixed
// to the gateway's single-call flags and returns only stdout, whereas the delegate
// needs a caller-supplied arg list, a WorkingDirectory (the sandbox — the primary
// containment), and stdin prompt piping. A fake can assert on the captured request
// (args, working dir) and return a canned envelope.
public interface IClaudeCliProcess
{
    Task<ClaudeCliProcessResult> RunAsync(ClaudeCliProcessRequest request, CancellationToken ct);
}

// ExePath + the full ordered ArgumentList + the prompt to pipe on stdin + the cwd the
// process runs in. WorkingDirectory is load-bearing for containment: with no --add-dir,
// claude's file tools are scoped to this directory.
public sealed record ClaudeCliProcessRequest(
    string ExePath,
    IReadOnlyList<string> Arguments,
    string StdinPrompt,
    string WorkingDirectory,
    int TimeoutSeconds,
    IReadOnlyDictionary<string, string?> Environment);

public sealed record ClaudeCliProcessResult(
    int ExitCode,
    string Stdout,
    string Stderr);
