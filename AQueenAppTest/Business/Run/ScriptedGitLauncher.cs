using AQueen.App.Engine.Runtime;

namespace AQueen.Tests.Business.Run
{
    // Ship tests: real git through the real launcher, except the first git call whose
    // arguments include `subcommand`, which `intercept` handles (it may run the real call
    // through `next`, then throw, cancel or report a timeout). Later calls pass through.
    internal sealed class ScriptedGitLauncher(
        string subcommand,
        Func<ProcessLaunch, CancellationToken, Func<Task<ProcessOutcome>>, Task<ProcessOutcome>> intercept) : IProcessLauncher
    {
        private int _fired;

        public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(launch);
            Task<ProcessOutcome> Next() => ProcessLauncher.Shared.RunAsync(launch, ct);
            if (launch.ArgumentList.Contains(subcommand) && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                return intercept(launch, ct, Next);
            }

            return Next();
        }

        // What a git process killed at its timeout looks like to HostGit.
        public static ProcessOutcome TimedOut() => new(-1, string.Empty, string.Empty, TimedOut: true);
    }

    // Stands in for the host process dying mid-request: nothing in the facade catches it.
    internal sealed class SimulatedHostDeathException : Exception
    {
        public SimulatedHostDeathException()
            : base("simulated host death")
        {
        }
    }
}
