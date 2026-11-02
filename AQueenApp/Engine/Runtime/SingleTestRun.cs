using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;

namespace AQueen.App.Engine.Runtime;

// AB#875 (ADR-0025 AD-3): what one test did when it ran alone. AssertionFailed: the framework
// reported an assertion failure for it. ErrorFailed: it failed with anything else (an exception,
// a crash, a timeout). NotRun: no result for it (not found, skipped, the run wrote no results).
internal enum SingleTestStatus
{
    Passed,
    AssertionFailed,
    ErrorFailed,
    NotRun,
}

// Detail: the first line of the failure message, or why it did not run; null for a pass.
internal sealed record SingleTestOutcome(SingleTestStatus Status, string Detail);

// AB#875: runs one test alone (--filter FullyQualifiedName=<id>) through the launcher with the
// host's TRX logger writing outside the tree, and reads that test's own results. A test with
// several results (a theory, data rows) is read as a whole: any non-assertion failure is an
// error, else any assertion failure is an assertion failure, else all passed is a pass.
internal static class SingleTestRun
{
    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    private const int MaxDetailLength = 300;

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    // The framework's own assertion exceptions (AD-3): xUnit Xunit.Sdk.*Exception, NUnit
    // AssertionException (and its Assert.Multiple wrapper), MSTest AssertFailedException.
    private static readonly Regex AssertionType = new(
        @"^(?:Xunit\.Sdk\.\w*Exception|NUnit\.Framework\.(?:AssertionException|MultipleAssertException)|Microsoft\.VisualStudio\.TestTools\.UnitTesting\.AssertFailedException)$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    // How xUnit and NUnit report any other exception ("System.InvalidOperationException : boom"),
    // a dotted type name or a global-namespace *Exception, then " : ".
    private static readonly Regex TypedException = new(
        @"^(?<type>[A-Za-z_][\w`]*(?:[.+][A-Za-z_][\w`]*)+|[A-Za-z_]\w*Exception)\s:\s",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(1));

    // How MSTest reports any exception but its own assertion failure ("Test method X threw
    // exception:" and the exception on the next line).
    private static readonly Regex MSTestThrew = new(
        @"^Test method \S+ threw exception:",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    // testCommand: the contract's test command; its own filter and --no-build / --no-restore are
    // dropped. noBuild: the tree was just built for this run, so the build step is skipped.
    public static async Task<SingleTestOutcome> RunAsync(
        IProcessLauncher launcher,
        string testCommand,
        string testId,
        string workingDir,
        bool noBuild,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        if (!TestMapping.IsFullName(testId))
        {
            return new SingleTestOutcome(SingleTestStatus.NotRun, "not a test's full name");
        }
        if (TriviallyTrueCriteria.SetsHostOwnedOption(testCommand))
        {
            return new SingleTestOutcome(SingleTestStatus.NotRun, "the test command sets its own logger, results directory or settings");
        }
        if (timeout <= TimeSpan.Zero)
        {
            return new SingleTestOutcome(SingleTestStatus.NotRun, "no run time left");
        }

        var resultsDir = Path.Combine(Path.GetTempPath(), "aqueen-single-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(resultsDir);
        try
        {
            var realResults = WorkingDirPolicy.RealPathOf(resultsDir);
            var realWorkingDir = WorkingDirPolicy.RealPathOf(workingDir);
            if (realResults is null || realWorkingDir is null || WorkingDirPolicy.IsSameOrUnder(realResults, realWorkingDir))
            {
                return new SingleTestOutcome(SingleTestStatus.NotRun, "the results directory is not outside the working dir");
            }

            var prefix = Guid.NewGuid().ToString("N");
            var command = AssertionCanary.CanaryCommand(testCommand, [testId])
                + (noBuild ? " --no-build" : string.Empty)
                + $" --logger \"trx;LogFilePrefix={prefix}\" --results-directory \"{resultsDir}\"";
            var outcome = await launcher.RunAsync(ProcessLaunch.ForCommand(command, workingDir, timeout), ct).ConfigureAwait(false);
            if (outcome.TimedOut)
            {
                return new SingleTestOutcome(SingleTestStatus.ErrorFailed, $"timed out after {timeout}");
            }

            return Read(Directory.GetFiles(resultsDir, prefix + "*.trx"), testId, outcome.ExitCode);
        }
        finally
        {
            try
            {
                Directory.Delete(resultsDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of a host temp dir; the outcome is already read.
            }
        }
    }

    // testId's results across the run's TRX files. exitCode is only named in a reason.
    internal static SingleTestOutcome Read(IReadOnlyCollection<string> trxPaths, string testId, int exitCode)
    {
        ArgumentNullException.ThrowIfNull(trxPaths);
        var results = new List<(string Outcome, string Message)>();
        var aborted = false;
        foreach (var path in trxPaths)
        {
            XDocument trx;
            try
            {
                using var reader = XmlReader.Create(path, ReaderSettings);
                trx = XDocument.Load(reader);
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return new SingleTestOutcome(SingleTestStatus.NotRun, "its results could not be read: " + ex.Message);
            }

            XNamespace ns = TrxNamespace;
            aborted |= trx.Root?.Element(ns + "ResultSummary")?.Attribute("outcome")?.Value is "Aborted" or "Error" or "Timeout";
            var names = trx.Descendants(ns + "UnitTest")
                .Where(t => t.Attribute("id") is not null)
                .GroupBy(t => (string)t.Attribute("id"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => QualifiedName(g.First(), ns), StringComparer.OrdinalIgnoreCase);
            foreach (var result in trx.Descendants(ns + "UnitTestResult"))
            {
                var qualified = (string)result.Attribute("testId") is { } id && names.TryGetValue(id, out var name) ? name : null;
                if (!Names(testId, qualified, (string)result.Attribute("testName")))
                {
                    continue;
                }

                var message = result.Element(ns + "Output")?.Element(ns + "ErrorInfo")?.Element(ns + "Message")?.Value;
                results.Add(((string)result.Attribute("outcome") ?? string.Empty, message));
            }
        }

        if (results.Count == 0)
        {
            var why = trxPaths.Count == 0
                ? $"the test run wrote no results (exit {exitCode.ToString(CultureInfo.InvariantCulture)})"
                : aborted ? "the test run crashed before this test reported" : "no test with this name ran";
            return new SingleTestOutcome(aborted ? SingleTestStatus.ErrorFailed : SingleTestStatus.NotRun, why);
        }

        var failed = results.Where(r => r.Outcome is "Failed" or "Error" or "Timeout" or "Aborted").ToList();
        if (failed.FirstOrDefault(r => !IsAssertionFailure(r.Outcome, r.Message)) is { Outcome: not null } error)
        {
            return new SingleTestOutcome(SingleTestStatus.ErrorFailed, FirstLine(error.Message) ?? $"it ended {error.Outcome} without a message");
        }
        if (failed.Count > 0)
        {
            return new SingleTestOutcome(SingleTestStatus.AssertionFailed, FirstLine(failed[0].Message));
        }

        return results.All(r => string.Equals(r.Outcome, "Passed", StringComparison.Ordinal))
            ? new SingleTestOutcome(SingleTestStatus.Passed, null)
            : new SingleTestOutcome(SingleTestStatus.NotRun, "it was skipped (" + results.First(r => !string.Equals(r.Outcome, "Passed", StringComparison.Ordinal)).Outcome + ")");
    }

    // AD-3: a Failed result whose message is the framework's assertion failure. xUnit and NUnit
    // prefix any other exception with its type and " : ", MSTest with "Test method ... threw
    // exception:"; an assertion failure carries the assertion's own message. No message, an
    // Error / Timeout / Aborted outcome, or another type is not an assertion failure.
    internal static bool IsAssertionFailure(string outcome, string message)
    {
        if (!string.Equals(outcome, "Failed", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var first = FirstLine(message);
        if (MSTestThrew.IsMatch(first))
        {
            return false;
        }

        return TypedException.Match(first) is not { Success: true } typed || AssertionType.IsMatch(typed.Groups["type"].Value);
    }

    // The result belongs to testId when its Class.Method, or its test name, is the id (a
    // parameterized case's name carries its arguments after the method name).
    private static bool Names(string testId, string qualified, string testName)
        => SameTest(testId, qualified) || SameTest(testId, testName);

    private static bool SameTest(string testId, string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var paren = name.IndexOf('(', StringComparison.Ordinal);
        var bare = paren < 0 ? name : name[..paren];
        return string.Equals(bare.Trim(), testId, StringComparison.Ordinal);
    }

    private static string QualifiedName(XElement unitTest, XNamespace ns)
        => unitTest.Element(ns + "TestMethod") is { } method
            && (string)method.Attribute("className") is { Length: > 0 } className
            && (string)method.Attribute("name") is { Length: > 0 } methodName
                ? className + "." + methodName
                : (string)unitTest.Attribute("name");

    private static string FirstLine(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var line = message.TrimStart().Split('\n')[0].TrimEnd('\r', ' ');
        return line.Length <= MaxDetailLength ? line : line[..MaxDetailLength] + "...";
    }
}
