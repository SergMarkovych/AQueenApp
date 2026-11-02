using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;

namespace AQueen.App.Engine.Runtime;

// AB#875 (ADR-0025 AD-3): what one test did when it ran alone, over all its cases (a theory, data
// rows). AssertionFailed: every case failed with the framework's assertion failure. PartlyFailed:
// some cases failed that way and the rest passed. ErrorFailed: some case failed with anything
// else (an exception, a crash, a timeout, a failure without positive evidence). NotRun: no result
// for it, or a case was skipped.
internal enum SingleTestStatus
{
    Passed,
    AssertionFailed,
    PartlyFailed,
    ErrorFailed,
    NotRun,
}

// Detail: the first line of the failure message, or why it did not run; null for a pass.
internal sealed record SingleTestOutcome(SingleTestStatus Status, string Detail);

// AB#875: runs one test (a method, all its cases) through the launcher with the host's TRX logger
// writing outside the tree, and reads that test's own results. The filter is
// FullyQualifiedName~<id>, because NUnit puts a data row's arguments in its name; results whose
// name is not exactly the id (plus arguments) are dropped, so a neighbour that the filter also
// matches (Rows / RowsMore) is not read.
internal static class SingleTestRun
{
    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    private const int MaxDetailLength = 300;

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    // How MSTest reports any exception but its own assertion failure ("Test method X threw
    // exception:" and the exception on the next line).
    private static readonly Regex MSTestThrew = new(
        @"^Test method \S+ threw exception:",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    // MSTest's assertion failure: AssertFailedException thrown by the framework's own Assert
    // classes, which MSTest leaves on top of the reported stack.
    private static readonly Regex MSTestAssertFrame = new(
        @"^at Microsoft\.VisualStudio\.TestTools\.UnitTesting\.(?:Assert|CollectionAssert|StringAssert)\.",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    // testCommand: the contract's test command; its own filter and --no-build / --no-restore are
    // dropped. noBuild: the tree was just built for this run, so the build step is skipped.
    // AB#892: the process gets a fresh scratch directory (ProofScratch) as its TEMP and CLI home.
    public static async Task<SingleTestOutcome> RunAsync(
        IProcessLauncher launcher,
        ProofScratch scratch,
        string testCommand,
        string testId,
        string workingDir,
        bool noBuild,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(scratch);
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
        if (!scratch.TryOpen(out var lease, out var scratchFailure))
        {
            return new SingleTestOutcome(SingleTestStatus.NotRun, scratchFailure);
        }

        await using (lease.ConfigureAwait(false))
        {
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
                var command = Command(testCommand, testId, noBuild)
                    + $" --logger \"trx;LogFilePrefix={prefix}\" --results-directory \"{resultsDir}\"";
                var launch = ProcessLaunch.ForCommand(command, workingDir, timeout) with { EnvironmentOverrides = lease.Overrides };
                var outcome = await launcher.RunAsync(launch, ct).ConfigureAwait(false);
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
    }

    // The test command filtered to testId (FullyQualifiedName~, see the class comment), without
    // its own filter and build switches.
    // AB#890: exact filters FullyQualifiedName=<id> (the coverage run, where a neighbour cannot
    // be told apart).
    internal static string Command(string testCommand, string testId, bool noBuild, bool exact = false)
        => AssertionCanary.WithoutBuildSwitches(TriviallyTrueCriteria.WithoutFilter(testCommand)).Trim()
            + $" --filter \"FullyQualifiedName{(exact ? "=" : "~")}{testId}\""
            + (noBuild ? " --no-build" : string.Empty);

    // testId's results across the run's TRX files. exitCode is only named in a reason.
    internal static SingleTestOutcome Read(IReadOnlyCollection<string> trxPaths, string testId, int exitCode)
    {
        ArgumentNullException.ThrowIfNull(trxPaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(testId);
        var className = ClassOf(testId);
        var results = new List<(string Outcome, string Message, bool Assertion)>();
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
                if (!SameTest(testId, qualified) && !SameTest(testId, (string)result.Attribute("testName")))
                {
                    continue;
                }

                var outcome = (string)result.Attribute("outcome") ?? string.Empty;
                var info = result.Element(ns + "Output")?.Element(ns + "ErrorInfo");
                var message = info?.Element(ns + "Message")?.Value;
                var stack = info?.Element(ns + "StackTrace")?.Value;
                results.Add((outcome, message, IsAssertionFailure(outcome, message, stack, className)));
            }
        }

        if (results.Count == 0)
        {
            var why = trxPaths.Count == 0
                ? $"the test run wrote no results (exit {exitCode.ToString(CultureInfo.InvariantCulture)})"
                : aborted ? "the test run crashed before this test reported" : "no test with this name ran";
            return new SingleTestOutcome(aborted ? SingleTestStatus.ErrorFailed : SingleTestStatus.NotRun, why);
        }

        var passed = results.Count(r => string.Equals(r.Outcome, "Passed", StringComparison.Ordinal));
        var asserted = results.Where(r => r.Assertion).ToList();
        var failed = results.Where(r => r.Outcome is "Failed" or "Error" or "Timeout" or "Aborted").ToList();
        if (failed.FirstOrDefault(r => !r.Assertion) is { Outcome: not null } error)
        {
            return new SingleTestOutcome(SingleTestStatus.ErrorFailed, FirstLine(error.Message) ?? $"it ended {error.Outcome} without a message");
        }
        if (passed + asserted.Count < results.Count)
        {
            return new SingleTestOutcome(SingleTestStatus.NotRun, "a case of it was skipped (" + results.First(r => !r.Assertion && !string.Equals(r.Outcome, "Passed", StringComparison.Ordinal)).Outcome + ")");
        }
        if (asserted.Count == results.Count)
        {
            return new SingleTestOutcome(SingleTestStatus.AssertionFailed, FirstLine(asserted[0].Message));
        }

        return asserted.Count == 0
            ? new SingleTestOutcome(SingleTestStatus.Passed, null)
            : new SingleTestOutcome(SingleTestStatus.PartlyFailed,
                $"{asserted.Count.ToString(CultureInfo.InvariantCulture)} of its {results.Count.ToString(CultureInfo.InvariantCulture)} cases failed an assertion: {FirstLine(asserted[0].Message)}");
    }

    // AB#890: the names of the results in the run's TRX files that are not testId's own (a
    // neighbour the FullyQualifiedName~ filter also matched), and whether testId reported at all.
    // Null when a file cannot be read.
    internal static IReadOnlyList<string> OtherResults(IReadOnlyCollection<string> trxPaths, string testId, out bool reported)
    {
        ArgumentNullException.ThrowIfNull(trxPaths);
        reported = false;
        var others = new List<string>();
        XNamespace ns = TrxNamespace;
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
                return null;
            }

            var names = trx.Descendants(ns + "UnitTest")
                .Where(t => t.Attribute("id") is not null)
                .GroupBy(t => (string)t.Attribute("id"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => QualifiedName(g.First(), ns), StringComparer.OrdinalIgnoreCase);
            foreach (var result in trx.Descendants(ns + "UnitTestResult"))
            {
                var qualified = (string)result.Attribute("testId") is { } id && names.TryGetValue(id, out var name) ? name : null;
                var testName = (string)result.Attribute("testName");
                if (SameTest(testId, qualified) || SameTest(testId, testName))
                {
                    reported = true;
                }
                else
                {
                    others.Add(qualified ?? testName ?? "an unnamed test");
                }
            }
        }

        return others;
    }

    // AD-3, on positive evidence only. A Failed result is the framework's assertion failure when:
    //   - MSTest: the top stack frame is in the framework's Assert classes (they throw
    //     AssertFailedException), and the message is not "Test method ... threw exception:";
    //   - xUnit and NUnit: both drop their own frames from the reported stack, and both render
    //     every exception but their assertion exceptions (Xunit.Sdk.*, NUnit AssertionException)
    //     as "<type> : <message>". So the message's first line has no " : " and the top frame is
    //     the test's own class (the assertion was thrown from the test, not from the code under
    //     test or a helper elsewhere).
    // No message, no stack, any other outcome or shape is not an assertion failure (fails closed).
    internal static bool IsAssertionFailure(string outcome, string message, string stackTrace, string testClass)
    {
        if (!string.Equals(outcome, "Failed", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(message) || string.IsNullOrWhiteSpace(testClass))
        {
            return false;
        }

        var first = FirstLine(message);
        var top = FirstLine(stackTrace);
        if (top is null || MSTestThrew.IsMatch(first))
        {
            return false;
        }
        if (MSTestAssertFrame.IsMatch(top))
        {
            return true;
        }

        // A nested class is Outer+Inner in the test's name and Outer.Inner in the stack.
        return !first.Contains(" : ", StringComparison.Ordinal)
            && top.StartsWith("at " + testClass.Replace('+', '.') + ".", StringComparison.Ordinal);
    }

    // The class part of a test's full name (Namespace.Class).
    internal static string ClassOf(string testId)
    {
        var dot = testId.LastIndexOf('.');
        return dot <= 0 ? null : testId[..dot];
    }

    // The result belongs to testId when its Class.Method, or its test name, is the id (a data
    // row's name carries its arguments after the method name).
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

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = text.Split('\n').Select(l => l.Trim()).First(l => l.Length > 0);
        return line.Length <= MaxDetailLength ? line : line[..MaxDetailLength] + "...";
    }
}
