namespace AQueen.App.Engine.ModelGateway;

// Thin seam over the local claude.exe process so ClaudeCliModelGateway stays
// unit-testable without shelling the real CLI. Returns the raw stdout envelope
// (claude --output-format json), which the gateway parses.
public interface IClaudeCliRunner
{
    Task<string> RunAsync(string prompt, CancellationToken ct);
}
