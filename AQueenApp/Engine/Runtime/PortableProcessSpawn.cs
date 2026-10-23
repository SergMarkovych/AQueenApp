using System.Diagnostics;

namespace AQueen.App.Engine.Runtime;

// AB#845 / ADR-0024 D2, the non-Windows path: the command runs under `setsid --wait`, which
// makes it the leader of a new session and process group before the program runs, so the
// containment can signal the whole group. A host without setsid fails the launch (Win32Exception)
// rather than run the command uncontained.
internal static class PortableProcessSpawn
{
    public static LaunchedProcess Start(ProcessLaunch launch, IReadOnlyDictionary<string, string> environment, IProcessContainer container)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(container);

        var psi = new ProcessStartInfo
        {
            FileName = "setsid",
            WorkingDirectory = launch.WorkingDirectory ?? string.Empty,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = launch.OutputEncoding,
            StandardErrorEncoding = launch.OutputEncoding,
        };
        if (!string.IsNullOrEmpty(launch.Arguments))
        {
            psi.Arguments = $"--wait \"{launch.FileName.Trim().Trim('"')}\" {launch.Arguments}";
        }
        else
        {
            psi.ArgumentList.Add("--wait");
            psi.ArgumentList.Add(launch.FileName.Trim());
            foreach (var argument in launch.ArgumentList ?? [])
            {
                psi.ArgumentList.Add(argument ?? string.Empty);
            }
        }

        psi.Environment.Clear();
        foreach (var (name, value) in environment)
        {
            psi.Environment[name] = value;
        }

        var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            container.Add(process.SafeHandle, process.Id);
        }
        catch
        {
            TryKill(process);
            process.Dispose();
            throw;
        }

        return new PortableLaunchedProcess(process);
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (InvalidOperationException)
        {
            // Not started, or already exited.
        }
    }

    private sealed class PortableLaunchedProcess(Process process) : LaunchedProcess
    {
        public override TextReader StandardOutput => process.StandardOutput;

        public override TextReader StandardError => process.StandardError;

        public override int ExitCode => process.ExitCode;

        public override async Task WriteStandardInputAsync(string text)
        {
            var stdin = process.StandardInput;
            try
            {
                if (!string.IsNullOrEmpty(text))
                {
                    await stdin.WriteAsync(text.AsMemory()).ConfigureAwait(false);
                    await stdin.FlushAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                stdin.Close();
            }
        }

        // Only the process exit: the launcher reads the pipes itself, so Process does not
        // wait for them to close here.
        public override Task WaitForExitAsync(CancellationToken ct) => process.WaitForExitAsync(ct);

        public override void Kill() => TryKill(process);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                process.Dispose();
            }
        }
    }
}
