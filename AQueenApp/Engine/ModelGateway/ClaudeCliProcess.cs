using System.ComponentModel;
using AQueen.App.Engine.Runtime;

namespace AQueen.App.Engine.ModelGateway;

// Real IClaudeCliProcess. Launches claude.exe with a caller-supplied arg list and
// WorkingDirectory, pipes the prompt on stdin, and returns the raw exit code + both
// output channels for the caller to classify. The process runs through the launcher
// (AB#845, ADR-0024 owner decision 5): it keeps the host identity, but its whole tree,
// every Bash command the delegated agent runs, is in a kill-on-close job that is killed
// when the CLI exits, times out, is cancelled, or the host stops.
public sealed class ClaudeCliProcess(IProcessLauncher launcher = null) : IClaudeCliProcess
{
    private readonly IProcessLauncher _launcher = launcher ?? ProcessLauncher.Shared;

    public async Task<ClaudeCliProcessResult> RunAsync(ClaudeCliProcessRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        // The delegate runs claude with --dangerously-skip-permissions (full Bash + web
        // tools), so the child must NOT inherit the host service's credentials — a
        // prompt-injected agent could otherwise read and exfiltrate them. Strip
        // credential-shaped env vars before launch (AB#571, escalation security review).
        var launch = new ProcessLaunch
        {
            FileName = request.ExePath,
            ArgumentList = request.Arguments,
            WorkingDirectory = request.WorkingDirectory,
            StandardInput = request.StdinPrompt,
            Timeout = TimeSpan.FromSeconds(request.TimeoutSeconds),
            Environment = request.Environment,
            WithholdVariable = IsSensitive,
        };

        ProcessOutcome outcome;
        try
        {
            outcome = await _launcher.RunAsync(launch, ct).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to start claude CLI at '{request.ExePath}'. Ensure claude.exe is installed and on PATH.", ex);
        }

        if (outcome.TimedOut)
        {
            throw new TimeoutException(
                $"claude CLI delegate did not complete within {request.TimeoutSeconds}s.");
        }

        return new ClaudeCliProcessResult(outcome.ExitCode, outcome.Stdout, outcome.Stderr);
    }

    // Env var NAMES containing any of these (case-insensitive) are stripped from the
    // child process. claude's own auth lives in its config dir (not env), so removing
    // credential-shaped vars does not break the CLI but denies a --dangerously-skip-
    // permissions agent the host's ADO PAT / Comms key / API keys.
    private static readonly string[] SensitiveEnvMarkers =
        ["TOKEN", "SECRET", "PASSWORD", "PASSWD", "CREDENTIAL", "API_KEY", "APIKEY"];

    internal static void ScrubSensitiveEnv(System.Collections.Specialized.StringDictionary env)
    {
        if (env is null) { return; }
        var remove = new List<string>();
        foreach (string key in env.Keys)
        {
            if (IsSensitive(key)) { remove.Add(key); }
        }
        foreach (var key in remove) { env.Remove(key); }
    }

    internal static bool IsSensitive(string key)
    {
        if (string.IsNullOrEmpty(key)) { return false; }
        var upper = key.ToUpperInvariant();
        // EndsWith("_PAT"), not Contains: a substring match would also strip
        // benign *_PATH vars (LD_LIBRARY_PATH etc.) a delegated tool may need.
        if (upper.EndsWith("_PAT", System.StringComparison.Ordinal)) { return true; }
        foreach (var marker in SensitiveEnvMarkers)
        {
            if (upper.Contains(marker, System.StringComparison.Ordinal)) { return true; }
        }
        // AB#818: also the host's own credentials the markers miss (the ledger HMAC
        // key, Comms / Telegram configuration). No ANTHROPIC_ rule here: the CLI
        // reads its own ANTHROPIC_* configuration.
        return ChildEnvironment.IsHostCredential(key);
    }
}
