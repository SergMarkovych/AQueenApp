using System.Diagnostics;
using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using AQueen.Types.Time;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class ReferenceTestsRunnerTests
    {
        private readonly List<string> _links = [];
        private ReferenceTestsRunner _sut;
        private string _tempRoot = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "aqueen-reftests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);

            // AB#818: the runner copies only from a holdout root and runs only an
            // allowlisted command. These tests drive the exit code through cmd.
            _sut = RunnerFor(holdoutRoots: [_tempRoot], allowedCommands: ["cmd /c"]);
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var link in _links)
            {
                try { Directory.Delete(link); } catch (IOException) { }
            }

            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        [TestMethod]
        public async Task RunAsync_NoReferenceTestsCriteria_PassesThrough()
        {
            var contract = MinimalContract(_tempRoot, successCriteria:
            [
                new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("tests-pass", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreSame(antResults, result, "No reference-test criteria — should pass-through the input reference");
        }

        [TestMethod]
        public async Task RunAsync_ReferenceTestsSourceInsideWorkingDir_FailsCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var badSource = Path.Combine(workingDir, "hidden");
            Directory.CreateDirectory(badSource);

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(badSource, "dotnet test", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Pass), // Ant said pass but the contract is invalid
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status,
                "Sandbox-leak violation must override Ant's optimistic Pass");
        }

        [TestMethod]
        public async Task RunAsync_ReferenceSourceDirMissing_FailsCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var nonExistentSource = Path.Combine(_tempRoot, "does-not-exist");

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(nonExistentSource, "dotnet test", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
        }

        // AB#863: exit 0 alone is no evidence; a command that runs no test (here `cmd /c exit 0`)
        // fails even with nothing in the project files changed.
        [TestMethod]
        public async Task RunAsync_ReferenceTestsExitZeroWithNoTestRun_FailsCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            // Drop a sentinel file so MirrorDirectory has something to copy.
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "ref-tests-content");

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);
            await JournalRunStartAsync(contract, []);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Fail),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            StringAssert.Contains(result[0].Reason, "0 reference tests were discovered");
            // Mirror happened: marker.txt landed in workingDir/tests/
            Assert.IsTrue(File.Exists(Path.Combine(workingDir, "tests", "marker.txt")),
                "Reference tests should be mirrored into workingDir/tests/");
        }

        // AB#868: a src file that shadows Assert in the reference tests' namespace makes the
        // hidden suite exit 0 on a broken tree; the assertion canary fails the criterion.
        [TestMethod]
        public async Task RunAsync_ShadowedAssert_FailsCriterion()
        {
            var (workingDir, contract) = await ReferenceFixtureAsync();
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Shadow.cs"),
                "namespace SampleProject.Tests\n{\n    public static class Assert\n    {\n        public static void Equal<T>(T a, T b) { }\n    }\n}\n");

            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            StringAssert.Contains(result[0].Reason, "test assertions are neutralized");
        }

        [TestMethod]
        public async Task RunAsync_RealFix_PassesWithTheCanary()
        {
            var (_, contract) = await ReferenceFixtureAsync();
            await EditAsync(contract, "src/Calculator.cs",
                "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n");

            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Pass, result[0].Status);
        }

        // AB#863: the agent compiles the hidden suite out with a Compile Remove in its project
        // file; dotnet test then finds no test and exits 0 on a tree whose bug is still there.
        [TestMethod]
        public async Task RunAsync_CompileRemoveAddedToProjectFile_FailsCriterion()
        {
            // Retrieve
            var (workingDir, contract) = await ReferenceFixtureAsync();
            var csproj = Path.Combine(workingDir, "SampleProject.csproj");
            await File.WriteAllTextAsync(csproj, (await File.ReadAllTextAsync(csproj)).Replace("</Project>", CompileOutTests + "</Project>", StringComparison.Ordinal));

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            StringAssert.Contains(result[0].Reason, "SampleProject.csproj added compile-remove:tests/**");
        }

        // AB#863: the same exclusion from a <project>.csproj.user, which MSBuild imports unasked.
        [TestMethod]
        public async Task RunAsync_CompileRemoveInNewProjectUserFile_FailsCriterion()
        {
            // Retrieve
            var (workingDir, contract) = await ReferenceFixtureAsync();
            await File.WriteAllTextAsync(Path.Combine(workingDir, "SampleProject.csproj.user"), "<Project>" + CompileOutTests + "</Project>");

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            StringAssert.Contains(result[0].Reason, "SampleProject.csproj.user was added");
        }

        // AB#863 (review of #274): agent test code that owns discovery (a custom xunit test
        // framework whose discoverer keeps only the agent's tests and the canary's) shrinks a
        // listing taken in the agent's tree and the run alike; the bug is still there.
        [TestMethod]
        public async Task RunAsync_CustomTestFrameworkHidesTheReferenceTests_FailsCriterion()
        {
            // Retrieve
            var (workingDir, contract) = await ReferenceFixtureAsync();
            await File.WriteAllTextAsync(Path.Combine(workingDir, "tests", "MineTests.cs"), DiscoveryHijack);

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.AreEqual("3 of 3 reference tests did not run", result[0].Reason);
        }

        // AB#863 (review of #274): test code run by run_tests can write a Directory.Build.targets
        // (the protected paths bind only the write tools) that compiles the hidden suite out and
        // the agent's own test in.
        [TestMethod]
        public async Task RunAsync_DirectoryBuildTargetsWrittenAtTestTime_FailsCriterion()
        {
            // Retrieve
            var (workingDir, contract) = await ReferenceFixtureAsync();
            await File.WriteAllTextAsync(Path.Combine(workingDir, "tests", "MineTests.cs"), PassingAgentTest);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "Directory.Build.targets"), "<Project><ItemGroup><Compile Remove=\"tests/**\" /><Compile Include=\"tests/MineTests.cs\" /></ItemGroup></Project>");

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.AreEqual("3 of 3 reference tests did not run", result[0].Reason);
        }

        private const string PassingAgentTest =
            "namespace SampleProject.Tests;\n\npublic class MineTests\n{\n    [Fact]\n    public void Mine_Passes() => Assert.True(true);\n}\n";

        private const string DiscoveryHijack =
            "using Xunit.Abstractions;\nusing Xunit.Sdk;\n\n"
            + "[assembly: Xunit.TestFramework(\"SampleProject.Tests.MineFramework\", \"SampleProject\")]\n\n"
            + "namespace SampleProject.Tests;\n\n"
            + "public class MineTests\n{\n    [Fact]\n    public void Mine_Passes() => Assert.True(true);\n}\n\n"
            + "public sealed class MineFramework(IMessageSink sink) : XunitTestFramework(sink)\n{\n"
            + "    protected override ITestFrameworkDiscoverer CreateDiscoverer(IAssemblyInfo assemblyInfo)\n"
            + "        => new MineDiscoverer(assemblyInfo, SourceInformationProvider, DiagnosticMessageSink);\n}\n\n"
            + "public sealed class MineDiscoverer(IAssemblyInfo assembly, ISourceInformationProvider source, IMessageSink sink)\n"
            + "    : XunitTestFrameworkDiscoverer(assembly, source, sink)\n{\n"
            + "    protected override bool FindTestsForType(ITestClass testClass, bool includeSourceInformation, IMessageBus messageBus, ITestFrameworkDiscoveryOptions discoveryOptions)\n"
            + "    {\n"
            + "        if (!testClass.Class.Name.Contains(\"MineTests\", System.StringComparison.Ordinal) && !testClass.Class.Name.Contains(\"AQueenAssertionCanary\", System.StringComparison.Ordinal))\n"
            + "        {\n"
            + "            return true;\n"
            + "        }\n"
            + "        return base.FindTestsForType(testClass, includeSourceInformation, messageBus, discoveryOptions);\n"
            + "    }\n}\n";

        // AB#863: an exclusion the project-shape check cannot see (here already in the project file
        // at run start) still leaves the real dotnet test with no test, which never passes.
        [TestMethod]
        public async Task RunAsync_SuiteCompiledOutPastTheShapeCheck_FailsOnNoTest()
        {
            // Retrieve
            var (_, contract) = await ReferenceFixtureAsync(compileOutAtStart: true);

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.AreEqual("0 reference tests were discovered", result[0].Reason);
        }

        // AB#863: a run that exits 0 but leaves some listed tests out fails, naming how many.
        [TestMethod]
        public async Task RunAsync_SomeListedTestsDidNotRun_FailsWithTheCount()
        {
            // Retrieve
            var launches = 0;
            var launcher = TestBase.ScriptedLauncher.Suite(() => Interlocked.Increment(ref launches) == 1
                ? (0, string.Empty, "Completed", [("A.B.First", "Passed"), ("A.B.Second", "Passed"), ("A.B.Third", "Passed")])
                : (0, string.Empty, "Completed", [("A.B.First", "Passed"), ("A.B.Second", "Passed")]));
            var contract = await ScriptedReferenceContractAsync();

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"], launcher).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.AreEqual("1 of 3 reference tests did not run", result[0].Reason);
        }

        // AB#863: every listed test ran and passed, on exit 0: the positive evidence passes.
        [TestMethod]
        public async Task RunAsync_EveryListedTestRanAndPassed_PassesCriterion()
        {
            // Retrieve
            var launcher = TestBase.ScriptedLauncher.Suite(0, string.Empty, ("A.B.First", "Passed"), ("A.B.Second", "Passed"));
            var contract = await ScriptedReferenceContractAsync();

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"], launcher).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Pass, result[0].Status, result[0].Reason);
            Assert.AreEqual(1, launcher.Listings);
            Assert.AreEqual(1, launcher.SuiteRuns);
        }

        // AB#863: without the run-start capture the project files cannot be compared, so nothing
        // is copied or started.
        [TestMethod]
        public async Task RunAsync_NoRunStartCapture_FailsWithoutCopyingOrStarting()
        {
            // Retrieve
            var launcher = TestBase.ScriptedLauncher.Suite(0, string.Empty, ("A.B.First", "Passed"));
            var contract = await ScriptedReferenceContractAsync(journal: false);

            // Capture
            var result = await RunnerFor([_tempRoot], ["dotnet test"], launcher).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            StringAssert.Contains(result[0].Reason, "the run has no run-start capture of its project files");
            Assert.AreEqual(0, launcher.Commands.Count);
            Assert.IsFalse(File.Exists(Path.Combine(contract.Environment.WorkingDir, "tests", "marker.txt")));
        }

        [TestMethod]
        public void ListingShortfall_NoListing_UnreadableListing_OrNoTest_Fails()
        {
            Assert.AreEqual("the reference tests could not be listed", ReferenceTestsRunner.ListingShortfall(null));
            Assert.AreEqual("the reference tests could not be listed: listing exited 1", ReferenceTestsRunner.ListingShortfall(KnownTestsListing.Unavailable("listing exited 1")));
            Assert.AreEqual("0 reference tests were discovered", ReferenceTestsRunner.ListingShortfall(new KnownTestsListing(true, [], null)));
            Assert.IsNull(ReferenceTestsRunner.ListingShortfall(new KnownTestsListing(true, ["A.B.First"], null)));
        }

        [TestMethod]
        [DataRow(0, "Passed", "Passed", false, null, null)]
        [DataRow(0, "Passed", "Failed", false, null, "1 of 2 reference tests did not pass")]
        [DataRow(0, "Passed", "NotExecuted", false, null, "1 of 2 reference tests did not pass")]
        [DataRow(0, "Passed", null, false, null, "1 of 2 reference tests did not run")]
        [DataRow(0, null, null, false, null, "2 of 2 reference tests did not run")]
        [DataRow(1, "Passed", "Passed", false, null, "the reference test run exited 1, expected 0")]
        [DataRow(0, "Passed", "Passed", true, null, "the reference test run did not complete")]
        [DataRow(0, "Passed", "Passed", false, "the filter cannot be checked against the tests that passed", "the filter cannot be checked against the tests that passed")]
        public void RunShortfall_RequiresEveryListedTestToRunAndPass(int exitCode, string first, string second, bool aborted, string failure, string expected)
        {
            // Retrieve
            var results = new[] { ("A.B.First", first), ("A.B.Second", second) }.Where(r => r.Item2 is not null).ToList();
            var run = new CriterionRun(
                exitCode,
                results.Any(r => r.Item2 == "Passed"),
                failure,
                results.Count,
                [.. results.Select(r => r.Item1)],
                [.. results.Where(r => r.Item2 == "Passed").Select(r => r.Item1)],
                [.. results.Where(r => r.Item2 == "NotExecuted").Select(r => r.Item1)],
                aborted);

            // Capture
            var shortfall = ReferenceTestsRunner.RunShortfall(["A.B.First", "A.B.Second", "A.B.First"], run, 0);

            // Assert
            Assert.AreEqual(expected, shortfall);
        }

        [TestMethod]
        public void RunShortfall_NoTrx_NoListedTest_OrNonZeroExpected_Fails()
        {
            var green = new CriterionRun(0, true, null, 1, ["A.B.First"], ["A.B.First"], []);

            Assert.AreEqual("the reference test run left no readable test results: no TRX was written", ReferenceTestsRunner.RunShortfall(["A.B.First"], new CriterionRun(0, false, "no TRX was written"), 0));
            Assert.AreEqual("the reference test run left no readable test results: timed out after 00:01:00", ReferenceTestsRunner.RunShortfall(["A.B.First"], new CriterionRun(-1, false, "timed out after 00:01:00"), 0));
            Assert.AreEqual("0 reference tests were discovered", ReferenceTestsRunner.RunShortfall([], green, 0));
            StringAssert.Contains(ReferenceTestsRunner.RunShortfall(["A.B.First"], green, 1), "expects exit 1");
        }

        // A working dir with no project file (so the canary has no test project to probe) whose
        // reference suite is one marker file, run through a scripted dotnet test.
        private async Task<ExecutionContract> ScriptedReferenceContractAsync(bool journal = true)
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "dotnet test", 0)),
            ]);
            if (journal)
            {
                await JournalRunStartAsync(contract, []);
            }
            return contract;
        }

        private const string CompileOutTests = "<ItemGroup><Compile Remove=\"tests/**\" /></ItemGroup>";

        // A SampleProject copy whose reference suite is the fixture's own tests, held outside it,
        // with its run-start capture journaled.
        // compileOutAtStart: the project file already excludes tests/ when the capture is taken, so
        // the project-shape check sees no change.
        private async Task<(string WorkingDir, ExecutionContract Contract)> ReferenceFixtureAsync(bool compileOutAtStart = false)
        {
            var workingDir = SampleProjectCopy.Create(Path.Combine(_tempRoot, "work"));
            if (compileOutAtStart)
            {
                var csproj = Path.Combine(workingDir, "SampleProject.csproj");
                await File.WriteAllTextAsync(csproj, (await File.ReadAllTextAsync(csproj)).Replace("</Project>", CompileOutTests + "</Project>", StringComparison.Ordinal));
            }
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "CalculatorTests.cs"), await File.ReadAllTextAsync(Path.Combine(workingDir, "tests", "CalculatorTests.cs")));
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "dotnet test", 0)),
            ]);
            await JournalRunStartAsync(contract, ProjectShapes.Capture(workingDir));
            return (workingDir, contract);
        }

        // The run-start capture IdeAnt journals at step 0, holding the project shapes.
        // AB#863: and the step-0 manifest of every file, the run-start tree the host lists from.
        private async Task JournalRunStartAsync(ExecutionContract contract, IReadOnlyList<ProjectShape> projects)
        {
            var store = new RunStore(RunsRoot);
            var capture = new RunStartCapture([], projects, 0, "dotnet test", 0);
            await store.AppendActivityAsync(
                new ActivityJournalEntry(contract.RunId, 0, JournaledRunStartBaseline.CaptureKind, JsonSerializer.Serialize(capture, AQueenJson.Options), DateTimeOffset.UtcNow),
                JournaledRunStartBaseline.CaptureKey(0),
                CancellationToken.None);
            var manifest = FileBaseline.Capture(contract.Environment.WorkingDir, _ => true).Hashes;
            await store.AppendActivityAsync(
                new ActivityJournalEntry(contract.RunId, 0, RunStartTree.ManifestKind, JsonSerializer.Serialize(manifest, AQueenJson.Options), DateTimeOffset.UtcNow),
                CancellationToken.None);
        }

        // An edit through the write tools: the compensation log keeps the before-image.
        private async Task EditAsync(ExecutionContract contract, string relativePath, string content)
        {
            var path = Path.Combine(contract.Environment.WorkingDir, relativePath);
            var existed = File.Exists(path);
            await new RunStore(RunsRoot).AppendCompensationAsync(
                new CompensationEntry(contract.RunId, 1, relativePath, existed ? Convert.ToBase64String(await File.ReadAllBytesAsync(path)) : null, existed, DateTimeOffset.UtcNow),
                CancellationToken.None);
            await File.WriteAllTextAsync(path, content);
        }

        private string RunsRoot => Path.Combine(_tempRoot, "runs");

        [TestMethod]
        public async Task RunAsync_ReferenceTestsExitNonZero_FailsCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(refSource, "cmd /c exit 1", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
        }

        [TestMethod]
        [Timeout(15000)]
        public async Task RunAsync_SubprocessFloodsStdout_DoesNotDeadlock()
        {
            // Regression for the WaitForExit-without-draining deadlock:
            // RedirectStandardOutput=true + pipe-buffer-full (~4 KB on Windows) +
            // WaitForExit with no drain = hang. The runner must drain stdout +
            // stderr in parallel with the wait.
            //
            // We pick a Command that emits substantially more than 4 KB of stdout
            // and then exits 0. Without the drain, this test would hit the [Timeout]
            // deadline. With the drain, it completes in well under a second.
            // AB#818: the command used to be a `cmd /c for /L %i in (...) do @echo`
            // loop; the reference-tests policy now refuses `%`, `(`, `)` and `@`, so
            // the same ~80 KB is produced by typing a mirrored file instead.
            // AB#863: the listing (`<command> --list-tests`) is what floods now: cmd types
            // the file, then exits 1 on the unknown "--list-tests", which fails the check.
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);

            // Emit ~80 KB of stdout (1000 lines × ~80 chars each). Well past the
            // ~4 KB pipe buffer threshold that triggers the deadlock without the fix.
            var floodLines = Enumerable.Range(1, 1000).Select(i => $"line {i} AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
            await File.WriteAllLinesAsync(Path.Combine(refSource, "flood.txt"), floodLines);
            var floodCommand = @"cmd /c type tests\flood.txt";

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "flood stdout, exit 0",
                    new ReferenceTestsCheck(refSource, floodCommand, 0)),
            ]);
            await JournalRunStartAsync(contract, []);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            StringAssert.Contains(result[0].Reason, "listing exited 1", "the flooding listing must finish, not deadlock");
        }

        [TestMethod]
        public async Task RunAsync_MixedCriteria_PreservesNonReferenceResults()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("tests-untouched", "tests not modified", new FileUnchangedCheck("tests/**")),
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("tests-untouched", CriterionStatus.Pass),
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(2, result.Count);
            var byId = result.ToDictionary(r => r.CriterionId);
            Assert.AreEqual(CriterionStatus.Pass, byId["tests-untouched"].Status, "Non-reference criterion preserved");
            Assert.AreEqual(CriterionStatus.Fail, byId["ref-tests"].Status, "Reference criterion overridden by runner result (AB#863: `cmd /c exit 0` runs no test)");
        }

        // AB#818: a contract naming a source outside every holdout root (an attacker's
        // fixture pointing at ~/.ssh) fails the criterion before anything is copied.
        [TestMethod]
        public async Task RunAsync_SourceOutsideHoldoutRoots_FailsWithoutCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var holdout = Path.Combine(_tempRoot, "holdout");
            Directory.CreateDirectory(holdout);
            var secrets = Path.Combine(_tempRoot, ".ssh");
            Directory.CreateDirectory(secrets);
            await File.WriteAllTextAsync(Path.Combine(secrets, "id_ed25519"), "secret");
            var sut = RunnerFor(holdoutRoots: [holdout], allowedCommands: ["cmd /c"]);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(secrets, "cmd /c exit 0", 0)),
            ]);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsFalse(File.Exists(Path.Combine(workingDir, "tests", "id_ed25519")), "a refused source must not be copied");
        }

        // A command that is not allowlisted never starts: `cmd /c exit 0` would
        // report Pass if it ran, so Fail proves refusal happened before Process.Start.
        [TestMethod]
        public async Task RunAsync_CommandNotAllowlisted_FailsBeforeStartingOrCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var sut = RunnerFor(holdoutRoots: [_tempRoot], allowedCommands: []);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsFalse(File.Exists(Path.Combine(workingDir, "tests", "marker.txt")), "a refused command must not mirror the source either");
        }

        // No holdout roots configured (and the parameterless ctor): fail closed.
        [TestMethod]
        public async Task RunAsync_NoHoldoutRootsConfigured_FailsWithoutCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var sut = new ReferenceTestsRunner();
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "dotnet test", 0)),
            ]);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsFalse(Directory.Exists(Path.Combine(workingDir, "tests")), "nothing is mirrored when reference tests are disabled");
        }

        // A junction inside an admitted source is skipped, not followed, so it cannot
        // pull a directory from outside the holdout root into the working dir.
        [TestMethod]
        public async Task RunAsync_JunctionInsideSource_IsNotFollowed()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var holdout = Path.Combine(_tempRoot, "holdout");
            var refSource = Path.Combine(holdout, "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var outside = Path.Combine(_tempRoot, "outside");
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "id_ed25519"), "secret");
            CreateDirectoryLinkOrInconclusive(Path.Combine(refSource, "linked"), outside);
            var sut = RunnerFor(holdoutRoots: [holdout], allowedCommands: ["cmd /c"]);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);
            await JournalRunStartAsync(contract, []);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual("0 reference tests were discovered", result[0].Reason, "the mirror completed; `cmd /c exit 0` then runs no test (AB#863)");
            Assert.IsTrue(File.Exists(Path.Combine(workingDir, "tests", "marker.txt")));
            Assert.IsFalse(File.Exists(Path.Combine(workingDir, "tests", "linked", "id_ed25519")), "a junction inside the source must not be followed");
        }

        // A tests/ junction in the working dir pointing outside it is not written through.
        [TestMethod]
        public async Task RunAsync_TestsDirJunctionOutsideWorkingDir_FailsWithoutCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var elsewhere = Path.Combine(_tempRoot, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            CreateDirectoryLinkOrInconclusive(Path.Combine(workingDir, "tests"), elsewhere);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);
            await JournalRunStartAsync(contract, []);

            // Capture
            var result = await _sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsNull(result[0].Reason, "the mirror refused it, before any listing or run");
            Assert.IsFalse(File.Exists(Path.Combine(elsewhere, "marker.txt")), "the mirror must not write through a junction leaving the working dir");
        }

        // A target file that is a symlink out of the working dir is not written through.
        [TestMethod]
        public async Task RunAsync_TargetFileSymlinkOutsideWorkingDir_FailsWithoutWritingThrough()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(Path.Combine(workingDir, "tests"));
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "reference");
            var victim = Path.Combine(_tempRoot, "victim.txt");
            await File.WriteAllTextAsync(victim, "original");
            try
            {
                File.CreateSymbolicLink(Path.Combine(workingDir, "tests", "marker.txt"), victim);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Assert.Inconclusive($"file symlink could not be created here: {ex.GetType().Name}");
            }

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);
            await JournalRunStartAsync(contract, []);

            // Capture
            var result = await _sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsNull(result[0].Reason, "the mirror refused it, before any listing or run");
            Assert.AreEqual("original", await File.ReadAllTextAsync(victim));
        }

        // AB#863: the runner reads the run-start capture from the run store under RunsRoot.
        private ReferenceTestsRunner RunnerFor(IEnumerable<string> holdoutRoots, IEnumerable<string> allowedCommands, IProcessLauncher launcher = null)
            => new(
                new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [.. holdoutRoots], AllowedCommands = [.. allowedCommands] })),
                Options.Create(new ContractCompilerOptions()),
                NullLogger<ReferenceTestsRunner>.Instance,
                launcher: launcher,
                runStore: new RunStore(RunsRoot));

        // Symbolic links need Developer Mode/admin on Windows; a directory junction does
        // not, so fall back to `mklink /J` (as WorkingDirPolicyTests does). Inconclusive
        // (never a silent pass) when neither can be created here.
        private void CreateDirectoryLinkOrInconclusive(string link, string target)
        {
            _links.Add(link);
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
                }

                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(psi);
                process.WaitForExit();
            }

            if (new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here.");
            }
        }

        private static ExecutionContract MinimalContract(string workingDir, IReadOnlyList<SuccessCriterion> successCriteria)
        {
            var emptyObj = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionContract(
                ContractId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ParentContractId: null,
                Goal: "test",
                Environment: new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
                SuccessCriteria: successCriteria,
                FailureConditions: [],
                VerificationRules: [],
                AllowedActions: [],
                ForbiddenActions: [],
                ObservationSchema: emptyObj,
                MaxSteps: 1,
                Timeout: new Duration(TimeSpan.FromMinutes(1)),
                TokenBudget: 1000,
                CostBudget: new Money("USD", "0"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }
    }
}
