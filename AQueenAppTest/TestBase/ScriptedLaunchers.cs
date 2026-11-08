using System.Text.RegularExpressions;
using AQueen.App.Engine.Runtime;

namespace AQueen.Tests.TestBase
{
    // AB#766: a launcher that never starts a process. Each launch is recorded as
    // "<FileName> <Arguments>" and answered by the script, so a test can count the test runs.
    // A Suite script answers "--list-tests" with its test names and a TRX run (the host's logger
    // arguments) by writing a TRX of its results where the arguments point.
    internal sealed class ScriptedLauncher(Func<ProcessLaunch, ProcessOutcome> answer) : IProcessLauncher
    {
        private static readonly Regex TrxPrefix = new("LogFilePrefix=(?<value>[0-9a-f]+)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
        private static readonly Regex ResultsDirectory = new("--results-directory \"(?<value>[^\"]+)\"", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

        private readonly List<string> _commands = [];

        public IReadOnlyList<string> Commands
        {
            get { lock (_commands) { return [.. _commands]; } }
        }

        // Runs of the test suite: dotnet test launches that are not a listing.
        public int SuiteRuns => Commands.Count(c => c.StartsWith("dotnet test", StringComparison.Ordinal) && !c.Contains("--list-tests", StringComparison.Ordinal));

        public int Listings => Commands.Count(c => c.Contains("--list-tests", StringComparison.Ordinal));

        public static ScriptedLauncher Exits(int exitCode, string stdout = "")
            => new(_ => new ProcessOutcome(exitCode, stdout, string.Empty));

        public static ScriptedLauncher TimesOut()
            => new(_ => new ProcessOutcome(-1, "partial output", string.Empty, TimedOut: true));

        public static ScriptedLauncher Throws(Exception ex)
            => new(_ => throw ex);

        // A suite whose run exits exitCode, printing stdout, with these TRX results (name, outcome).
        public static ScriptedLauncher Suite(int exitCode, string stdout, params (string Name, string Outcome)[] results)
            => Suite(() => (exitCode, stdout, "Completed", results));

        // The suite is read at each launch, so a test can change it between captures.
        // listingHeader false: the listing prints its test names with no list header (an output
        // format the host cannot read).
        public static ScriptedLauncher Suite(Func<(int ExitCode, string Stdout, string Summary, (string Name, string Outcome)[] Results)> suite, bool listingHeader = true)
            => Suite(_ => suite(), listingHeader);

        // The suite is read per launch, so a test can answer a filtered run differently.
        public static ScriptedLauncher Suite(Func<ProcessLaunch, (int ExitCode, string Stdout, string Summary, (string Name, string Outcome)[] Results)> suite, bool listingHeader = true)
            => new(launch =>
            {
                var (exitCode, stdout, summary, results) = suite(launch);
                var arguments = launch.Arguments ?? string.Empty;
                if (arguments.Contains("--list-tests", StringComparison.Ordinal))
                {
                    var names = string.Concat(results.Select(r => "    " + r.Name + "\n"));
                    return new ProcessOutcome(0, (listingHeader ? "The following Tests are available:\n" : string.Empty) + names, string.Empty);
                }

                var prefix = TrxPrefix.Match(arguments);
                var directory = ResultsDirectory.Match(arguments);
                if (prefix.Success && directory.Success)
                {
                    File.WriteAllText(Path.Combine(directory.Groups["value"].Value, prefix.Groups["value"].Value + "_net10.0_1.trx"), Trx(summary, results));
                    stdout += $"\nResults File: {directory.Groups["value"].Value}\\{prefix.Groups["value"].Value}_net10.0_1.trx";
                }
                return new ProcessOutcome(exitCode, stdout, string.Empty);
            });

        public static string Trx(string summaryOutcome, params (string Name, string Outcome)[] results)
            => "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>"
                + string.Concat(results.Select((r, i) => $"<UnitTestResult testId=\"t{i}\" testName=\"{r.Name}\" outcome=\"{r.Outcome}\" />"))
                + "</Results>"
                + $"<ResultSummary outcome=\"{summaryOutcome}\" />"
                + "</TestRun>";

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
