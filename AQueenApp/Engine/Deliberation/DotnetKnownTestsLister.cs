using System.Diagnostics.CodeAnalysis;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 4: runs "<test command> --list-tests" in the working dir with the criterion-run
// bound of AB#843 (ContractBudget:CriterionRunTimeoutMinutes, optionally capped lower; no shell,
// host secrets scrubbed, the whole process tree in a kill-on-close job: IProcessLauncher, AB#845).
// A non-zero exit or a timeout is Unavailable. AB#766: a listing that exited 0 and named no
// test is listed with an empty set (a repo with no tests yet) only on positive evidence: the
// list header with no entry under it, or no test project in the working dir (the discovery
// the editable glob uses). Anything else is an output the host cannot read: Unavailable.
public sealed class DotnetKnownTestsLister(IOptions<ContractBudgetOptions> budgets, ILogger<DotnetKnownTestsLister> logger, IProcessLauncher launcher = null) : IKnownTestsLister
{
    private const string ListedHeader = "The following Tests are available:";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A listing that cannot run only makes a --filter undecidable; it must not fail the run.")]
    public async Task<KnownTestsListing> ListAsync(string testCommand, string workingDir, TimeSpan? cap, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(testCommand) || string.IsNullOrWhiteSpace(workingDir))
        {
            return KnownTestsListing.Unavailable("no test command or working dir");
        }

        var timeout = (budgets?.Value ?? new ContractBudgetOptions()).CriterionRunTimeout;
        if (cap is { } limit && limit > TimeSpan.Zero && limit < timeout)
        {
            timeout = limit;
        }

        try
        {
            var outcome = await (launcher ?? ProcessLauncher.Shared)
                .RunAsync(ProcessLaunch.ForCommand($"{testCommand.Trim()} --list-tests", workingDir, timeout), ct)
                .ConfigureAwait(false);
            if (outcome.TimedOut)
            {
                return Unavailable($"listing timed out after {timeout}");
            }
            if (outcome.ExitCode != 0)
            {
                return Unavailable($"listing exited {outcome.ExitCode}");
            }

            var tests = Parse(outcome.Stdout);
            if (tests.Count > 0)
            {
                return new KnownTestsListing(true, tests, null);
            }

            // Callers that need tests check the count (the TestSuiteBaseline fallbacks).
            if (HasHeader(outcome.Stdout))
            {
                logger.LogInformation("Listing the tests in {WorkingDir} named no test.", workingDir);
                return new KnownTestsListing(true, [], null);
            }
            return Planner.CountTestProjects(workingDir) switch
            {
                0 => new KnownTestsListing(true, [], null),
                null => Unavailable("the listing printed no test list and the project files could not be read"),
                var count => Unavailable($"the listing printed no test list, yet the working dir has {count} test project(s)"),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Listing the tests in {WorkingDir} failed; --filter criteria cannot be checked.", workingDir);
            return KnownTestsListing.Unavailable(ex.GetType().Name);
        }

        KnownTestsListing Unavailable(string reason)
        {
            logger.LogWarning("Listing the tests in {WorkingDir} gave no test names ({Reason}); --filter criteria cannot be checked.", workingDir, reason);
            return KnownTestsListing.Unavailable(reason);
        }
    }

    private static bool HasHeader(string output)
        => !string.IsNullOrEmpty(output)
            && output.Split('\n').Any(line => line.Trim().Equals(ListedHeader, StringComparison.Ordinal));

    // Each test project prints the header, then one indented test name per line, until the next
    // unindented line.
    internal static IReadOnlyList<string> Parse(string output)
    {
        var tests = new List<string>();
        if (string.IsNullOrEmpty(output))
        {
            return tests;
        }

        var inList = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Trim().Equals(ListedHeader, StringComparison.Ordinal))
            {
                inList = true;
                continue;
            }
            if (!inList)
            {
                continue;
            }
            var name = line.Trim();
            if (name.Length == 0)
            {
                continue;
            }
            if (!char.IsWhiteSpace(line[0]))
            {
                inList = false;
                continue;
            }

            tests.Add(name);
        }

        return tests;
    }
}
