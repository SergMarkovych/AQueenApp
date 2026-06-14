using System.Diagnostics;

namespace AQueen.App.Engine.ModelGateway;

// Real IClaudeCliProcess. Launches claude.exe with a caller-supplied arg list and
// WorkingDirectory, pipes the prompt on stdin, and returns the raw exit code + both
// output channels for the caller to classify. The process machinery mirrors
// ClaudeCliRunner: output readers started BEFORE the stdin write (deadlock avoidance),
// a linked timeout CTS, and entire-process-tree kill on timeout/cancel.
public sealed class ClaudeCliProcess : IClaudeCliProcess
{
    public async Task<ClaudeCliProcessResult> RunAsync(ClaudeCliProcessRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo
        {
            FileName = request.ExePath,
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in request.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Failed to start claude CLI at '{request.ExePath}'. Ensure claude.exe is installed and on PATH.", ex);
        }

        // Readers started before the stdin write so a full stdout pipe can't deadlock
        // against a full stdin pipe (same hazard ClaudeCliRunner guards against).
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        try
        {
            await process.StandardInput.WriteAsync(request.StdinPrompt.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException(
                $"claude CLI delegate did not complete within {request.TimeoutSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
        finally
        {
            await WhenAllSwallowing(stdoutTask, stderrTask).ConfigureAwait(false);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        return new ClaudeCliProcessResult(process.ExitCode, stdout, stderr);
    }

    private static async Task WhenAllSwallowing(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
        }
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
