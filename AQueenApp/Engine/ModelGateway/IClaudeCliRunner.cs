namespace AQueen.App.Engine.ModelGateway;

// Thin seam over the local claude.exe process so ClaudeCliModelGateway stays
// unit-testable without shelling the real CLI. Returns the raw stdout envelope
// (claude --output-format json), which the gateway parses.
//
// The prompt is split into two channels: systemPrompt (persona + tool catalogue
// + output contract → --system-prompt-file) and userPrompt (conversation → stdin).
// The split is load-bearing: the gateway framing in a USER message trips Claude
// Code's prompt-injection refusal; as a system prompt it is honoured. See ADR-0013.
public interface IClaudeCliRunner
{
    Task<string> RunAsync(string systemPrompt, string userPrompt, CancellationToken ct);
}
