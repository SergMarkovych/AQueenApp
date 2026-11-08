using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;

namespace AQueen.App.Engine.Runtime;

// AB#890: what one test executed of the run's change. Covered: the distinct changed executable
// lines it executed; Samples: a few of them as path:line. Unavailable: why coverage could not be
// collected, null when it was.
internal sealed record CoverageOutcome(int Covered, IReadOnlyList<string> Samples, string Unavailable);

// ADR-0025 D1 item 2 (AB#890): runs one test alone, without a rebuild, with the coverlet
// collector ("XPlat Code Coverage", Cobertura), and counts the lines it executed that are
// executable lines inside a production member the run added or changed. The test assembly is
// included, so a project whose code and tests share an assembly is measured too; only the
// run's changed production lines count. The repo's files are not touched. AB#910: when the test
// reported but coverlet wrote no report (the project does not reference coverlet.collector, and
// an add-only run cannot add it), the test runs once more with the built-in .NET collector
// ("Code Coverage", which Microsoft.NET.Test.Sdk brings; it includes the test assembly by
// default). Which collector a project has is read from that outcome, not from its project
// files: a reference can come from Directory.Build.props or an import, and a solution's test
// projects can differ.
// The filter is FullyQualifiedName=<id>, then FullyQualifiedName~<id> when nothing reported; a
// neighbour the latter also matches would mix its coverage in, so then coverage is unavailable.
internal static class SingleTestCoverage
{
    internal const string Collector = "XPlat Code Coverage";

    internal const string BuiltInCollector = "Code Coverage;Format=cobertura";

    internal const string NoReport = "the test run wrote no coverage report (neither coverlet nor the built-in .NET coverage collector produced one)";

    private const string RunSettings = "DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.";

    private const string CoverletArguments = $" --collect \"{Collector}\" -- {RunSettings}IncludeTestAssembly=true {RunSettings}Format=cobertura";

    private const string BuiltInArguments = $" --collect \"{BuiltInCollector}\"";

