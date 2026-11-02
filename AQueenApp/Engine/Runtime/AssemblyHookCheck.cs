using System.Globalization;
using AQueen.App.Engine.Deliberation;

namespace AQueen.App.Engine.Runtime;

// AB#891: see IAssemblyHookCheck. The run-start build is the only build it makes; every later read
// is of a copy the canary or the old-suite run already built.
public sealed class AssemblyHookCheck : IAssemblyHookCheck
{
    private const string CopyPrefix = "aqueen-hooks-start-";

    private readonly IProcessLauncher _launcher;

    public AssemblyHookCheck(IProcessLauncher launcher)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
    }

    public async Task<AssemblyHookFacts> CaptureRunStartAsync(string testCommand, string workingDir, string testRoots, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(testRoots);
        if (TriviallyTrueCriteria.SetsHostOwnedOption(testCommand))
        {
            return AssemblyHookFacts.Unavailable("the test command sets its own logger, results directory or settings");
        }

        using var copy = HostTreeCopy.Create(workingDir, CopyPrefix, null, out var failure);
        if (copy is null)
        {
            return AssemblyHookFacts.Unavailable("the code could not be copied: " + failure);
        }

        var build = AssertionCanary.WithoutBuildSwitches(TriviallyTrueCriteria.WithoutFilter(testCommand)).Trim() + " --list-tests";
        var outcome = await _launcher.RunAsync(ProcessLaunch.ForCommand(build, copy.Tree, timeout), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            return AssemblyHookFacts.Unavailable($"the code did not build within {timeout}");
        }
        if (outcome.ExitCode != 0)
        {
            return AssemblyHookFacts.Unavailable($"the code did not build (exit {outcome.ExitCode.ToString(CultureInfo.InvariantCulture)})");
        }

        return Read(copy.Tree, testRoots, null);
    }

    public AssemblyHookFacts Read(string tree, string testRoots, string ignoredDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tree);
        ArgumentException.ThrowIfNullOrWhiteSpace(testRoots);
        using var reader = new AssemblyHookReader(tree, testRoots, ignoredDir, AssertionCanary.StrictTypeNames);
        return reader.Read();
    }
}
