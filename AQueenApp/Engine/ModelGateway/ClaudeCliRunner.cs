using System.Diagnostics;
using System.Text;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// Real IClaudeCliRunner. Shells claude.exe with subscription auth (no API key):
//
//   claude -p "<prompt>" --output-format json --allowedTools "" [--model <m>]
//
// --allowedTools "" disables the agent loop so the call returns in a single turn
// (num_turns:1). Empty stdin is redirected in to avoid the CLI's ~3s "wait for
// piped input" delay. Stdout carries the result envelope; stderr is folded into
// the failure message so a non-zero exit is diagnosable.
public sealed class ClaudeCliRunner : IClaudeCliRunner
{
    private readonly ClaudeCliSettings _settings;

    public ClaudeCliRunner(IOptions<ClaudeCliSettings> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings.Value;
    }

    public async Task<string> RunAsync(string prompt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = _settings.ExePath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(prompt);
        psi.ArgumentList.Add("--output-format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("--allowedTools");
        psi.ArgumentList.Add(string.Empty);
        if (!string.IsNullOrWhiteSpace(_settings.Model))
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(_settings.Model);
        }

        using var process = new Process { StartInfo = psi };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to start claude CLI at '{_settings.ExePath}'. Ensure claude.exe is installed and on PATH.", ex);
        }

        // Close stdin immediately (empty input) so the CLI doesn't wait on it.
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_settings.TimeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException(
                $"claude CLI did not complete within {_settings.TimeoutSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var message = new StringBuilder()
                .Append("claude CLI exited with code ").Append(process.ExitCode).Append('.');
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                message.Append(' ').Append(stderr.Trim());
            }
            throw new InvalidOperationException(message.ToString());
        }

        return stdout;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }
}