    private const int MaxSamples = 3;

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // changed: the executable lines of each changed production file, by working-tree path
    // (LedgerDiffSnapshotter.PathKeyComparer). AB#892: each coverage process gets a fresh
    // scratch directory (ProofScratch) as its TEMP and CLI home.
    public static async Task<CoverageOutcome> RunAsync(
        IProcessLauncher launcher,
        ProofScratch scratch,
        string testCommand,
        string testId,
        string tree,
        IReadOnlyDictionary<string, IReadOnlySet<int>> changed,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        ArgumentNullException.ThrowIfNull(changed);
        if (!TestMapping.IsFullName(testId))
        {
            return Unavailable("not a test's full name");
        }
        if (TriviallyTrueCriteria.SetsHostOwnedOption(testCommand))
        {
            return Unavailable("the test command sets its own logger, results directory or settings");
        }
        if (testCommand.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Any(a => string.Equals(a, "--", StringComparison.Ordinal)))
        {
            return Unavailable("the test command passes its own run settings after --");
        }
        if (timeout <= TimeSpan.Zero)
        {
            return Unavailable("no run time left");
        }

        var resultsDir = Path.Combine(Path.GetTempPath(), "aqueen-coverage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(resultsDir);
        try
        {
            var realResults = WorkingDirPolicy.RealPathOf(resultsDir);
            var realTree = WorkingDirPolicy.RealPathOf(tree);
            if (realResults is null || realTree is null || WorkingDirPolicy.IsSameOrUnder(realResults, realTree))
            {
                return Unavailable("the results directory is not outside the copy");
            }

            // FullyQualifiedName=<id> first, so a sibling whose name extends the id does not run;
            // FullyQualifiedName~<id> only when nothing reported (NUnit puts a data row's
            // arguments in its name).
            foreach (var exact in (bool[])[true, false])
            {
                var runDir = Path.Combine(resultsDir, exact ? "exact" : "contains");
                Directory.CreateDirectory(runDir);
                var outcome = await RunOnceAsync(launcher, scratch, testCommand, testId, tree, realTree, runDir, exact, changed, timeout, ct).ConfigureAwait(false);
                if (outcome is not null)
                {
                    return outcome;
                }
            }

            return Unavailable("the test did not report in the coverage run");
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

    // One coverage run with the exact or the contains filter, then the built-in collector's when
    // coverlet wrote no report; null when the test did not report.
    private static async Task<CoverageOutcome> RunOnceAsync(
        IProcessLauncher launcher,
        ProofScratch scratch,
        string testCommand,
        string testId,
        string tree,
        string realTree,
        string resultsDir,
        bool exact,
        IReadOnlyDictionary<string, IReadOnlySet<int>> changed,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var (failure, reports) = await CollectAsync(launcher, scratch, testCommand, testId, tree, resultsDir, exact, CoverletArguments, timeout, ct).ConfigureAwait(false);
        if (failure is not null || reports is null)
        {
            return failure;
        }
        if (reports.Length == 0)
        {
            var builtInDir = resultsDir + "-builtin";
            Directory.CreateDirectory(builtInDir);
            (failure, reports) = await CollectAsync(launcher, scratch, testCommand, testId, tree, builtInDir, exact, BuiltInArguments, timeout, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }
            if (reports is null)
            {
                return Unavailable("the test did not report in the built-in coverage run");
            }
        }

        return reports.Length == 0 ? Unavailable(NoReport) : Read(reports, realTree, changed);
    }

    // One test run with one collector. Failure: why coverage is unavailable; otherwise Reports:
    // the Cobertura reports the run wrote, null when the test did not report.
    private static async Task<(CoverageOutcome Failure, string[] Reports)> CollectAsync(
        IProcessLauncher launcher,
        ProofScratch scratch,
        string testCommand,
        string testId,
        string tree,
        string resultsDir,
        bool exact,
        string collectorArguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (!scratch.TryOpen(out var lease, out var scratchFailure))
        {
            return (Unavailable(scratchFailure), null);
        }

        var prefix = Guid.NewGuid().ToString("N");
        var command = SingleTestRun.Command(testCommand, testId, noBuild: true, exact)
            + $" --logger \"trx;LogFilePrefix={prefix}\" --results-directory \"{resultsDir}\""
            + collectorArguments;
        ProcessOutcome outcome;
        await using (lease.ConfigureAwait(false))
        {
            outcome = await launcher.RunAsync(ProcessLaunch.ForCommand(command, tree, timeout) with { EnvironmentOverrides = lease.Overrides }, ct).ConfigureAwait(false);
        }
        if (outcome.TimedOut)
        {
            return (Unavailable($"the coverage run timed out after {timeout}"), null);
        }

        var others = SingleTestRun.OtherResults(Directory.GetFiles(resultsDir, prefix + "*.trx"), testId, out var reported);
        if (others is null)
        {
            return (Unavailable("the coverage run's results could not be read"), null);
        }
        if (!reported)
        {
            return (null, null);
        }
        if (others.Count > 0)
        {
            return (Unavailable($"another test ran with it ('{others[0]}'), so what this one executes cannot be told apart"), null);
        }

        // coverlet writes <guid>/coverage.cobertura.xml, the built-in collector
        // <guid>/<user>_<machine>_<time>.cobertura.xml.
        return (null, Directory.GetFiles(resultsDir, "*.cobertura.xml", SearchOption.AllDirectories));
    }

    // The changed lines the reports show executed (hits > 0). A report's file name is absolute
    // (the built-in collector) or relative to one of its sources (coverlet; to tree when it has
    // none), and is made relative to tree; one outside tree is ignored, except a deterministic
    // build's mapped name ("/_/src/X.cs"), which is matched to the one changed path it ends with.
    internal static CoverageOutcome Read(IReadOnlyCollection<string> reports, string tree, IReadOnlyDictionary<string, IReadOnlySet<int>> changed)
    {
        ArgumentNullException.ThrowIfNull(reports);
        ArgumentNullException.ThrowIfNull(changed);
        var covered = new SortedSet<(string Path, int Line)>();
        foreach (var report in reports)
        {
            XDocument doc;
            try
            {
                using var reader = XmlReader.Create(report, ReaderSettings);
                doc = XDocument.Load(reader);
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return Unavailable("the coverage report could not be read: " + ex.Message);
            }

            var sources = doc.Descendants("source").Select(s => s.Value.Trim()).Where(s => s.Length > 0).ToList();
            foreach (var type in doc.Descendants("class"))
            {
                var path = PathOf((string)type.Attribute("filename"), sources, tree, changed.Keys);
                if (path is null || !changed.TryGetValue(path, out var lines))
                {
                    continue;
                }

                foreach (var line in type.Element("lines")?.Elements("line") ?? [])
                {
                    if (int.TryParse((string)line.Attribute("number"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                        && long.TryParse((string)line.Attribute("hits"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hits)
                        && hits > 0
                        && lines.Contains(number))
                    {
                        covered.Add((path, number));
                    }
                }
            }
        }

        return new CoverageOutcome(
            covered.Count,
            [.. covered.Take(MaxSamples).Select(c => c.Path + ":" + c.Line.ToString(CultureInfo.InvariantCulture))],
            null);
    }

    private static string PathOf(string filename, IReadOnlyList<string> sources, string tree, IEnumerable<string> changedPaths)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            return null;
        }

        IEnumerable<string> candidates = Path.IsPathRooted(filename) ? [filename]
            : sources.Count > 0 ? sources.Select(s => Path.Combine(s, filename))
            : [Path.Combine(tree, filename)];
        foreach (var candidate in candidates)
        {
            string relative;
            try
            {
                relative = Path.GetRelativePath(tree, Path.GetFullPath(candidate));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (!Path.IsPathRooted(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
            {
                var key = relative.Replace('\\', '/');
                var match = changedPaths.FirstOrDefault(p => LedgerDiffSnapshotter.PathKeyComparer.Equals(p, key));
                return match ?? key;
            }
        }

        var normalized = filename.Replace('\\', '/');
        if (!IsMappedSourceRoot(normalized))
        {
            return null;
        }
        var ending = changedPaths.Where(p => normalized.EndsWith("/" + p, PathComparison)).Take(2).ToList();
        return ending.Count == 1 ? ending[0] : null;
    }

    // "/_/..." or "/_<n>/...": the source roots a deterministic build maps its paths to.
    private static bool IsMappedSourceRoot(string normalized)
    {
        if (!normalized.StartsWith("/_", StringComparison.Ordinal))
        {
            return false;
        }
        var end = normalized.IndexOf('/', 2);
        return end >= 2 && !normalized.AsSpan(2, end - 2).ContainsAnyExceptInRange('0', '9');
    }

    private static CoverageOutcome Unavailable(string why) => new(0, [], why);
}
