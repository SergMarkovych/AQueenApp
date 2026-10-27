using System.Collections;
using System.ComponentModel;
using System.IO;
using System.Text;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// Real IClaudeCliRunner. Shells claude.exe with subscription auth (no API key):
//
//   <user prompt on stdin> | claude -p --system-prompt-file <sys> --output-format json --tools "" --max-turns 1 [--model <m>]
//
// TWO channels, deliberately split (see ADR-0013):
//   - system prompt (persona + tool catalogue + the "emit ONLY JSON" contract)
//     goes via --system-prompt-file. Claude Code reads a USER message that
//     reassigns its identity ("you are a model gateway, respond with ONLY JSON")
//     as a prompt-injection attempt and REFUSES; the identical content as a
//     SYSTEM prompt is legitimate config it honours. The file form is required
//     because a ~39k system prompt exceeds the argv length cap (--system-prompt
//     as an argument would re-hit "Argument list too long").
//   - the user/conversation prompt is piped on STDIN (same arg-size reason).
// --tools "" disables the built-in tool surface and --max-turns 1 hard-caps the
// agent loop, so the call returns in a single turn (num_turns:1) instead of
// running multi-turn tool use. (--allowedTools is the auto-APPROVE list, NOT a
// restriction.) Stdout carries the result envelope; stderr is folded into the
// failure message so a non-zero exit is diagnosable.
// ISOLATION (AB#833, ClaudeCliIsolation, shared with ClaudeCliDelegate): the prompt
// carries repo content, so the owner's user-level Claude configuration must not reach
// the child. --strict-mcp-config with an empty --mcp-config loads no MCP server
// (~/.claude.json, plugins, project); --setting-sources "" skips user / project / local
// settings (hooks, permissions, plugins); --no-session-persistence writes no transcript.
// Auth lives in the CLI's credentials store, so it is unaffected. The child runs in one
// stable, empty, AQueen-owned temp WorkingDirectory (never the host cwd; stable so the
// CLI does not record a new project per call) with an environment without host secrets;
// ANTHROPIC_* / CLAUDE_* stay.
// The CLI runs through the process launcher (AB#845): its tree is in a kill-on-close job.
public sealed class ClaudeCliRunner : IClaudeCliRunner
{
    private readonly ClaudeCliSettings _settings;
    private readonly IProcessLauncher _launcher;

    internal static string WorkingDirectory { get; } = Path.Combine(Path.GetTempPath(), "aqueen-claudecli-cwd");

    public ClaudeCliRunner(IOptions<ClaudeCliSettings> settings, IProcessLauncher launcher = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings.Value;
        _launcher = launcher ?? ProcessLauncher.Shared;
    }

    public async Task<string> RunAsync(string systemPrompt, string userPrompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(userPrompt);
        ct.ThrowIfCancellationRequested();

        string? sysFile = null;
        ProcessOutcome outcome;
        try
        {
            if (!string.IsNullOrEmpty(systemPrompt))
            {
                // Written to a temp file (not --system-prompt) so a ~39k system prompt
                // doesn't re-hit the argv length cap. UTF-8 no BOM (File default).
                sysFile = Path.Combine(Path.GetTempPath(), $"aqueen-claudecli-sys-{Guid.NewGuid():N}.txt");
                await File.WriteAllTextAsync(sysFile, systemPrompt, ct).ConfigureAwait(false);
            }

            Directory.CreateDirectory(WorkingDirectory);

            // The prompt goes on STDIN, not as a CLI argument. A real gateway prompt is
            // ~39k chars; passing it as an argv entry fails with "Argument list too long"
            // (the OS arg-length cap) and the CLI exits non-zero. `claude -p` with no
            // positional prompt reads the prompt from stdin; the launcher writes it while
            // it reads the output (no full-pipe deadlock), then closes stdin. A broken-pipe
            // write (CLI errored before reading) is swallowed — the exit code + stderr
            // below are the real diagnosis.
            var launch = BuildLaunch(sysFile, WorkingDirectory, Environment.GetEnvironmentVariables()) with { StandardInput = userPrompt };
            outcome = await _launcher.RunAsync(launch, ct).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to start claude CLI at '{_settings.ExePath}'. Ensure claude.exe is installed and on PATH.", ex);
        }
        finally
        {
            TryDeleteFile(sysFile);
        }

        if (outcome.TimedOut)
        {
            throw new TimeoutException(
                $"claude CLI did not complete within {_settings.TimeoutSeconds}s.");
        }

        var stdout = outcome.Stdout;
        var stderr = outcome.Stderr;

        if (outcome.ExitCode != 0)
        {
            // A weekly / 5-hour subscription cap or an expired session is a HARD
            // cap — retry-backoff won't clear it, so surface a distinct, clearly
            // named exception instead of a generic "exited code 1". RetryPolicy
            // treats ClaudeCliSubscriptionException as non-transient (only
            // TimeoutException retries), so the diagnostic isn't buried under
            // three pointless retries.
            // The 429 / session-limit / auth message can arrive on EITHER channel:
            // raw startup failures on stderr, but a usage/session cap surfaces in the
            // STDOUT envelope ("api_error_status":429, "result":"You've hit your
            // session limit …", is_error:true) with stderr empty. Scan both.
            var trimmedErr = stderr?.Trim() ?? string.Empty;
            var trimmedOut = stdout?.Trim() ?? string.Empty;
            var combined = (trimmedOut + "\n" + trimmedErr).Trim();
            if (LooksLikeSubscriptionOrAuthFailure(combined))
            {
                throw new ClaudeCliSubscriptionException(
                    "claude CLI failed with a subscription-limit or auth/session issue (not a transient error — "
                    + "retrying will not clear a usage cap or expired session). CLI output: "
                    + (combined.Length > 0 ? Truncate(combined, 500) : "<none>"));
            }

            // error_max_turns: the model emitted a tool_use block and was cut off at
            // --max-turns 1. claude -p is fundamentally an agent and intermittently
            // tries to ACT (worst at the edit step) instead of just naming the action.
            // No tool ran (--tools "") and nothing mutated, so this is SAFE to RETRY —
            // the model is non-deterministic and usually returns a clean text action on
            // a fresh attempt. Thrown as a transient exception (see RetryPolicy).
            if (trimmedOut.Contains("error_max_turns", StringComparison.Ordinal))
            {
                throw new ClaudeCliMaxTurnsException(
                    "claude CLI returned error_max_turns (model attempted tool_use under --max-turns 1; "
                    + "no action taken — retryable). stdout: " + Truncate(trimmedOut, 400));
            }

            var message = new StringBuilder()
                .Append("claude CLI exited with code ").Append(outcome.ExitCode).Append('.');
            if (trimmedErr.Length > 0)
            {
                message.Append(' ').Append(trimmedErr);
            }
            else if (trimmedOut.Length > 0)
            {
                message.Append(" stdout: ").Append(Truncate(trimmedOut, 500));
            }
            throw new InvalidOperationException(message.ToString());
        }

        return stdout;
    }

