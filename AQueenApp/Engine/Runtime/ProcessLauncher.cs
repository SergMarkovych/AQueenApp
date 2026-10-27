using System.ComponentModel;
using System.Text;

namespace AQueen.App.Engine.Runtime;

// AB#845 / ADR-0024 D1 + D2: the single launcher. Per command:
//   1. the environment is built from the host's, minus the withheld variables (AB#818),
//      with the build servers off (BuildServerOverrides) and the launch's overrides set;
//   2. a fresh container is created and the process is added to it before it runs (on
//      Windows it is created suspended, assigned to the job, then resumed);
//   3. stdout / stderr are read as they arrive and stdin is written alongside, so no pipe
//      can fill and stall the child;
//   4. on EVERY exit path (exit, timeout, cancellation, host stop) the container is
//      terminated, so the whole tree dies, not just the direct child. Only then are the
//      pipes drained, so a grandchild that held them cannot hang the host; a pipe still
//      open after the reap timeout is abandoned with what it had delivered.
//
// Singleton: stateless beyond the containment it is handed.
internal sealed class ProcessLauncher : IProcessLauncher
{
    internal static readonly TimeSpan DefaultReapTimeout = TimeSpan.FromSeconds(10);

    // MSBuild node reuse, the MSBuild server and the shared compiler server would serve a
    // later build from a process started outside that build's job, and repo code (tasks,
    // analyzers, generators) runs inside them; each command's job kills them anyway.
    internal static readonly IReadOnlyDictionary<string, string> BuildServerOverrides = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
        ["MSBUILDUSESERVER"] = "0",
        ["UseSharedCompilation"] = "false",
    };

    private static readonly Lazy<ProcessLauncher> SharedLauncher = new(() => new ProcessLauncher(ProcessContainment.ForCurrentPlatform()));

    private readonly IProcessContainment _containment;
    private readonly TimeSpan _reapTimeout;

    public ProcessLauncher(IProcessContainment containment)
        : this(containment, DefaultReapTimeout)
    {
    }

    internal ProcessLauncher(IProcessContainment containment, TimeSpan reapTimeout)
    {
        ArgumentNullException.ThrowIfNull(containment);
        _containment = containment;
        _reapTimeout = reapTimeout > TimeSpan.Zero ? reapTimeout : DefaultReapTimeout;
    }

    // For call sites built without DI (tests, parameterless constructors). Contained like
    // the registered launcher; only host-shutdown revocation is not wired to it.
    public static IProcessLauncher Shared => SharedLauncher.Value;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2025:Ensure tasks using 'IDisposable' instances complete before the instances are disposed",
        Justification = "By design: a pipe still open after the tree was killed and the reap timeout passed is abandoned; its reader ends with an ObjectDisposedException it swallows.")]
    public async Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        Validate(launch);
        ct.ThrowIfCancellationRequested();

        var environment = BuildEnvironment(launch);
        using var container = _containment.Create();
        using var process = OperatingSystem.IsWindows()
            ? WindowsProcessSpawn.Start(launch, environment, container)
            : PortableProcessSpawn.Start(launch, environment, container);

        var stdout = PipeText.Collect(process.StandardOutput);
        var stderr = PipeText.Collect(process.StandardError);
        var stdin = WriteStandardInputAsync(process, launch.StandardInput);

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(launch.Timeout);
        var timedOut = false;
        var cancelled = false;
        try
        {
            await process.WaitForExitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested)
        {
            cancelled = ct.IsCancellationRequested;
            timedOut = !cancelled;
        }

        container.Terminate();
        process.Kill();
        await ReapAsync(process.WaitForExitAsync(CancellationToken.None)).ConfigureAwait(false);
        await ReapAsync(Task.WhenAll(stdout.Completion, stderr.Completion, stdin)).ConfigureAwait(false);

        if (cancelled)
        {
            throw new OperationCanceledException(ct);
        }

        if (container.IsRevoked)
        {
            throw new OperationCanceledException("The host stopped while the command ran; its process tree was killed.");
        }

        return timedOut
            ? new ProcessOutcome(-1, stdout.Text, stderr.Text, TimedOut: true)
            : new ProcessOutcome(process.ExitCode, stdout.Text, stderr.Text);
    }

    // The launch's environment (the host's when it names none) minus the withheld
    // variables, then the build-server switches and the launch's own overrides.
    internal static Dictionary<string, string> BuildEnvironment(ProcessLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = new Dictionary<string, string>(comparer);
        if (launch.Environment is { } source)
        {
            foreach (var (name, value) in source)
            {
                if (value is not null)
                {
                    environment[name] = value;
                }
            }
        }
        else
        {
            foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string name && entry.Value is string value)
                {
                    environment[name] = value;
                }
            }
        }

        var withhold = launch.WithholdVariable ?? (name => !ChildEnvironment.IsInherited(name));
        foreach (var name in environment.Keys.Where(withhold).ToList())
        {
            environment.Remove(name);
        }

        foreach (var (name, value) in BuildServerOverrides)
        {
            environment[name] = value;
        }

        foreach (var (name, value) in launch.EnvironmentOverrides ?? new Dictionary<string, string>())
        {
            environment[name] = value;
        }

        return environment;
    }

    private static void Validate(ProcessLaunch launch)
    {
        if (string.IsNullOrWhiteSpace(launch.FileName))
        {
            throw new ArgumentException("A launch needs a program.", nameof(launch));
        }

        if (launch.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(launch), launch.Timeout, "A launch needs a positive timeout.");
        }

        if (!string.IsNullOrEmpty(launch.Arguments) && launch.ArgumentList is { Count: > 0 })
        {
            throw new ArgumentException("A launch passes either Arguments or ArgumentList, not both.", nameof(launch));
        }
    }

    // A child that exits without reading stdin breaks the pipe; its exit code and output are
    // the diagnosis, not the failed write.
    private static async Task WriteStandardInputAsync(LaunchedProcess process, string text)
    {
        try
        {
            await process.WriteStandardInputAsync(text).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ReapAsync(Task task)
    {
        try
        {
            await task.WaitAsync(_reapTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The tree was killed; do not hang the caller on a process or pipe that will not finish.
        }
    }

    // Reads a pipe to its end in chunks, so the text delivered so far is available even if
    // the reader is abandoned.
    private sealed class PipeText
    {
        private readonly StringBuilder _text = new();
        private readonly Lock _gate = new();

        private PipeText()
        {
        }

        public Task Completion { get; private set; } = Task.CompletedTask;

        public string Text
        {
            get
            {
                lock (_gate)
                {
                    return _text.ToString();
                }
            }
        }

        public static PipeText Collect(TextReader reader)
        {
            var pipe = new PipeText();
            pipe.Completion = Task.Run(() => pipe.ReadAsync(reader));
            return pipe;
        }

        private async Task ReadAsync(TextReader reader)
        {
            var buffer = new char[4096];
            try
            {
                int read;
                while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
                {
                    lock (_gate)
                    {
                        _text.Append(buffer, 0, read);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or Win32Exception)
            {
                // The pipe was torn down with the tree; keep what arrived.
            }
        }
    }
}

// One started child: its pipes, its exit, and a last-resort kill of the direct child
// through the host's own handle (a pid the host holds a handle to cannot be reused).
internal abstract class LaunchedProcess : IDisposable
{
    public abstract TextReader StandardOutput { get; }

    public abstract TextReader StandardError { get; }

    public abstract int ExitCode { get; }

    public abstract Task WriteStandardInputAsync(string text);

    public abstract Task WaitForExitAsync(CancellationToken ct);

    public abstract void Kill();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}
