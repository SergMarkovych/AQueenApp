using System.Text.RegularExpressions;
using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#910: the feature proof's per-test coverage reads coverlet's Cobertura (sources plus
    // relative file names) and the built-in Microsoft collector's (absolute file names, no
    // sources). Coverlet runs first with its exact arguments; when it writes no report the test
    // runs once more with the built-in collector. Fixtures are real reports of one test of the
    // same project (Fixtures/Cobertura), with their paths templated.
    [TestClass]
    public class SingleTestCoverageTests
    {
        private const string TestId = "P.Tests.T.M";

        private const string CoverletSuffix = " --collect \"XPlat Code Coverage\" -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.IncludeTestAssembly=true DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura";

        private const string BuiltInSuffix = " --collect \"Code Coverage;Format=cobertura\"";

        private static readonly IReadOnlyDictionary<string, IReadOnlySet<int>> InvoiceChange = new Dictionary<string, IReadOnlySet<int>>
        {
            ["src/Invoice.cs"] = new HashSet<int> { 8, 9, 10, 11, 12, 13, 17 },
        };

        private string _root;
        private string _tree;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab910-{Guid.NewGuid():N}");
            _tree = Path.Combine(_root, "w");
            Directory.CreateDirectory(_tree);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task Read_MicrosoftReport_MapsAbsoluteFileNamesOntoTheTree()
        {
            // Arrange
            var report = await ReportAsync("microsoft.xml", _tree).ConfigureAwait(false);

            // Act
            var outcome = SingleTestCoverage.Read([report], _tree, InvoiceChange);

            // Assert
            Assert.IsNull(outcome.Unavailable, outcome.Unavailable);
            Assert.AreEqual(5, outcome.Covered, "lines 8, 9, 10, 13 and 17 were hit; 11 and 12 were not");
            CollectionAssert.AreEqual(new[] { "src/Invoice.cs:8", "src/Invoice.cs:9", "src/Invoice.cs:10" }, outcome.Samples.ToArray());
        }

        [TestMethod]
        public async Task Read_CoverletReport_ResolvesRelativeFileNamesAgainstItsSources()
        {
            // Arrange
            var report = await ReportAsync("coverlet.xml", _tree).ConfigureAwait(false);

            // Act
            var outcome = SingleTestCoverage.Read([report], _tree, InvoiceChange);

            // Assert
            Assert.IsNull(outcome.Unavailable, outcome.Unavailable);
            Assert.AreEqual(5, outcome.Covered);
            CollectionAssert.AreEqual(new[] { "src/Invoice.cs:8", "src/Invoice.cs:9", "src/Invoice.cs:10" }, outcome.Samples.ToArray());
        }

        [TestMethod]
        public async Task Read_AbsoluteFileNamesOutsideTheTree_AreIgnored()
        {
            // Arrange
            var elsewhere = Path.Combine(_root, "elsewhere", "repo");
            var report = await ReportAsync("microsoft.xml", elsewhere).ConfigureAwait(false);

            // Act
            var outcome = SingleTestCoverage.Read([report], _tree, InvoiceChange);

            // Assert
            Assert.IsNull(outcome.Unavailable, outcome.Unavailable);
            Assert.AreEqual(0, outcome.Covered, string.Join(", ", outcome.Samples));
        }

        [TestMethod]
        public async Task Read_ADeterministicBuildsMappedName_MatchesTheOneChangedPathItEndsWith()
        {
            // Arrange
            var report = await ReportAsync("microsoft.xml", "/_").ConfigureAwait(false);

            // Act
            var outcome = SingleTestCoverage.Read([report], _tree, InvoiceChange);

            // Assert
            Assert.AreEqual(5, outcome.Covered);
        }

        [TestMethod]
        public async Task Read_ARelativeFileNameWithNoSources_IsRelativeToTheTree()
        {
            // Arrange
            var text = await FixtureTextAsync("coverlet.xml", _tree, _root).ConfigureAwait(false);
            text = Regex.Replace(text, "<sources>.*?</sources>", string.Empty, RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
                .Replace("filename=\"w" + Path.DirectorySeparatorChar, "filename=\"", StringComparison.Ordinal);
            var report = Path.Combine(_root, "no-sources.cobertura.xml");
            await File.WriteAllTextAsync(report, text).ConfigureAwait(false);

            // Act
            var outcome = SingleTestCoverage.Read([report], _tree, InvoiceChange);

            // Assert
            Assert.AreEqual(5, outcome.Covered);
        }

        [TestMethod]
        public async Task RunAsync_CoverletWritesAReport_RunsOnceWithTheExactCoverletArguments()
        {
            // Arrange
            var launcher = new CoverageLauncher(_tree, coverletReport: "coverlet.xml", builtInReport: "microsoft.xml");

            // Act
            var outcome = await RunAsync(launcher).ConfigureAwait(false);

            // Assert
            Assert.IsNull(outcome.Unavailable, outcome.Unavailable);
            Assert.AreEqual(5, outcome.Covered);
            Assert.AreEqual(1, launcher.Launches.Count);
            var (dir, prefix) = CoverageLauncher.DirAndPrefix(launcher.Launches[0].Arguments);
            Assert.AreEqual(
                $"test --filter \"FullyQualifiedName={TestId}\" --no-build --logger \"trx;LogFilePrefix={prefix}\" --results-directory \"{dir}\"" + CoverletSuffix,
                launcher.Launches[0].Arguments);
        }

        [TestMethod]
        public async Task RunAsync_CoverletWritesNoReport_RunsOnceMoreWithTheBuiltInCollector()
        {
            // Arrange
            var launcher = new CoverageLauncher(_tree, coverletReport: null, builtInReport: "microsoft.xml");

            // Act
            var outcome = await RunAsync(launcher).ConfigureAwait(false);

            // Assert
            Assert.IsNull(outcome.Unavailable, outcome.Unavailable);
            Assert.AreEqual(5, outcome.Covered);
            Assert.AreEqual(2, launcher.Launches.Count);
            StringAssert.EndsWith(launcher.Launches[0].Arguments, CoverletSuffix);
            var (dir, prefix) = CoverageLauncher.DirAndPrefix(launcher.Launches[1].Arguments);
            Assert.AreEqual(
                $"test --filter \"FullyQualifiedName={TestId}\" --no-build --logger \"trx;LogFilePrefix={prefix}\" --results-directory \"{dir}\"" + BuiltInSuffix,
                launcher.Launches[1].Arguments);
            Assert.AreNotEqual(CoverageLauncher.DirAndPrefix(launcher.Launches[0].Arguments).Dir, dir, "each collector run has its own results directory");
        }

        [TestMethod]
        public async Task RunAsync_NeitherCollectorWritesAReport_CoverageIsUnavailable_SayingSo()
        {
            // Arrange
            var launcher = new CoverageLauncher(_tree, coverletReport: null, builtInReport: null);

            // Act
            var outcome = await RunAsync(launcher).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, launcher.Launches.Count);
            Assert.AreEqual(0, outcome.Covered);
            Assert.AreEqual("the test run wrote no coverage report (neither coverlet nor the built-in .NET coverage collector produced one)", outcome.Unavailable);
        }

        [TestMethod]
        public async Task RunAsync_TheBuiltInRunDoesNotReportTheTest_CoverageIsUnavailable_WithoutTheContainsRun()
        {
            // Arrange
            var launcher = new CoverageLauncher(_tree, coverletReport: null, builtInReport: "microsoft.xml", builtInReportsTheTest: false);

            // Act
            var outcome = await RunAsync(launcher).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, launcher.Launches.Count);
            Assert.AreEqual("the test did not report in the built-in coverage run", outcome.Unavailable);
        }

        private Task<CoverageOutcome> RunAsync(CoverageLauncher launcher)
            => SingleTestCoverage.RunAsync(launcher, new ProofScratch(Path.Combine(_root, "scratch"), null), "dotnet test", TestId, _tree, InvoiceChange, TimeSpan.FromMinutes(1), CancellationToken.None);

        // A fixture report with its tree ("{tree}") and its sources' root ("{root}", the parent of
        // the coverlet fixture's "w\" tree) put in, written under _root.
        private async Task<string> ReportAsync(string fixture, string tree)
        {
            var path = Path.Combine(_root, "reports", Guid.NewGuid().ToString("N"), fixture);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            await File.WriteAllTextAsync(path, await FixtureTextAsync(fixture, tree, Path.GetDirectoryName(tree)).ConfigureAwait(false)).ConfigureAwait(false);
            return path;
        }

        private static async Task<string> FixtureTextAsync(string fixture, string tree, string root)
        {
            var text = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Cobertura", fixture)).ConfigureAwait(false);
            return text.Replace('\\', Path.DirectorySeparatorChar)
                .Replace("{tree}", tree.TrimEnd('/', '\\'), StringComparison.Ordinal)
                .Replace("{root}", root?.TrimEnd('/', '\\') ?? string.Empty, StringComparison.Ordinal);
        }

        // Writes a TRX in which TestId passed into the launch's results directory (on the built-in
        // run only when builtInReportsTheTest), and, for the collector the launch names, that
        // fixture report under a GUID folder as each collector does (null: no report).
        private sealed class CoverageLauncher(string tree, string coverletReport, string builtInReport, bool builtInReportsTheTest = true) : IProcessLauncher
        {
            private static readonly Regex ResultsDir = new("--results-directory \"(?<dir>[^\"]+)\"", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            private static readonly Regex Prefix = new("LogFilePrefix=(?<prefix>[0-9a-f]+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

            public List<ProcessLaunch> Launches { get; } = [];

            public static (string Dir, string Prefix) DirAndPrefix(string arguments)
                => (ResultsDir.Match(arguments).Groups["dir"].Value, Prefix.Match(arguments).Groups["prefix"].Value);

            public async Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                Launches.Add(launch);
                var (dir, prefix) = DirAndPrefix(launch.Arguments);
                var coverlet = launch.Arguments.Contains("XPlat Code Coverage", StringComparison.Ordinal);
                var ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
                var trx = $"<TestRun xmlns=\"{ns}\"><Results><UnitTestResult testId=\"a\" testName=\"M\" outcome=\"Passed\" /></Results>"
                    + "<TestDefinitions><UnitTest id=\"a\" name=\"M\"><TestMethod className=\"P.Tests.T\" name=\"M\" /></UnitTest></TestDefinitions></TestRun>";
                if (coverlet || builtInReportsTheTest)
                {
                    await File.WriteAllTextAsync(Path.Combine(dir, prefix + "_run.trx"), trx, ct).ConfigureAwait(false);
                }

                var fixture = coverlet ? coverletReport : builtInReport;
                if (fixture is not null)
                {
                    var reportDir = Path.Combine(dir, Guid.NewGuid().ToString());
                    Directory.CreateDirectory(reportDir);
                    var name = coverlet ? "coverage.cobertura.xml" : "user_MACHINE_2026-11-08.12_33_32.cobertura.xml";
                    await File.WriteAllTextAsync(Path.Combine(reportDir, name), await FixtureTextAsync(fixture, tree, Path.GetDirectoryName(tree)).ConfigureAwait(false), ct).ConfigureAwait(false);
                }
                return new ProcessOutcome(0, string.Empty, string.Empty);
            }
        }
    }
}