    // The environment is the scrubbed source only (ClaudeCliIsolation), never the host's.
    internal ProcessLaunch BuildLaunch(string? systemPromptFile, string workingDirectory, IDictionary sourceEnvironment)
    {
        List<string> arguments = ["-p", "--output-format", "json", "--tools", string.Empty, "--max-turns", "1", .. ClaudeCliIsolation.Arguments];
        if (systemPromptFile is not null)
        {
            arguments.Add("--system-prompt-file");
            arguments.Add(systemPromptFile);
        }
        if (!string.IsNullOrWhiteSpace(_settings.Model))
        {
            arguments.Add("--model");
            arguments.Add(_settings.Model);
        }

        return new ProcessLaunch
        {
            FileName = _settings.ExePath,
            ArgumentList = arguments,
            WorkingDirectory = workingDirectory,
            Timeout = TimeSpan.FromSeconds(_settings.TimeoutSeconds),
            Environment = ClaudeCliIsolation.BuildEnvironment(sourceEnvironment),
            WithholdVariable = ChildEnvironment.IsSecretForClaudeCli,
        };
    }

    // Heuristic over the CLI's stderr for the two hard-cap classes that a retry
    // can never clear: subscription usage limits and auth/session expiry. Matched
    // on substrings the claude CLI emits for these conditions.
    internal static bool LooksLikeSubscriptionOrAuthFailure(string stderr)
    {
        if (string.IsNullOrEmpty(stderr))
        {
            return false;
        }

        ReadOnlySpan<string> markers =
        [
            "usage limit",
            "session limit",
            "rate limit",
            "rate_limit",
            "too many requests",
            "api_error_status\":429",
            "quota",
            "weekly limit",
            "5-hour limit",
            "5 hour limit",
            "subscription",
            "not authenticated",
            "unauthenticated",
            "authentication",
            "session expired",
            "please log in",
            "please login",
            "/login",
            "invalid api key",
        ];

        foreach (var marker in markers)
        {
            if (stderr.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup; a leaked temp file is not worth failing the call.
        }
    }
}

// Distinct error class for a claude CLI failure that is a HARD cap — a weekly /
// 5-hour subscription usage limit, or an expired/missing auth session. These are
// deliberately NOT transient: backoff-retry cannot clear a usage cap, so the
// gateway lets this propagate as a clear, named diagnostic instead of burning
// the retry budget. See ADR-0013.
public sealed class ClaudeCliSubscriptionException : Exception
{
    public ClaudeCliSubscriptionException(string message) : base(message)
    {
    }

    public ClaudeCliSubscriptionException(string message, Exception inner) : base(message, inner)
    {
    }
}

// claude CLI returned error_max_turns — the model emitted a tool_use block and was
// cut off at --max-turns 1. No tool ran and nothing mutated (--tools ""), and the
// model is non-deterministic, so this IS transient: RetryPolicy.IsTransient returns
// true for it, and a retry usually yields a clean single-turn text action. See ADR-0013.
public sealed class ClaudeCliMaxTurnsException : Exception
{
    public ClaudeCliMaxTurnsException(string message) : base(message)
    {
    }

    public ClaudeCliMaxTurnsException(string message, Exception inner) : base(message, inner)
    {
    }
}
