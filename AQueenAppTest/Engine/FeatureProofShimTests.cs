using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#890 (ADR-0025 D1): one scripted "Add a feature" run whose new tests call APIs the run
    // adds, so they do not compile on the run-start code and the red half runs on the shim. Real
    // dotnet on the SampleProject fixture, graded once, then resumed. A real test of a new method,
    // a void method, an expression-bodied property and an async method is red on the shim, green
    // at the end and covers its change; Assert.True(true) in the same file passes on the shim; a
    // test of a new constant passes there too and executes no changed line.
    [TestClass]
    public class FeatureProofShimScenarioTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.ShimTests\"";

        private static string _root;
        private static AntRunResult _result;
        private static FeatureProofRecord _proof;
        private static int _proofEventsAfterFirst;
        private static int _proofEventsAfterResume;
        private static FeatureProofScenario.CountingLauncher _resumeLauncher;
        private static (int Step, string Kind)[] _journaled;
        private static (int Step, string Kind)[] _journaledAfterResume;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab890-shim-{Guid.NewGuid():N}");
            var workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
            var contract = FeatureProofScenario.FeatureContract(workingDir, Filter, "c-twice", "c-void", "c-prop", "c-async", "c-taut", "c-const");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new[]
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/ShimTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class ShimTests\n{\n"
                        + "    [Fact]\n    public void Twice_Three_IsSix() => Assert.Equal(6, Calculator.Twice(3));\n\n"
                        + "    [Fact]\n    public void Record_AddsToTheLog()\n    {\n        var log = new List<int>();\n        Calculator.Record(log, 3);\n        Assert.Single(log);\n    }\n\n"
                        + "    [Fact]\n    public void Name_IsCalc() => Assert.Equal(\"calc\", Calculator.Name);\n\n"
                        + "    [Fact]\n    public async Task TwiceAsync_Three_IsSix() => Assert.Equal(6, await Calculator.TwiceAsync(3));\n\n"
                        + "    [Fact]\n    public void Tautology() => Assert.True(true);\n\n"
                        + "    [Fact]\n    public void Max_Is100() => Assert.Equal(100, Calculator.Max);\n}\n",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Clamp(int x) => x;",
                    ["newString"] = "public static int Clamp(int x) => x;\n\n"
                        + "    public const int Max = 100;\n\n"
                        + "    public static string Name => \"calc\";\n\n"
                        + "    public static int Twice(int x) => Add(x, x);\n\n"
                        + "    public static void Record(List<int> log, int x) => log.Add(x);\n\n"
                        + "    public static async Task<int> TwiceAsync(int x)\n    {\n        await Task.Yield();\n        return Twice(x);\n    }",
                }),
                FeatureProofScenario.MapTests(
                    ("c-twice", "SampleProject.Tests.ShimTests.Twice_Three_IsSix"),
                    ("c-void", "SampleProject.Tests.ShimTests.Record_AddsToTheLog"),
                    ("c-prop", "SampleProject.Tests.ShimTests.Name_IsCalc"),
                    ("c-async", "SampleProject.Tests.ShimTests.TwiceAsync_Three_IsSix"),
                    ("c-taut", "SampleProject.Tests.ShimTests.Tautology"),
                    ("c-const", "SampleProject.Tests.ShimTests.Max_Is100")),
            };

            _result = await FeatureProofScenario.Ant(runStore, new FeatureProofScenario.CountingLauncher(), script).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            _proofEventsAfterFirst = await FeatureProofScenario.ProofEventsAsync(runStore, contract.RunId).ConfigureAwait(false);
            _journaled = await FeatureProofScenario.ProofJournalAsync(runStore, contract.RunId).ConfigureAwait(false);
            _proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);

            _resumeLauncher = new FeatureProofScenario.CountingLauncher();
            await FeatureProofScenario.Ant(runStore, _resumeLauncher, script).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            _proofEventsAfterResume = await FeatureProofScenario.ProofEventsAsync(runStore, contract.RunId).ConfigureAwait(false);
            _journaledAfterResume = await FeatureProofScenario.ProofJournalAsync(runStore, contract.RunId).ConfigureAwait(false);
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public void TheShimWasBuilt_AndEveryRedHalfRanThere()
        {
            Assert.AreEqual(OutcomeResult.Success, _result.Result, FeatureProofScenario.Describe(_result));
            Assert.IsNotNull(_proof, FeatureProofScenario.Describe(_result));
            Assert.AreEqual(ShimStatus.Built, _proof.Shim);
            Assert.AreEqual(0, _proof.ShimBuildFailures);
            Assert.IsTrue(_proof.Tests.All(t => t.Method == ProofMethod.Shim), "method shim for every test");
        }

        [TestMethod]
        [DataRow("c-twice", DisplayName = "a new method")]
        [DataRow("c-void", DisplayName = "a void method, neutralised to do nothing")]
        [DataRow("c-prop", DisplayName = "an expression-bodied property")]
        [DataRow("c-async", DisplayName = "an async Task<T> method")]
        public void ARealTestOfTheNewApi_IsRedOnTheShim_GreenAtTheEnd_AndCoversTheChange(string criterion)
        {
            var test = Test(criterion);
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.IsTrue(test.CoveredChangedLines >= 1, test.CoverageDetail);
            Assert.IsTrue(test.CoveredLineSamples.All(s => s.StartsWith("src/Calculator.cs:", StringComparison.Ordinal)), string.Join(", ", test.CoveredLineSamples));
            Assert.AreEqual(CriterionStatus.Pass, Criterion(criterion).Status, Criterion(criterion).Reason);
        }

        [TestMethod]
        public void ATautologyInTheSameFile_IsNotRedOnTheShim()
        {
            Assert.AreEqual(RedResult.NotRed, Test("c-taut").Red);
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-taut").Status);
            StringAssert.Contains(Criterion("c-taut").Reason, "already passes on the shim of the change");
        }

        // A constant is a declaration: the shim keeps it, and it holds no executable line.
        [TestMethod]
        public void ATestOfANewConstant_ExecutesNoChangedLine_SoUnproven()
        {
            var test = Test("c-const");
            Assert.AreEqual(GreenResult.Passed, test.Green);
            Assert.AreEqual(RedResult.NotRed, test.Red, test.RedDetail);
            Assert.AreEqual(0, test.CoveredChangedLines);
            StringAssert.StartsWith(test.CoverageDetail, "doesn't run your change");
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-const").Status);
        }

        [TestMethod]
        public void TheProofIsOneLedgerEvent_AndAResumeReplaysIt_WithoutRunningOrAppending()
        {
            Assert.AreEqual(1, _proofEventsAfterFirst);
            Assert.AreEqual(1, _journaled.Length);
            Assert.AreEqual(_journaled[0].Kind, _proof.JournalKind);
            Assert.AreEqual(1, _proofEventsAfterResume, "the resume appended no second proof event");
            CollectionAssert.AreEqual(_journaled, _journaledAfterResume, "nothing journaled on the resume");
            Assert.AreEqual(0, _resumeLauncher.SingleTestLaunches, "no build, test or coverage run in a proof copy on the resume");
        }

        private static CriterionResult Criterion(string id) => _result.SuccessCriteria.Single(c => c.CriterionId == id);

        private static MappedTestProof Test(string criterion) => _proof.Tests.Single(t => t.CriterionId == criterion);
    }

    // AB#890: what the shim cannot neutralise, or a shim that does not build, leaves the
    // criterion unproven with the specific reason; never proven by fallback. AB#910: a test project
    // without coverlet.collector is still measured, by the built-in .NET coverage collector.
    // Real dotnet, one run per case.
    [TestClass]
    public class FeatureProofShimDegradeTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.NewTests\"";

        private string _root;
        private string _workingDir;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab890-degrade-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task ARecordShapeChange_LeavesTheRedHalfUnavailable_WithTheReason()
        {
            // Arrange
            var start = FeatureProofScenario.StartCalculator + "\npublic sealed record Range(int Low, int High);\n";

            // Act
            var (result, test, proof) = await RunAsync(
                start,
                "public sealed record Range(int Low, int High);",
                "public sealed record Range(int Low, int High, int Step = 1);",
                "public static int Clamp(int x) => x;",
                "public static int Clamp(int x) => x;\n\n    public static int Width(Range r) => r.High - r.Low;",
                "Assert.Equal(5, Calculator.Width(new Range(0, 5)))").ConfigureAwait(false);

            // Assert
            AssertShimUnavailable(result, test, proof, "the declaration of 'type Range' changed");
        }

        [TestMethod]
        public async Task AStaticConstructor_LeavesTheRedHalfUnavailable_WithTheReason()
        {
            var (result, test, proof) = await RunAsync(
                FeatureProofScenario.StartCalculator,
                "public static int Clamp(int x) => x;",
                "public static int Clamp(int x) => x;\n\n    public static int Seed { get; private set; }\n\n    static Calculator() { Seed = 7; }\n\n    public static int Seeded(int x) => x + Seed;",
                null,
                null,
                "Assert.Equal(8, Calculator.Seeded(1))").ConfigureAwait(false);

            AssertShimUnavailable(result, test, proof, "is a static constructor");
        }

        // The fixture's build treats an unused field (CS0169) as an error from the start; the shim
        // empties Next, so the field only it used is never used and the shim does not build.
        [TestMethod]
        public async Task AShimThatDoesNotBuild_IsCounted_AndLeavesTheCriterionUnproven()
        {
            // Arrange
            var project = Path.Combine(_workingDir, "SampleProject.csproj");
            await File.WriteAllTextAsync(project, (await File.ReadAllTextAsync(project).ConfigureAwait(false))
                .Replace("<IsTestProject>true</IsTestProject>", "<IsTestProject>true</IsTestProject>\n    <WarningsAsErrors>$(WarningsAsErrors);CS0169</WarningsAsErrors>", StringComparison.Ordinal)).ConfigureAwait(false);

            // Act
            var (result, test, proof) = await RunAsync(
                FeatureProofScenario.StartCalculator,
                "public static int Clamp(int x) => x;",
                "public static int Clamp(int x) => x;\n\n    private static int _calls;\n\n    public static int Next() => ++_calls;",
                null,
                null,
                "Assert.Equal(1, Calculator.Next())").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(ProofMethod.Shim, test.Method);
            Assert.AreEqual(RedResult.Unavailable, test.Red, test.RedDetail);
            StringAssert.StartsWith(test.RedDetail, FeatureProof.ShimNotBuiltPrefix);
            StringAssert.Contains(test.RedDetail, "error CS0169");
            Assert.AreEqual(ShimStatus.DidNotBuild, proof.Shim);
            Assert.AreEqual(1, proof.ShimBuildFailures);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c-new");
            Assert.AreEqual(CriterionStatus.Fail, criterion.Status);
            StringAssert.StartsWith(criterion.Reason, FeatureProof.UnprovenPrefix + FeatureProof.ShimNotBuiltPrefix);
        }

        // Round-1 critic: the shim puts the run-start body of a changed member back; when that body
        // does not compile in the new signature (a renamed parameter) the shim does not build, and
        // the reason names the member. Never a neutral body instead.
        [TestMethod]
        public async Task ARenamedParameter_LeavesTheShimUnbuilt_NamingTheMember()
        {
            var (result, test, proof) = await RunAsync(
                FeatureProofScenario.StartCalculator.Replace("public static int Clamp(int x) => x;", "public static int Clamp(int x) => x;\n\n    public static int Scale(int x) => x * 2;", StringComparison.Ordinal),
                "public static int Scale(int x) => x * 2;",
                "public static int Scale(int factor) => factor * 3;",
                "public static int Clamp(int x) => x;",
                "public static int Clamp(int x) => x;\n\n    public static int Twice(int x) => Add(x, x);",
                "Assert.Equal(6, Calculator.Twice(3))").ConfigureAwait(false);

            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(ProofMethod.Shim, test.Method);
            Assert.AreEqual(RedResult.Unavailable, test.Red, test.RedDetail);
            StringAssert.StartsWith(test.RedDetail, FeatureProof.ShimCouldNotRebuild + "Calculator.Scale()'s old behaviour in its new signature (CS0103");
            Assert.AreEqual(ShimStatus.DidNotBuild, proof.Shim);
            Assert.AreEqual(1, proof.ShimBuildFailures);
            Assert.AreEqual(CriterionStatus.Fail, result.SuccessCriteria.Single(c => c.CriterionId == "c-new").Status);
        }

        // AB#910: the test project does not reference coverlet.collector and the add-only run
        // cannot add it; the built-in collector Microsoft.NET.Test.Sdk brings measures the test.
        [TestMethod]
        public async Task CoverletAbsent_TheBuiltInCollectorMeasuresTheTest_AndTheCriterionIsProven()
        {
            // Arrange
            var project = Path.Combine(_workingDir, "SampleProject.csproj");
            var lines = await File.ReadAllLinesAsync(project).ConfigureAwait(false);
            await File.WriteAllLinesAsync(project, lines.Where(l => !l.Contains("coverlet.collector", StringComparison.Ordinal))).ConfigureAwait(false);

            // Act
            var (result, test, proof) = await RunAsync(
                FeatureProofScenario.StartCalculator,
                "public static int Clamp(int x) => x;",
                "public static int Clamp(int x) => Math.Min(100, Math.Max(0, x));",
                null,
                null,
                "Assert.Equal(100, Calculator.Clamp(150))").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(ProofMethod.OldCode, test.Method);
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.IsNull(test.CoverageDetail, test.CoverageDetail);
            Assert.IsTrue(test.CoveredChangedLines >= 1, test.CoverageDetail);
            Assert.IsTrue(test.CoveredLineSamples.All(s => s.StartsWith("src/Calculator.cs:", StringComparison.Ordinal)), string.Join(", ", test.CoveredLineSamples));
            Assert.AreEqual(ShimStatus.NotNeeded, proof.Shim);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c-new");
            Assert.AreEqual(CriterionStatus.Pass, criterion.Status, criterion.Reason);
        }

        // The red half is proven on the old code; neither collector writes a report (the launcher
        // drops the coverage runs' --collect), so coverage is unavailable and the criterion is not
        // proven.
        [TestMethod]
        public async Task NeitherCollectorWritesAReport_LeavesTheCriterionUnproven_WithTheReason()
        {
            // Arrange
            var launcher = new NoCoverageLauncher();

            // Act
            var (result, test, proof) = await RunAsync(
                FeatureProofScenario.StartCalculator,
                "public static int Clamp(int x) => x;",
                "public static int Clamp(int x) => Math.Min(100, Math.Max(0, x));",
                null,
                null,
                "Assert.Equal(100, Calculator.Clamp(150))",
                launcher).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, launcher.CoverageLaunches, "the coverlet run, then the built-in collector's");
            Assert.AreEqual(ProofMethod.OldCode, test.Method);
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(0, test.CoveredChangedLines);
            Assert.AreEqual(FeatureProof.CoverageUnavailablePrefix + SingleTestCoverage.NoReport, test.CoverageDetail);
            Assert.AreEqual(ShimStatus.NotNeeded, proof.Shim);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c-new");
            Assert.AreEqual(CriterionStatus.Fail, criterion.Status);
            StringAssert.StartsWith(criterion.Reason, "built, tests pass, coverage unavailable: " + SingleTestCoverage.NoReport);
        }

        private static void AssertShimUnavailable(AntRunResult result, MappedTestProof test, FeatureProofRecord proof, string why)
        {
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(ProofMethod.Shim, test.Method);
            Assert.AreEqual(RedResult.Unavailable, test.Red, test.RedDetail);
            StringAssert.StartsWith(test.RedDetail, FeatureProof.ShimUnavailablePrefix);
            StringAssert.Contains(test.RedDetail, why);
            Assert.AreEqual(ShimStatus.Unavailable, proof.Shim);
            Assert.AreEqual(0, proof.ShimBuildFailures);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c-new");
            Assert.AreEqual(CriterionStatus.Fail, criterion.Status);
            Assert.AreEqual(FeatureProof.UnprovenPrefix + test.RedDetail, criterion.Reason);
        }

        // One run: the start Calculator, up to two replace_in_file edits, a new test file with one
        // test (assertion) mapped to c-new.
        private async Task<(AntRunResult Result, MappedTestProof Test, FeatureProofRecord Proof)> RunAsync(
            string startCalculator, string old1, string new1, string old2, string new2, string assertion, IProcessLauncher launcher = null)
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), startCalculator).ConfigureAwait(false);
            var contract = FeatureProofScenario.FeatureContract(_workingDir, Filter, "c-new");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new List<ModelResponse>
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/NewTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class NewTests\n{\n    [Fact]\n    public void New() => " + assertion + ";\n}\n",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject { ["path"] = "src/Calculator.cs", ["oldString"] = old1, ["newString"] = new1 }),
            };
            if (old2 is not null)
            {
                script.Add(FeatureProofScenario.Tool("replace_in_file", new JsonObject { ["path"] = "src/Calculator.cs", ["oldString"] = old2, ["newString"] = new2 }));
            }
            script.Add(FeatureProofScenario.MapTests(("c-new", "SampleProject.Tests.NewTests.New")));

            var result = await FeatureProofScenario.Ant(runStore, launcher ?? new FeatureProofScenario.CountingLauncher(), [.. script]).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(proof, FeatureProofScenario.Describe(result));
            Assert.AreEqual(OutcomeResult.Success, result.Result, FeatureProofScenario.Describe(result));
            return (result, proof.Tests.Single(), proof);
        }

        // Real dotnet, except that a coverage run's collector (its trailing --collect and run
        // settings) is dropped, so the test runs and reports but no collector writes a report.
        private sealed class NoCoverageLauncher : IProcessLauncher
        {
            private const string Collect = " --collect \"";

            public int CoverageLaunches { get; private set; }

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                var at = launch.Arguments?.IndexOf(Collect, StringComparison.Ordinal) ?? -1;
                if (at >= 0)
                {
                    CoverageLaunches++;
                    launch = launch with { Arguments = launch.Arguments[..at] };
                }
                return ProcessLauncher.Shared.RunAsync(launch, ct);
            }
        }
    }

    // AB#890 round-1 critic: the shim is the run-start behaviour plus the new API surface. A
    // changed member gets its run-start body back, so a new test of what it already did passes
    // there (NotRed) instead of being proven; a test of what the change added is still proven.
    // One run on the SampleProject fixture (real dotnet): Clamp already capped at 100 and the run
    // also floors it at 0; an existing constructor gets one more assignment; Total gets a discount
    // code parameter (ADR-0025 FB2's shape) whose old body still compiles. A sibling test whose
    // name extends a mapped one does not spoil that test's coverage.
    [TestClass]
    public class FeatureProofShimOldBehaviourTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.OldBehaviourTests\"";

        private const string Start =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n"
            + "    public static int Add(int x, int y) => x + y;\n\n"
            + "    public static int Clamp(int x) => Math.Min(100, x);\n\n"
            + "    public static decimal Total(decimal subtotal) => subtotal;\n}\n\n"
            + "public sealed class Account\n{\n"
            + "    public Account(int id)\n    {\n        Id = id;\n    }\n\n"
            + "    public int Id { get; }\n}\n";

        private static string _root;
        private static AntRunResult _result;
        private static FeatureProofRecord _proof;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab890-old-{Guid.NewGuid():N}");
            var workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), Start).ConfigureAwait(false);
            var contract = FeatureProofScenario.FeatureContract(workingDir, Filter, "c-clamp", "c-floor", "c-id", "c-label", "c-discount", "c-nocode");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new[]
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/OldBehaviourTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class OldBehaviourTests\n{\n"
                        + "    [Fact]\n    public void Clamp_150_Is100() => Assert.Equal(100, Calculator.Clamp(150));\n\n"
                        + "    [Fact]\n    public void Clamp_Minus5_Is0() => Assert.Equal(0, Calculator.Clamp(-5));\n\n"
                        + "    [Fact]\n    public void Account_KeepsItsId() => Assert.Equal(7, new Account(7).Id);\n\n"
                        + "    [Fact]\n    public void Account_HasALabel() => Assert.Equal(\"acct-7\", new Account(7).Label);\n\n"
                        + "    [Fact]\n    public void Total_Save10_Is90() => Assert.Equal(90m, Calculator.Total(100m, \"SAVE10\"));\n\n"
                        + "    [Fact]\n    public void Total_Save10_Is90_ForTwo() => Assert.Equal(180m, Calculator.Total(200m, \"SAVE10\"));\n\n"
                        + "    [Fact]\n    public void Total_NoCode_IsTheSubtotal() => Assert.Equal(100m, Calculator.Total(100m));\n}\n",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Clamp(int x) => Math.Min(100, x);",
                    ["newString"] = "public static int Clamp(int x) => Math.Min(100, Math.Max(0, x));",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static decimal Total(decimal subtotal) => subtotal;",
                    ["newString"] = "public static decimal Total(decimal subtotal, string code = \"\") => code == \"SAVE10\" ? subtotal * 0.9m : subtotal;",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "        Id = id;\n    }\n\n    public int Id { get; }",
                    ["newString"] = "        Id = id;\n        Label = \"acct-\" + id;\n    }\n\n    public int Id { get; }\n\n    public string? Label { get; }",
                }),
                FeatureProofScenario.MapTests(
                    ("c-clamp", "SampleProject.Tests.OldBehaviourTests.Clamp_150_Is100"),
                    ("c-floor", "SampleProject.Tests.OldBehaviourTests.Clamp_Minus5_Is0"),
                    ("c-id", "SampleProject.Tests.OldBehaviourTests.Account_KeepsItsId"),
                    ("c-label", "SampleProject.Tests.OldBehaviourTests.Account_HasALabel"),
                    ("c-discount", "SampleProject.Tests.OldBehaviourTests.Total_Save10_Is90"),
                    ("c-nocode", "SampleProject.Tests.OldBehaviourTests.Total_NoCode_IsTheSubtotal")),
            };

            _result = await FeatureProofScenario.Ant(runStore, new FeatureProofScenario.CountingLauncher(), script).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            _proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public void TheShimWasBuilt()
        {
            Assert.AreEqual(OutcomeResult.Success, _result.Result, FeatureProofScenario.Describe(_result));
            Assert.IsNotNull(_proof, FeatureProofScenario.Describe(_result));
            Assert.AreEqual(ShimStatus.Built, _proof.Shim, string.Join("; ", _proof.Tests.Select(t => t.RedDetail)));
        }

        // Repro 1: Clamp(150) was already 100 before the change.
        [TestMethod]
        [DataRow("c-clamp", DisplayName = "Clamp(150) is 100: the old cap")]
        [DataRow("c-id", DisplayName = "an old constructor assignment")]
        [DataRow("c-nocode", DisplayName = "Total without a code: the old body")]
        public void ATestOfWhatTheChangedMemberAlreadyDid_IsNotRedOnTheShim_SoUnproven(string criterion)
        {
            var test = Test(criterion);
            Assert.AreEqual(ProofMethod.Shim, test.Method);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(RedResult.NotRed, test.Red, test.RedDetail);
            Assert.AreEqual(CriterionStatus.Fail, Criterion(criterion).Status);
            StringAssert.Contains(Criterion(criterion).Reason, "already passes on the shim of the change");
        }

        [TestMethod]
        [DataRow("c-floor", DisplayName = "the new floor at 0")]
        [DataRow("c-label", DisplayName = "the constructor's new assignment")]
        [DataRow("c-discount", DisplayName = "the new discount code (FB2)")]
        public void ATestOfWhatTheChangeAdded_IsProvenOnTheShim(string criterion)
        {
            var test = Test(criterion);
            Assert.AreEqual(ProofMethod.Shim, test.Method);
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.IsTrue(test.CoveredChangedLines >= 1, test.CoverageDetail);
            Assert.AreEqual(CriterionStatus.Pass, Criterion(criterion).Status, Criterion(criterion).Reason);
        }

        // Total_Save10_Is90_ForTwo extends Total_Save10_Is90's name; the coverage run of the
        // mapped test filters by its exact name, so the sibling does not run with it.
        [TestMethod]
        public void ASiblingWhoseNameExtendsTheMappedOne_DoesNotSpoilItsCoverage()
        {
            var test = Test("c-discount");
            Assert.IsNull(test.CoverageDetail, test.CoverageDetail);
            Assert.AreEqual(1, test.CoveredChangedLines);
        }

        private static CriterionResult Criterion(string id) => _result.SuccessCriteria.Single(c => c.CriterionId == id);

        private static MappedTestProof Test(string criterion) => _proof.Tests.Single(t => t.CriterionId == criterion);
    }

    // AB#890 round-2 critic: an added override takes over calls the run-start code dispatched to
    // the base member, so its shim body delegates to base. Invoice.Total() is virtual and
    // DiscountedInvoice had no override; the run adds one plus ApplyCode. NoCode_TotalIsSum
    // passes on the shim (base.Total()), so it is NotRed and unproven, not proven by an emptied
    // Total. The discount test is still red there (ApplyCode is new and emptied) and proven. An
    // added Total(subtotal, code) overload of another arity (ADR FB2's shape) cannot capture old
    // Total(subtotal) calls, so it is neutralised and its test proven. One real-dotnet run.
    [TestClass]
    public class FeatureProofShimDispatchTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.DispatchTests\"";

        private const string Start =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n"
            + "    public static int Add(int x, int y) => x + y;\n\n"
            + "    public static decimal Total(decimal subtotal) => subtotal;\n}\n\n"
            + "public class Invoice\n{\n"
            + "    public decimal[] Lines { get; init; } = [];\n\n"
            + "    public virtual decimal Total() => Lines.Sum();\n}\n\n"
            + "public class DiscountedInvoice : Invoice\n{\n"
            + "    public string? Code { get; private set; }\n}\n";

        private static string _root;
        private static AntRunResult _result;
        private static FeatureProofRecord _proof;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab890-dispatch-{Guid.NewGuid():N}");
            var workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), Start).ConfigureAwait(false);
            var contract = FeatureProofScenario.FeatureContract(workingDir, Filter, "c-nocode", "c-discount", "c-fb2");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new[]
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/DispatchTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class DispatchTests\n{\n"
                        + "    [Fact]\n    public void NoCode_TotalIsSum() => Assert.Equal(30m, new DiscountedInvoice { Lines = [10m, 20m] }.Total());\n\n"
                        + "    [Fact]\n    public void Code_TakesTenPercentOff()\n    {\n        var invoice = new DiscountedInvoice { Lines = [10m, 20m] };\n        invoice.ApplyCode(\"SAVE10\");\n        Assert.Equal(27m, invoice.Total());\n    }\n\n"
                        + "    [Fact]\n    public void Total_Save10_Is90() => Assert.Equal(90m, Calculator.Total(100m, \"SAVE10\"));\n}\n",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "    public string? Code { get; private set; }\n",
                    ["newString"] = "    public string? Code { get; private set; }\n\n"
                        + "    public override decimal Total() => Code is null ? base.Total() : base.Total() * 0.9m;\n\n"
                        + "    public void ApplyCode(string code) => Code = code;\n",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "    public static decimal Total(decimal subtotal) => subtotal;\n",
                    ["newString"] = "    public static decimal Total(decimal subtotal) => subtotal;\n\n"
                        + "    public static decimal Total(decimal subtotal, string code) => code == \"SAVE10\" ? subtotal * 0.9m : subtotal;\n",
                }),
                FeatureProofScenario.MapTests(
                    ("c-nocode", "SampleProject.Tests.DispatchTests.NoCode_TotalIsSum"),
                    ("c-discount", "SampleProject.Tests.DispatchTests.Code_TakesTenPercentOff"),
                    ("c-fb2", "SampleProject.Tests.DispatchTests.Total_Save10_Is90")),
            };

            _result = await FeatureProofScenario.Ant(runStore, new FeatureProofScenario.CountingLauncher(), script).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            _proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public void TheShimWasBuilt()
        {
            Assert.AreEqual(OutcomeResult.Success, _result.Result, FeatureProofScenario.Describe(_result));
            Assert.IsNotNull(_proof, FeatureProofScenario.Describe(_result));
            Assert.AreEqual(ShimStatus.Built, _proof.Shim, string.Join("; ", _proof.Tests.Select(t => t.RedDetail)));
        }

        // The critic's repro: NotRed after the base-delegate rewrite (unproven).
        [TestMethod]
        public void ATestOfWhatBaseDispatchAlreadyDid_IsNotRedOnTheShim_SoUnproven()
        {
            var test = Test("c-nocode");
            Assert.AreEqual(ProofMethod.Shim, test.Method);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(RedResult.NotRed, test.Red, test.RedDetail);
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-nocode").Status);
            StringAssert.Contains(Criterion("c-nocode").Reason, "already passes on the shim of the change");
        }

        [TestMethod]
        [DataRow("c-discount", DisplayName = "the new discount through the override")]
        [DataRow("c-fb2", DisplayName = "a new overload of another arity (FB2)")]
        public void ATestOfWhatTheChangeAdded_IsProven(string criterion)
        {
            var test = Test(criterion);
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.IsTrue(test.CoveredChangedLines >= 1, test.CoverageDetail);
            Assert.AreEqual(CriterionStatus.Pass, Criterion(criterion).Status, Criterion(criterion).Reason);
        }

        private static CriterionResult Criterion(string id) => _result.SuccessCriteria.Single(c => c.CriterionId == id);

        private static MappedTestProof Test(string criterion) => _proof.Tests.Single(t => t.CriterionId == criterion);
    }
}
