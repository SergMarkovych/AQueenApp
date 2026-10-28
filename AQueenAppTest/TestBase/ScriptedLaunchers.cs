using AQueen.App.Engine.Runtime;

namespace AQueen.Tests.TestBase
{
    // AB#766: a launcher that never starts a process. Each launch is recorded as
    // "<FileName> <Arguments>" and answered by the script, so a test can count the test runs.
    internal sealed class ScriptedLauncher(Func<ProcessLaunch, ProcessOutcome> answer) : IProcessLauncher
    {
        private readonly List<string> _commands = [];

        public IReadOnlyList<string> Commands
        {
            get { lock (_commands) { return [.. _commands]; } }
        }

        public static ScriptedLauncher Exits(int exitCode, string stdout = "")
            => new(_ => new ProcessOutcome(exitCode, stdout, string.Empty));

        public static ScriptedLauncher TimesOut()
            => new(_ => new ProcessOutcome(-1, "partial output", string.Empty, TimedOut: true));

        public static ScriptedLauncher Throws(Exception ex)
            => new(_ => throw ex);

        public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(launch);
            lock (_commands)
            {
                _commands.Add(string.IsNullOrEmpty(launch.Arguments) ? launch.FileName : launch.FileName + " " + launch.Arguments);
            }
            return Task.FromResult(answer(launch));
        }
    }
}
