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
// run's changed production lines count. The repo's files are not touched: when its test
// project does not reference the collector the run writes no report and coverage is unavailable.
// The filter is FullyQualifiedName=<id>, then FullyQualifiedName~<id> when nothing reported; a
// neighbour the latter also matches would mix its coverage in, so then coverage is unavailable.
internal static class SingleTestCoverage
{
    internal const string Collector = "XPlat Code Coverage";

    private const string RunSettings = "DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.";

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

    // One coverage run with the exact or the contains filter; null when the test did not report.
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
        if (!scratch.TryOpen(out var lease, out var scratchFailure))
        {
            return Unavailable(scratchFailure);
        }

        var prefix = Guid.NewGuid().ToString("N");
        var command = SingleTestRun.Command(testCommand, testId, noBuild: true, exact)
            + $" --logger \"trx;LogFilePrefix={prefix}\" --results-directory \"{resultsDir}\" --collect \"{Collector}\""
            + $" -- {RunSettings}IncludeTestAssembly=true {RunSettings}Format=cobertura";
        ProcessOutcome outcome;
        await using (lease.ConfigureAwait(false))
        {
            outcome = await launcher.RunAsync(ProcessLaunch.ForCommand(command, tree, timeout) with { EnvironmentOverrides = lease.Overrides }, ct).ConfigureAwait(false);
        }
        if (outcome.TimedOut)
        {
            return Unavailable($"the coverage run timed out after {timeout}");
        }

        var others = SingleTestRun.OtherResults(Directory.GetFiles(resultsDir, prefix + "*.trx"), testId, out var reported);
        if (others is null)
        {
            return Unavailable("the coverage run's results could not be read");
        }
        if (!reported)
        {
            return null;
        }
        if (others.Count > 0)
        {
            return Unavailable($"another test ran with it ('{others[0]}'), so what this one executes cannot be told apart");
        }

        var reports = Directory.GetFiles(resultsDir, "coverage.cobertura.xml", SearchOption.AllDirectories);
        return reports.Length == 0
            ? Unavailable($"the test run wrote no coverage report (the test project does not reference the \"{Collector}\" collector, coverlet.collector)")
            : Read(reports, realTree, changed);
    }

    // The changed lines the reports show executed (hits > 0). A report's file name is resolved
    // against its sources and made relative to tree; a deterministic build's mapped name
    // ("/_/src/X.cs") is matched to the one changed path it ends with.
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

        IEnumerable<string> candidates = Path.IsPathRooted(filename) ? [filename] : sources.Select(s => Path.Combine(s, filename));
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
        var ending = changedPaths.Where(p => normalized.EndsWith("/" + p, PathComparison)).Take(2).ToList();
        return ending.Count == 1 ? ending[0] : null;
    }

    private static CoverageOutcome Unavailable(string why) => new(0, [], why);
}
