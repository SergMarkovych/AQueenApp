using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#875 (ADR-0025 AD-3): a test is red only when its framework reports an assertion failure
    // for it. The messages are verbatim from real TRX files of xUnit 2.9.3, NUnit 4.3.2 and
    // MSTest 4.1.0 (an assertion that fails, and a test that throws InvalidOperationException).
    [TestClass]
    public class SingleTestRunClassificationTests
    {
        private string _dir;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-trx-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_dir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [DataRow("P.Tests.T.AssertFails", "P.Tests.T", "AssertFails", "Assert.Equal() Failure: Values differ\r\nExpected: 5\r\nActual:   2", "AssertionFailed", DisplayName = "xUnit Assert.Equal")]
        [DataRow("P.Tests.T.Fail", "P.Tests.T", "Fail", "custom", "AssertionFailed", DisplayName = "xUnit Assert.Fail")]
        [DataRow("P.Tests.T.Throws", "P.Tests.T", "Throws", "System.InvalidOperationException : boom", "ErrorFailed", DisplayName = "xUnit exception")]
        [DataRow("P.Tests.T.Nre", "P.Tests.T", "Nre", "System.NullReferenceException : Object reference not set to an instance of an object.", "ErrorFailed", DisplayName = "xUnit null reference")]
        [DataRow("AssertFails", "P.Tests.T", "AssertFails", "  Assert.That(2, Is.EqualTo(5))\r\n  Expected: 5\r\n  But was:  2\r\n", "AssertionFailed", DisplayName = "NUnit Assert.That")]
        [DataRow("Multiple", "P.Tests.T", "Multiple", "Multiple failures or warnings in test:\r\n  1)   Assert.That(1, Is.EqualTo(2))", "AssertionFailed", DisplayName = "NUnit Assert.Multiple")]
        [DataRow("Throws", "P.Tests.T", "Throws", "System.InvalidOperationException : boom", "ErrorFailed", DisplayName = "NUnit exception")]
        [DataRow("AssertFails", "P.Tests.T", "AssertFails", "Assert.AreEqual failed. Expected:<5>. Actual:<2>. 'expected' expression: '5', 'actual' expression: '2'.", "AssertionFailed", DisplayName = "MSTest Assert.AreEqual")]
        [DataRow("Fail", "P.Tests.T", "Fail", "Assert.Fail failed. custom", "AssertionFailed", DisplayName = "MSTest Assert.Fail")]
        [DataRow("Throws", "P.Tests.T", "Throws", "Test method P.Tests.T.Throws threw exception:\r\nSystem.InvalidOperationException: boom", "ErrorFailed", DisplayName = "MSTest exception")]
        [DataRow("P.Tests.T.Boom", "P.Tests.T", "Boom", "BoomException : custom type in the global namespace", "ErrorFailed", DisplayName = "global-namespace exception")]
        [DataRow("P.Tests.T.Empty", "P.Tests.T", "Empty", "", "ErrorFailed", DisplayName = "failed with no message")]
        public void FailedResult_IsAnAssertionOnlyWhenTheFrameworkSaysSo(string testName, string className, string method, string message, string expected)
        {
            // Arrange
            var trx = Trx(testName, className, method, "Failed", message);

            // Act
            var outcome = SingleTestRun.Read([trx], className + "." + method, 1);

            // Assert
            Assert.AreEqual(expected, outcome.Status.ToString(), outcome.Detail);
        }

        [TestMethod]
        public void PassedResult_IsAPass()
        {
            var outcome = SingleTestRun.Read([Trx("P.Tests.T.Taut", "P.Tests.T", "Taut", "Passed", null)], "P.Tests.T.Taut", 0);

            Assert.AreEqual(SingleTestStatus.Passed, outcome.Status);
        }

        [TestMethod]
        public void NoResultForTheId_IsNotRun()
        {
            var outcome = SingleTestRun.Read([Trx("P.Tests.T.Other", "P.Tests.T", "Other", "Failed", "Assert.Equal() Failure")], "P.Tests.T.Missing", 0);

            Assert.AreEqual(SingleTestStatus.NotRun, outcome.Status);
            Assert.AreEqual("no test with this name ran", outcome.Detail);
        }

        [TestMethod]
        public void NoTrxAtAll_IsNotRun_NamingTheExitCode()
        {
            var outcome = SingleTestRun.Read([], "P.Tests.T.Missing", 1);

            Assert.AreEqual(SingleTestStatus.NotRun, outcome.Status);
            StringAssert.Contains(outcome.Detail, "exit 1");
        }

        private string Trx(string testName, string className, string method, string outcome, string message)
        {
            var ns = (System.Xml.Linq.XNamespace)"http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var id = Guid.NewGuid().ToString();
            var result = new System.Xml.Linq.XElement(ns + "UnitTestResult",
                new System.Xml.Linq.XAttribute("testId", id),
                new System.Xml.Linq.XAttribute("testName", testName),
                new System.Xml.Linq.XAttribute("outcome", outcome));
            if (message is not null)
            {
                result.Add(new System.Xml.Linq.XElement(ns + "Output",
                    new System.Xml.Linq.XElement(ns + "ErrorInfo", new System.Xml.Linq.XElement(ns + "Message", message))));
            }

            var doc = new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement(ns + "TestRun",
                new System.Xml.Linq.XElement(ns + "Results", result),
                new System.Xml.Linq.XElement(ns + "TestDefinitions",
                    new System.Xml.Linq.XElement(ns + "UnitTest",
                        new System.Xml.Linq.XAttribute("id", id),
                        new System.Xml.Linq.XAttribute("name", method),
                        new System.Xml.Linq.XElement(ns + "TestMethod",
                            new System.Xml.Linq.XAttribute("className", className),
                            new System.Xml.Linq.XAttribute("name", method))))));
            var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".trx");
            doc.Save(path);
            return path;
        }
    }

    // AB#875: what the proof decides before it runs anything: a missing or invalid mapping and a
    // mapped test that was there at the start leave the criterion unproven with a plain reason.
    [TestClass]
    public class FeatureProofMappingTests
    {
        private string _root;
        private ExecutionContract _contract;
        private FeatureProof _proof;
        private RecordingLauncher _launcher;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-map-{Guid.NewGuid():N}");
            var workingDir = SampleProjectCopy.Create(_root);
            _contract = FeatureProofScenario.FeatureContract(workingDir, "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.FeatureTests\"", "c1", "c2");
            _launcher = new RecordingLauncher();
            _proof = new FeatureProof(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature), new RunStore(Path.Combine(_root, "runs")), _launcher);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public void ProvableCriteria_AreTheFeatureCriteria_NotTheOldSuiteCheck()
        {
            CollectionAssert.AreEqual(new[] { "c1", "c2" }, _proof.ProvableCriteria(_contract).Select(c => c.Id).ToArray());
        }

        [TestMethod]
        public void ProvableCriteria_WithoutFeatureCriteria_IsTheOldSuiteCheck()
        {
            var planned = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _contract.Environment.WorkingDir, Ulid.New());

            CollectionAssert.AreEqual(new[] { "tests-pass" }, _proof.ProvableCriteria(planned).Select(c => c.Id).ToArray());
        }

        [TestMethod]
        public async Task MissingMapping_LeavesEveryCriterionUnproven_AndRunsNothing()
        {
            var record = await _proof.ProveAsync(Request(null), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(record.MappingDeclared);
            Assert.IsTrue(record.Criteria.All(c => !c.Proven && c.Reason.Contains("map_tests was not called", StringComparison.Ordinal)), Describe(record));
            Assert.AreEqual(0, _launcher.Launches);
        }

        [TestMethod]
        public async Task UnknownCriterion_MakesTheMappingInvalid()
        {
            var record = await _proof.ProveAsync(Request(Mapping(("c1", "SampleProject.Tests.FeatureTests.A"), ("nope", "SampleProject.Tests.FeatureTests.B"))), CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(record.Criteria.All(c => !c.Proven), Describe(record));
            StringAssert.Contains(record.Criteria[0].Reason, "'nope' is not a criterion that needs tests in this task");
            Assert.AreEqual(0, _launcher.Launches);
        }

        [TestMethod]
        public async Task EmptyMappingForACriterion_LeavesItUnproven()
        {
            var record = await _proof.ProveAsync(Request(Mapping(("c1", "Not A Name"))), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("no new test was mapped to this criterion", record.Criteria.Single(c => c.CriterionId == "c2").Reason);
            StringAssert.Contains(record.Criteria.Single(c => c.CriterionId == "c1").Reason, "is not a test's full name");
            Assert.AreEqual(0, _launcher.Launches);
        }

        [TestMethod]
        public async Task ATestThatWasThereAtTheStart_DoesNotCount()
        {
            var record = await _proof.ProveAsync(
                Request(Mapping(("c1", "SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive"), ("c2", "SampleProject.Tests.CalculatorTests.Add_ZeroAndZero_ReturnsZero"))),
                CancellationToken.None).ConfigureAwait(false);

            StringAssert.Contains(record.Criteria[0].Reason, "was already there at the start; only new tests count");
            Assert.AreEqual(0, _launcher.Launches);
        }

        [TestMethod]
        public void Apply_FailsEachUnprovenCriterion_WithTheBuiltTestsPassReason()
        {
            var criteria = new List<CriterionResult> { new("c1", CriterionStatus.Pass), new("c2", CriterionStatus.Pass), new("tests-pass", CriterionStatus.Pass) };
            var record = new FeatureProofRecord { Criteria = [new CriterionProof("c1", true, null), new CriterionProof("c2", false, "why")] };

            var applied = FeatureProof.Apply(criteria, record);

            Assert.AreEqual(CriterionStatus.Pass, applied[0].Status);
            Assert.AreEqual(new CriterionResult("c2", CriterionStatus.Fail, "built, tests pass, red half unavailable: why"), applied[1]);
            Assert.AreEqual(CriterionStatus.Pass, applied[2].Status);
        }

        private FeatureProofRequest Request(TestMapping mapping)
            => new(
                _contract,
                mapping,
                new RunStartBaseline
                {
                    TestsListed = true,
                    TestIds = ["SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive", "SampleProject.Tests.CalculatorTests.Add_ZeroAndZero_ReturnsZero"],
                },
                null,
                [],
                new OldSuiteProof(true, 3, 3, null),
                TimeSpan.FromMinutes(1),
                new FeatureProofMemo(new TreeGeneration()));

        private static TestMapping Mapping(params (string Criterion, string Test)[] pairs)
            => new([.. pairs.Select(p => new CriterionTests(p.Criterion, [p.Test]))]);

        private static string Describe(FeatureProofRecord record) => JsonSerializer.Serialize(record);

        private sealed class RecordingLauncher : IProcessLauncher
        {
            public int Launches { get; private set; }

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                Launches++;
                return Task.FromResult(new ProcessOutcome(1, string.Empty, string.Empty));
            }
        }
    }

    // AB#875: one scripted "Add a feature" run on a real copy of the SampleProject fixture
    // (xUnit, real dotnet), graded once. Each mapped test is run alone: a real test of the change
    // is proven; Assert.True(true) in the SAME file is not red (ADR Probe 1, the per-id filter
    // tells them apart); a test that throws on the old code is error-red; a name that does not
    // exist did not run. A resume replays the proof and its ledger event, appending nothing.
    [TestClass]
    public class FeatureProofScenarioTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.FeatureTests\"";

        private static string _root;
        private static ExecutionContract _contract;
        private static AntRunResult _result;
        private static FeatureProofRecord _proofOnLedger;
        private static int _proofEventsAfterFirst;
        private static int _proofEventsAfterResume;
        private static FeatureProofScenario.CountingLauncher _resumeLauncher;
        private static (int Step, string Kind)[] _journaled;
        private static (int Step, string Kind)[] _journaledAfterResume;

        [ClassInitialize]
        public static async Task Run(TestContext context)
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-scenario-{Guid.NewGuid():N}");
            var workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
            _contract = FeatureProofScenario.FeatureContract(workingDir, Filter, "c-real", "c-tautology", "c-error", "c-missing");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new[]
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/FeatureTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class FeatureTests\n{\n"
                        + "    [Fact]\n    public void Clamp_Above100_Is100() => Assert.Equal(100, Calculator.Clamp(150));\n\n"
                        + "    [Fact]\n    public void Tautology() => Assert.True(true);\n\n"
                        + "    [Fact]\n    public void Parse_Five_IsFive() => Assert.Equal(5, Calculator.Parse(\"5\"));\n}\n",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Clamp(int x) => x;",
                    ["newString"] = "public static int Clamp(int x) => Math.Min(100, Math.Max(0, x));",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Parse(string s) => throw new NotSupportedException();",
                    ["newString"] = "public static int Parse(string s) => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture);",
                }),
                FeatureProofScenario.MapTests(
                    ("c-real", "SampleProject.Tests.FeatureTests.Clamp_Above100_Is100"),
                    ("c-tautology", "SampleProject.Tests.FeatureTests.Tautology"),
                    ("c-error", "SampleProject.Tests.FeatureTests.Parse_Five_IsFive"),
                    ("c-missing", "SampleProject.Tests.FeatureTests.DoesNotExist")),
            };

            _result = await FeatureProofScenario.Ant(runStore, new FeatureProofScenario.CountingLauncher(), script).RunAsync(_contract, null, CancellationToken.None).ConfigureAwait(false);
            _proofEventsAfterFirst = await FeatureProofScenario.ProofEventsAsync(runStore, _contract.RunId).ConfigureAwait(false);
            _journaled = await FeatureProofScenario.ProofJournalAsync(runStore, _contract.RunId).ConfigureAwait(false);
            _proofOnLedger = await runStore.ReadFeatureProofAsync(_contract.RunId, CancellationToken.None).ConfigureAwait(false);

            _resumeLauncher = new FeatureProofScenario.CountingLauncher();
            await FeatureProofScenario.Ant(runStore, _resumeLauncher, script).RunAsync(_contract, null, CancellationToken.None).ConfigureAwait(false);
            _proofEventsAfterResume = await FeatureProofScenario.ProofEventsAsync(runStore, _contract.RunId).ConfigureAwait(false);
            _journaledAfterResume = await FeatureProofScenario.ProofJournalAsync(runStore, _contract.RunId).ConfigureAwait(false);
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public void TheRunBuiltAndItsTestsPass()
        {
            Assert.AreEqual(OutcomeResult.Success, _result.Result, FeatureProofScenario.Describe(_result));
            Assert.AreEqual(CriterionStatus.Pass, Criterion("tests-pass").Status, Criterion("tests-pass").Reason);
        }

        [TestMethod]
        public void ARealFeatureTest_RedThenGreen_IsProven()
        {
            var test = Test("c-real");
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            StringAssert.Contains(test.RedDetail, "Assert.Equal() Failure");
            Assert.AreEqual(GreenResult.Passed, test.Green);
            Assert.AreEqual(ProofMethod.OldCode, test.Method);
            Assert.AreEqual(CriterionStatus.Pass, Criterion("c-real").Status);
        }

        [TestMethod]
        public void ATautologyInTheSameFile_IsNotRed_SoUnproven()
        {
            Assert.AreEqual(RedResult.NotRed, Test("c-tautology").Red);
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-tautology").Status);
            StringAssert.StartsWith(Criterion("c-tautology").Reason, "built, tests pass, red half unavailable: ");
            StringAssert.Contains(Criterion("c-tautology").Reason, "already passes on the code from before the change");
        }

        [TestMethod]
        public void ATestThatThrowsOnTheOldCode_IsErrorRed_SoUnproven()
        {
            var test = Test("c-error");
            Assert.AreEqual(RedResult.ErrorRed, test.Red, test.RedDetail);
            StringAssert.Contains(test.RedDetail, "System.NotSupportedException");
            Assert.AreEqual(GreenResult.Passed, test.Green);
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-error").Status);
            StringAssert.Contains(Criterion("c-error").Reason, "error-red");
        }

        [TestMethod]
        public void AMappedNameThatDoesNotExist_IsUnproven()
        {
            Assert.AreEqual(GreenResult.NotRun, Test("c-missing").Green);
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-missing").Status);
            StringAssert.Contains(Criterion("c-missing").Reason, "SampleProject.Tests.FeatureTests.DoesNotExist");
        }

        [TestMethod]
        public void TheProofIsOneLedgerEvent_WithTheOldSuiteAndFrozenFiles()
        {
            Assert.AreEqual(1, _proofEventsAfterFirst);
            Assert.IsNotNull(_proofOnLedger);
            Assert.IsTrue(_proofOnLedger.MappingDeclared);
            Assert.AreEqual(4, _proofOnLedger.Tests.Count);
            Assert.IsTrue(_proofOnLedger.OldSuite.Held, _proofOnLedger.OldSuite.Reason);
            Assert.AreEqual(3, _proofOnLedger.OldSuite.Passed, "the three CalculatorTests ran without the new file and passed");
            Assert.IsTrue(_proofOnLedger.FrozenFiles.Unchanged, _proofOnLedger.FrozenFiles.Reason);
            Assert.AreEqual(1, _journaled.Length);
            Assert.AreEqual("feature-proof dotnet test", _journaled[0].Kind);
            Assert.AreEqual(_journaled[0].Kind, _proofOnLedger.JournalKind);
        }

        [TestMethod]
        public void AResume_ReplaysTheProof_WithoutRunningOrAppendingIt()
        {
            Assert.AreEqual(1, _proofEventsAfterResume, "the resume appended no second proof event");
            CollectionAssert.AreEqual(_journaled, _journaledAfterResume, "nothing journaled on the resume");
            Assert.AreEqual(0, _resumeLauncher.SingleTestLaunches, "no test was run again on the resume");
        }

        private static CriterionResult Criterion(string id) => _result.SuccessCriteria.Single(c => c.CriterionId == id);

        private static MappedTestProof Test(string criterion) => _proofOnLedger.Tests.Single(t => t.CriterionId == criterion);
    }

    // AB#875: a test of an API the run adds does not compile on the run-start code, so the red
    // half is unavailable until the shim (AB#890); and a run that never maps its tests is
    // unproven. Real dotnet on the SampleProject fixture.
    [TestClass]
    public class FeatureProofUnavailableTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.TwiceTests\"";

        private string _root;
        private string _workingDir;

        [TestInitialize]
        public async Task Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-unavailable-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task NewTestsThatNeedTheNewCode_LeaveTheRedHalfUnavailable_WithTheShimReason()
        {
            var (result, proof) = await RunAsync(withMapping: true).ConfigureAwait(false);

            var test = proof.Tests.Single();
            Assert.AreEqual(RedResult.Unavailable, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c-twice");
            Assert.AreEqual(CriterionStatus.Fail, criterion.Status);
            Assert.AreEqual("built, tests pass, red half unavailable: new tests need the new code (shim not built yet, AB#890)", criterion.Reason);
        }

        [TestMethod]
        public async Task ARunThatNeverMapsItsTests_IsUnproven_AfterTheBoundedNudges()
        {
            var (result, proof) = await RunAsync(withMapping: false).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Success, result.Result);
            Assert.IsFalse(proof.MappingDeclared);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c-twice");
            Assert.AreEqual(CriterionStatus.Fail, criterion.Status);
            StringAssert.Contains(criterion.Reason, "map_tests was not called");
        }

        private async Task<(AntRunResult Result, FeatureProofRecord Proof)> RunAsync(bool withMapping)
        {
            var contract = FeatureProofScenario.FeatureContract(_workingDir, Filter, "c-twice");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new List<ModelResponse>
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/TwiceTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class TwiceTests\n{\n    [Fact]\n    public void Twice_Three_IsSix() => Assert.Equal(6, Calculator.Twice(3));\n}\n",
                }),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Clamp(int x) => x;",
                    ["newString"] = "public static int Clamp(int x) => x;\n\n    public static int Twice(int x) => Add(x, x);",
                }),
            };
            script.Add(withMapping ? FeatureProofScenario.MapTests(("c-twice", "SampleProject.Tests.TwiceTests.Twice_Three_IsSix")) : FeatureProofScenario.Prose());

            var result = await FeatureProofScenario.Ant(runStore, new FeatureProofScenario.CountingLauncher(), [.. script]).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(proof, FeatureProofScenario.Describe(result));
            return (result, proof);
        }
    }

    // AB#875: "Fix a bug", and "Add a feature" with the flag off, get no proof step: no map_tests
    // tool, no proof activity, no ledger event, and the golden prompts byte for byte.
    [TestClass]
    public class FeatureProofOffTests
    {
        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-off-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-off-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [DataRow(TaskKind.FixBug, true, DisplayName = "fix-bug, flag on")]
        [DataRow(TaskKind.FixBug, false, DisplayName = "fix-bug, flag off")]
        [DataRow(TaskKind.AddFeature, false, DisplayName = "add-feature, flag off")]
        public async Task NoProofStep_AndTheGoldenPrompts(TaskKind kind, bool enabled)
        {
            // Arrange
            var contract = IdeAntPromptGoldenTests.ScriptedRun.Contract(_workingDir, Ulid.New());
            var gateway = new IdeAntPromptGoldenTests.ScriptedRun.Gateway();
            var escalation = new IdeAntPromptGoldenTests.ScriptedRun.CapturingDelegate();
            var runStore = new RunStore(_runsRoot);
            var proof = new FeatureProof(FeatureTestEditPolicyTests.Policy(kind, enabled), runStore, ProcessLauncher.Shared);
            var ant = IdeAntPromptGoldenTests.ScriptedRun.Ant(gateway, runStore, escalation, IdeAntPromptGoldenTests.ScriptedRun.Prompts(TaskKind.FixBug, enabled), proof);

            // Act
            await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            IdeAntPromptGoldenTests.AssertGolden(contract, gateway, escalation);
            Assert.IsFalse(gateway.Main(1).Tools.Any(t => t.Name == MapTestsTool.Name), "no map_tests tool");
            Assert.AreEqual(0, await FeatureProofScenario.ProofEventsAsync(runStore, contract.RunId).ConfigureAwait(false));
            Assert.AreEqual(0, (await FeatureProofScenario.ProofJournalAsync(runStore, contract.RunId).ConfigureAwait(false)).Length);
        }
    }

    internal static class FeatureProofScenario
    {
        // Green at the start: Add works, Clamp and Parse are the old behaviour the feature changes.
        public const string StartCalculator =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n"
            + "    public static int Add(int x, int y) => x + y;\n\n"
            + "    public static int Clamp(int x) => x;\n\n"
            + "    public static int Parse(string s) => throw new NotSupportedException();\n}\n";

        // An add-only feature contract (flag on) with one feature criterion per id, all graded by
        // one shared filtered test command, plus the old-suite and frozen-files checks.
        public static ExecutionContract FeatureContract(string workingDir, string command, params string[] criterionIds)
        {
            var built = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).BuildContract(
                "add Clamp and Parse", workingDir, Ulid.New(), null,
                [.. criterionIds.Select(id => new SuccessCriterion(id, "the feature " + id, new ExitCodeCheck(command, 0)))]);
            return built with { MaxSteps = 10 };
        }

        public static IdeAnt Ant(RunStore runStore, IProcessLauncher launcher, ModelResponse[] script)
        {
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature);
            return new IdeAnt(
                new Mocks.FakeModelGateway(request => request.StepNumber <= script.Length ? script[request.StepNumber - 1] : Prose()),
                FeatureTestEditPolicyTests.Dispatcher(policy),
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                new Business.Run.StubRunInputAwaiter(),
                TimeSpan.FromMinutes(5),
                processLauncher: launcher,
                testEditPolicy: policy,
                featureProof: new FeatureProof(policy, runStore, launcher));
        }

        public static ModelResponse Tool(string name, JsonObject input) => new(
            Ulid.New(), "fake-model",
            [new ToolUseBlock("call-" + Guid.NewGuid().ToString("N"), name, JsonSerializer.SerializeToElement(input))],
            StopReason.ToolUse, new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")), 1, 1, 1);

        public static ModelResponse MapTests(params (string Criterion, string Test)[] pairs)
        {
            var criteria = new JsonArray();
            foreach (var (criterion, test) in pairs)
            {
                criteria.Add(new JsonObject { ["criterionId"] = criterion, ["tests"] = new JsonArray(test) });
            }
            return Tool(MapTestsTool.Name, new JsonObject { ["criteria"] = criteria });
        }

        public static ModelResponse Prose() => new(
            Ulid.New(), "fake-model", [new TextBlock("Done.")], StopReason.EndTurn,
            new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")), 1, 1, 1);

        public static async Task<int> ProofEventsAsync(RunStore runStore, Ulid runId)
            => (await runStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false))
                .Count(e => ControlPlaneLedger.IsControlPlane(e) && e.ObservedState.SchemaRef == ControlPlaneLedger.FeatureProof);

        public static async Task<(int Step, string Kind)[]> ProofJournalAsync(RunStore runStore, Ulid runId)
            => [.. (await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false))
                .Where(e => e.Kind.StartsWith(IdeAnt.FeatureProofKind, StringComparison.Ordinal))
                .Select(e => (e.StepNumber, e.Kind))];

        public static string Describe(AntRunResult result)
            => result.Result + " " + result.FailureHandling?.StopCondition + ": "
                + string.Join("; ", result.SuccessCriteria.Select(c => $"{c.CriterionId}={c.Status} {c.Reason}"));

        // The real launcher, counting the single-test runs (--filter FullyQualifiedName=<id>).
        internal sealed class CountingLauncher : IProcessLauncher
        {
            public int SingleTestLaunches { get; private set; }

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                if ((launch.Arguments ?? string.Empty).Contains("FullyQualifiedName=", StringComparison.Ordinal))
                {
                    SingleTestLaunches++;
                }
                return ProcessLauncher.Shared.RunAsync(launch, ct);
            }
        }
    }
}
