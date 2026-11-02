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
    // AB#875 (ADR-0025 AD-3): a test is red only on POSITIVE evidence of its framework's assertion
    // failure. Messages and stack shapes are from real TRX files of xUnit 2.9.3, NUnit 4.3.2 and
    // MSTest 4.1.0. xUnit and NUnit drop their own frames from the reported stack, so the evidence
    // there is a message with no "<type> : " prefix thrown from the test's own class; MSTest leaves
    // its Assert frame on top.
    [TestClass]
    public class SingleTestRunClassificationTests
    {
        private const string TestFrame = "   at P.Tests.T.M() in C:\\fixture\\T.cs:line 4\r\n   at System.Reflection.MethodBaseInvoker.InterpretedInvoke_Method(Object obj, IntPtr* args)";
        private const string NUnitFrame = "   at P.Tests.T.M() in C:\\fixture\\T.cs:line 6\r\n\n1)    at P.Tests.T.M() in C:\\fixture\\T.cs:line 6\r\n";
        private const string ProductionFrame = "   at Shop.Calculator.Parse(String s) in C:\\fixture\\Calculator.cs:line 9\r\n   at P.Tests.T.M() in C:\\fixture\\T.cs:line 4";
        private const string MSTestAssertFrame = "   at Microsoft.VisualStudio.TestTools.UnitTesting.Assert.ThrowAssertAreEqualFailed(Object expected, Object actual, String userMessage) in /_/src/TestFramework/TestFramework/Assertions/Assert.AreEqual.cs:line 665\r\n   at P.Tests.T.M() in C:\\fixture\\T.cs:line 5";
        private const string MSTestFailFrame = "   at Microsoft.VisualStudio.TestTools.UnitTesting.Assert.Fail(String message) in /_/src/TestFramework/TestFramework/Assertions/Assert.Fail.cs:line 25\r\n   at P.Tests.T.M() in C:\\fixture\\T.cs:line 9";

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
        [DataRow("Assert.Equal() Failure: Values differ\r\nExpected: 5\r\nActual:   2", TestFrame, "AssertionFailed", DisplayName = "xUnit Assert.Equal")]
        [DataRow("custom", TestFrame, "AssertionFailed", DisplayName = "xUnit Assert.Fail")]
        [DataRow("System.InvalidOperationException : boom", TestFrame, "ErrorFailed", DisplayName = "xUnit exception")]
        [DataRow("System.NullReferenceException : Object reference not set to an instance of an object.", TestFrame, "ErrorFailed", DisplayName = "xUnit null reference")]
        [DataRow("  Assert.That(2, Is.EqualTo(5))\r\n  Expected: 5\r\n  But was:  2\r\n", NUnitFrame, "AssertionFailed", DisplayName = "NUnit Assert.That")]
        [DataRow("Multiple failures or warnings in test:\r\n  1)   Assert.That(1, Is.EqualTo(2))", NUnitFrame, "AssertionFailed", DisplayName = "NUnit Assert.Multiple")]
        [DataRow("System.InvalidOperationException : boom", NUnitFrame, "ErrorFailed", DisplayName = "NUnit exception")]
        [DataRow("Assert.AreEqual failed. Expected:<5>. Actual:<2>. 'expected' expression: '5', 'actual' expression: '2'.", MSTestAssertFrame, "AssertionFailed", DisplayName = "MSTest Assert.AreEqual")]
        [DataRow("Assert.Fail failed. custom", MSTestFailFrame, "AssertionFailed", DisplayName = "MSTest Assert.Fail")]
        [DataRow("Test method P.Tests.T.M threw exception:\r\nSystem.InvalidOperationException: boom", TestFrame, "ErrorFailed", DisplayName = "MSTest exception")]
        [DataRow("Shop.NotFoundException`1[[Shop.Order, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null]] : order 7 not found", ProductionFrame, "ErrorFailed", DisplayName = "generic exception type")]
        [DataRow("Shop.NotFoundException`1[[Shop.Order, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null]] : order 7 not found", TestFrame, "ErrorFailed", DisplayName = "generic exception type thrown in the test")]
        [DataRow("Boom : custom type in the global namespace", TestFrame, "ErrorFailed", DisplayName = "global-namespace type")]
        [DataRow("Assert.Equal() Failure: Values differ", "", "ErrorFailed", DisplayName = "assertion message, empty stack")]
        [DataRow("Assert.Equal() Failure: Values differ", null, "ErrorFailed", DisplayName = "assertion message, no stack")]
        [DataRow("System.InvalidOperationException : Assert.Equal() Failure: Values differ", TestFrame, "ErrorFailed", DisplayName = "assertion-looking text, another exception")]
        [DataRow("Assert.Equal() Failure: Values differ", ProductionFrame, "ErrorFailed", DisplayName = "assertion-looking text thrown by the code under test")]
        [DataRow("Test method P.Tests.T.M threw exception:\r\nSystem.InvalidOperationException: Assert.AreEqual failed.", MSTestAssertFrame, "ErrorFailed", DisplayName = "MSTest assertion-looking text, another exception")]
        [DataRow("", TestFrame, "ErrorFailed", DisplayName = "failed with no message")]
        public void FailedResult_IsAnAssertionOnlyOnPositiveEvidence(string message, string stackTrace, string expected)
        {
            // Arrange
            var trx = Trx([("M", "M", "Failed", message, stackTrace)]);

            // Act
            var outcome = SingleTestRun.Read([trx], "P.Tests.T.M", 1);

            // Assert
            Assert.AreEqual(expected, outcome.Status.ToString(), outcome.Detail);
        }

        [TestMethod]
        public void PassedResult_IsAPass()
        {
            var outcome = SingleTestRun.Read([Trx([("P.Tests.T.Taut", "Taut", "Passed", null, null)])], "P.Tests.T.Taut", 0);

            Assert.AreEqual(SingleTestStatus.Passed, outcome.Status);
        }

        [TestMethod]
        public void NoResultForTheId_IsNotRun()
        {
            var outcome = SingleTestRun.Read([Trx([("P.Tests.T.Other", "Other", "Failed", "Assert.Equal() Failure", TestFrame)])], "P.Tests.T.Missing", 0);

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

        // A mapped name is a method: with FullyQualifiedName~ the run also holds a neighbour
        // (RowsMore), which is dropped; the method's rows are read together. Real NUnit 4.3.2 TRX
        // of [TestCase(1)][TestCase(2)] Rows(x) => Assert.That(x, Is.EqualTo(1)) and RowsMore(3).
        [TestMethod]
        public void NUnitTestCases_AreReadPerMethod_AndANeighbourIsDropped()
        {
            // Arrange
            var path = Path.Combine(_dir, "nunit-testcase.trx");
            File.WriteAllText(path, NUnitTestCaseTrx);

            // Act
            var rows = SingleTestRun.Read([path], "P.Tests.T.Rows", 1);
            var neighbour = SingleTestRun.Read([path], "P.Tests.T.RowsMore", 1);

            // Assert
            Assert.AreEqual(SingleTestStatus.PartlyFailed, rows.Status, rows.Detail);
            StringAssert.StartsWith(rows.Detail, "1 of its 2 cases failed an assertion: Assert.That(x, Is.EqualTo(1))");
            Assert.AreEqual(SingleTestStatus.Passed, neighbour.Status);
        }

        [TestMethod]
        public void EveryRowFailingAnAssertion_IsAssertionFailed()
        {
            var outcome = SingleTestRun.Read([Trx([("Rows(1)", "Rows(1)", "Failed", "  Assert.That(1, Is.EqualTo(5))", "   at P.Tests.T.Rows(Int32 x) in C:\\fixture\\T.cs:line 8"),
                ("Rows(2)", "Rows(2)", "Failed", "  Assert.That(2, Is.EqualTo(5))", "   at P.Tests.T.Rows(Int32 x) in C:\\fixture\\T.cs:line 8")])], "P.Tests.T.Rows", 1);

            Assert.AreEqual(SingleTestStatus.AssertionFailed, outcome.Status, outcome.Detail);
        }

        // A nested test class: the name says Outer+Inner, the stack says Outer.Inner (real xUnit
        // 2.9.3 TRX of Outer.Inner.Nested_Fails => Assert.Equal(5, 2)).
        [TestMethod]
        public void ANestedClassAssertion_IsAnAssertion()
        {
            var ns = (System.Xml.Linq.XNamespace)"http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var path = Path.Combine(_dir, "nested.trx");
            new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement(ns + "TestRun",
                new System.Xml.Linq.XElement(ns + "Results",
                    new System.Xml.Linq.XElement(ns + "UnitTestResult",
                        new System.Xml.Linq.XAttribute("testId", "13384d83-d00e-18fd-61f0-d3ad19252ae8"),
                        new System.Xml.Linq.XAttribute("testName", "P.Tests.Outer+Inner.Nested_Fails"),
                        new System.Xml.Linq.XAttribute("outcome", "Failed"),
                        new System.Xml.Linq.XElement(ns + "Output", new System.Xml.Linq.XElement(ns + "ErrorInfo",
                            new System.Xml.Linq.XElement(ns + "Message", "Assert.Equal() Failure: Values differ\r\nExpected: 5\r\nActual:   2"),
                            new System.Xml.Linq.XElement(ns + "StackTrace", "   at P.Tests.Outer.Inner.Nested_Fails() in C:\\fixture\\xu\\T.cs:line 6\r\n   at System.Reflection.MethodBaseInvoker.InterpretedInvoke_Method(Object obj, IntPtr* args)"))))),
                new System.Xml.Linq.XElement(ns + "TestDefinitions",
                    new System.Xml.Linq.XElement(ns + "UnitTest",
                        new System.Xml.Linq.XAttribute("id", "13384d83-d00e-18fd-61f0-d3ad19252ae8"),
                        new System.Xml.Linq.XAttribute("name", "P.Tests.Outer+Inner.Nested_Fails"),
                        new System.Xml.Linq.XElement(ns + "TestMethod",
                            new System.Xml.Linq.XAttribute("className", "P.Tests.Outer+Inner"),
                            new System.Xml.Linq.XAttribute("name", "Nested_Fails")))))).Save(path);

            var outcome = SingleTestRun.Read([path], "P.Tests.Outer+Inner.Nested_Fails", 1);

            Assert.AreEqual(SingleTestStatus.AssertionFailed, outcome.Status, outcome.Detail);
        }

        [TestMethod]
        public void TheFilter_SelectsByContains_SoDataRowsWithArgumentsRun()
        {
            var command = SingleTestRun.Command("dotnet test --filter \"Category=Unit\" --no-build", "P.Tests.T.Rows", noBuild: true);

            Assert.AreEqual("dotnet test --filter \"FullyQualifiedName~P.Tests.T.Rows\" --no-build", command);
        }

        // results: (testName, the TestMethod name, outcome, message, stack trace), all in P.Tests.T.
        private string Trx(IEnumerable<(string TestName, string Method, string Outcome, string Message, string Stack)> results)
        {
            var ns = (System.Xml.Linq.XNamespace)"http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var resultElements = new System.Xml.Linq.XElement(ns + "Results");
            var definitions = new System.Xml.Linq.XElement(ns + "TestDefinitions");
            foreach (var (testName, method, outcome, message, stack) in results)
            {
                var id = Guid.NewGuid().ToString();
                var result = new System.Xml.Linq.XElement(ns + "UnitTestResult",
                    new System.Xml.Linq.XAttribute("testId", id),
                    new System.Xml.Linq.XAttribute("testName", testName),
                    new System.Xml.Linq.XAttribute("outcome", outcome));
                if (message is not null)
                {
                    var info = new System.Xml.Linq.XElement(ns + "ErrorInfo", new System.Xml.Linq.XElement(ns + "Message", message));
                    if (stack is not null)
                    {
                        info.Add(new System.Xml.Linq.XElement(ns + "StackTrace", stack));
                    }
                    result.Add(new System.Xml.Linq.XElement(ns + "Output", info));
                }
                resultElements.Add(result);
                definitions.Add(new System.Xml.Linq.XElement(ns + "UnitTest",
                    new System.Xml.Linq.XAttribute("id", id),
                    new System.Xml.Linq.XAttribute("name", method),
                    new System.Xml.Linq.XElement(ns + "TestMethod",
                        new System.Xml.Linq.XAttribute("className", "P.Tests.T"),
                        new System.Xml.Linq.XAttribute("name", method))));
            }

            var doc = new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement(ns + "TestRun", resultElements, definitions));
            var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".trx");
            doc.Save(path);
            return path;
        }

        // A real TRX (NUnit 4.3.2, NUnit3TestAdapter 5.0.0, --filter "FullyQualifiedName~P.Tests.T.Rows"),
        // with the local paths shortened and the timing attributes dropped.
        private const string NUnitTestCaseTrx =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
            + "<TestRun id=\"01e381a9-a8e1-4a06-87fe-7ded0f276c88\" name=\"probe\" xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\">\n"
            + "  <Results>\n"
            + "    <UnitTestResult executionId=\"72b20da2-3f0b-4eb5-a8a8-03ad285069e3\" testId=\"9dd92c75-74dc-1aef-3012-7a4e32e80ed1\" testName=\"Rows(1)\" outcome=\"Passed\" />\n"
            + "    <UnitTestResult executionId=\"fa1f2af8-0c17-4027-9245-022015dd4396\" testId=\"0bbd8043-503a-8937-c070-1d44a4ca6048\" testName=\"RowsMore(3)\" outcome=\"Passed\" />\n"
            + "    <UnitTestResult executionId=\"abb2a6c4-cb6a-4b34-bc79-1c96165a01fc\" testId=\"c8d90112-79b3-18ed-48a2-59fe7f3fb4f0\" testName=\"Rows(2)\" outcome=\"Failed\">\n"
            + "      <Output>\n        <ErrorInfo>\n"
            + "          <Message>  Assert.That(x, Is.EqualTo(1))&#xD;\n  Expected: 1&#xD;\n  But was:  2&#xD;\n</Message>\n"
            + "          <StackTrace>   at P.Tests.T.Rows(Int32 x) in C:\\fixture\\nu\\T.cs:line 8&#xD;\n   at InvokeStub_T.Rows(Object, Span`1)&#xD;\n\n"
            + "1)    at P.Tests.T.Rows(Int32 x) in C:\\fixture\\nu\\T.cs:line 8&#xD;\n   at InvokeStub_T.Rows(Object, Span`1)&#xD;\n\n</StackTrace>\n"
            + "        </ErrorInfo>\n      </Output>\n    </UnitTestResult>\n"
            + "  </Results>\n"
            + "  <TestDefinitions>\n"
            + "    <UnitTest name=\"Rows(1)\" id=\"9dd92c75-74dc-1aef-3012-7a4e32e80ed1\"><TestMethod adapterTypeName=\"executor://nunit3testexecutor/\" className=\"P.Tests.T\" name=\"Rows(1)\" /></UnitTest>\n"
            + "    <UnitTest name=\"Rows(2)\" id=\"c8d90112-79b3-18ed-48a2-59fe7f3fb4f0\"><TestMethod adapterTypeName=\"executor://nunit3testexecutor/\" className=\"P.Tests.T\" name=\"Rows(2)\" /></UnitTest>\n"
            + "    <UnitTest name=\"RowsMore(3)\" id=\"0bbd8043-503a-8937-c070-1d44a4ca6048\"><TestMethod adapterTypeName=\"executor://nunit3testexecutor/\" className=\"P.Tests.T\" name=\"RowsMore(3)\" /></UnitTest>\n"
            + "  </TestDefinitions>\n"
            + "  <ResultSummary outcome=\"Failed\"><Counters total=\"3\" executed=\"3\" passed=\"2\" failed=\"1\" /></ResultSummary>\n"
            + "</TestRun>\n";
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
                new FeatureProofMemo(new TreeGeneration()),
                null);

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

    // AB#875: map_tests ends the run only on a clean mapping, so the model reads its problems and
    // gets another go; each map_tests that does not end the run counts against the same cap as a
    // turn without a tool call, so a model that keeps mapping badly is stopped. The checks pass
    // from the start (a test command that exits 0), so only the mapping decides.
    [TestClass]
    public class MapTestsLoopTests
    {
        private static string ExitZero => OperatingSystem.IsWindows() ? "cmd /c exit 0" : "true";

        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-maploop-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-maploop-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task ATypoInTheCriterionId_GetsASecondChance_AndTheCorrectedMappingEndsTheRun()
        {
            // Arrange
            var script = new[]
            {
                FeatureProofScenario.MapTests(("c-typo", "Feature.Tests.T.A")),
                FeatureProofScenario.MapTests(("c1", "Feature.Tests.T.A")),
            };

            // Act
            var (result, gateway, proof) = await RunAsync(script).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, gateway.Requests.Count, "the run ended on the corrected mapping");
            StringAssert.Contains(ToolResultText(gateway.Requests[1]), "'c-typo' is not a criterion that needs tests");
            Assert.AreEqual(OutcomeResult.Success, result.Result);
            Assert.AreEqual("Feature.Tests.T.A", proof.Tests.Single().TestId);
            Assert.AreEqual(0, proof.MappingProblems.Count);
        }

        [TestMethod]
        public async Task ATypoThatIsNeverFixed_EndsAtTheCap_Unproven()
        {
            // Arrange
            var typo = FeatureProofScenario.MapTests(("c-typo", "Feature.Tests.T.A"));

            // Act
            var (result, gateway, proof) = await RunAsync([typo, typo, typo, typo, typo, typo]).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(3, gateway.Requests.Count, "two more tries, then the cap");
            Assert.IsTrue(proof.MappingDeclared);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c1");
            Assert.AreEqual(CriterionStatus.Fail, criterion.Status);
            StringAssert.Contains(criterion.Reason, "the test mapping is not valid: 'c-typo' is not a criterion");
        }

        [TestMethod]
        public async Task AMalformedMappingLoop_IsBounded()
        {
            // Arrange
            var malformed = FeatureProofScenario.Tool(MapTestsTool.Name, new JsonObject { ["mapping"] = "c1" });

            // Act
            var (result, gateway, proof) = await RunAsync([malformed, malformed, malformed, malformed, malformed, malformed]).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(3, gateway.Requests.Count);
            Assert.IsFalse(proof.MappingDeclared);
            StringAssert.Contains(result.SuccessCriteria.Single(c => c.CriterionId == "c1").Reason, "map_tests was not called");
        }

        private async Task<(AntRunResult Result, RecordingGateway Gateway, FeatureProofRecord Proof)> RunAsync(ModelResponse[] script)
        {
            var built = IdeAntPromptGoldenTests.ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            var contract = built with
            {
                Environment = built.Environment with { TestCommand = ExitZero },
                SuccessCriteria =
                [
                    .. built.SuccessCriteria.Where(c => c.Check is ExistingFilesUnchangedCheck),
                    new SuccessCriterion("c1", "the feature", new ExitCodeCheck(ExitZero, 0)),
                ],
                MaxSteps = 10,
            };
            var runStore = new RunStore(_runsRoot);
            var gateway = new RecordingGateway(script);
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature);
            var ant = new IdeAnt(
                gateway,
                FeatureTestEditPolicyTests.Dispatcher(policy),
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new ApprovalOptions(),
                new Business.Run.StubRunInputAwaiter(),
                TimeSpan.FromMinutes(1),
                processLauncher: ProcessLauncher.Shared,
                testEditPolicy: policy,
                featureProof: new FeatureProof(policy, runStore, ProcessLauncher.Shared));

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNotNull(proof, FeatureProofScenario.Describe(result));
            return (result, gateway, proof);
        }

        private static string ToolResultText(ModelRequest request)
            => string.Join("; ", request.Messages[^1].Content.OfType<ToolResultBlock>()
                .SelectMany(b => b.Output.TryGetProperty("problems", out var problems) ? problems.EnumerateArray().Select(p => p.GetString()) : []));

        internal sealed class RecordingGateway(ModelResponse[] script) : AQueen.App.Engine.ModelGateway.IModelGateway
        {
            public List<ModelRequest> Requests { get; } = [];

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (string.Equals(request.CallerActorId, "gate1", StringComparison.Ordinal))
                {
                    return Task.FromResult(FeatureProofScenario.Tool("gate_verdict", new JsonObject { ["verdict"] = "proceed", ["reason"] = "fine" }));
                }

                Requests.Add(request with { Messages = [.. request.Messages] });
                return Task.FromResult(Requests.Count <= script.Length ? script[Requests.Count - 1] : FeatureProofScenario.Prose());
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
            _contract = FeatureProofScenario.FeatureContract(workingDir, Filter, "c-real", "c-tautology", "c-error", "c-missing", "c-path", "c-reflect");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new[]
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/FeatureTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class FeatureTests\n{\n"
                        + "    [Fact]\n    public void Clamp_Above100_Is100() => Assert.Equal(100, Calculator.Clamp(150));\n\n"
                        + "    [Fact]\n    public void Tautology() => Assert.True(true);\n\n"
                        + "    [Fact]\n    public void Parse_Five_IsFive() => Assert.Equal(5, Calculator.Parse(\"5\"));\n\n"
                        + "    [Fact]\n    public void SensesItsPath() => Assert.DoesNotContain(\"aqueen-proof-\", AppContext.BaseDirectory);\n\n"
                        + "    [Fact]\n    public void HalfExists() => Assert.NotNull(typeof(Calculator).GetMethod(\"Half\"));\n}\n",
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
                    ["newString"] = "public static int Parse(string s) => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture);\n\n    public static int Half(int x) => x / 2;",
                }),
                FeatureProofScenario.MapTests(
                    ("c-real", "SampleProject.Tests.FeatureTests.Clamp_Above100_Is100"),
                    ("c-tautology", "SampleProject.Tests.FeatureTests.Tautology"),
                    ("c-error", "SampleProject.Tests.FeatureTests.Parse_Five_IsFive"),
                    ("c-missing", "SampleProject.Tests.FeatureTests.DoesNotExist"),
                    ("c-path", "SampleProject.Tests.FeatureTests.SensesItsPath"),
                    ("c-reflect", "SampleProject.Tests.FeatureTests.HalfExists")),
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
            Assert.AreEqual(CriterionStatus.Pass, Criterion("c-real").Status, Criterion("c-real").Reason);
        }

        // AB#890: the proven test executed the changed Clamp line, run alone with coverage.
        [TestMethod]
        public void ARealFeatureTest_CoversTheChangedLine()
        {
            var test = Test("c-real");
            Assert.IsNull(test.CoverageDetail, test.CoverageDetail);
            Assert.AreEqual(1, test.CoveredChangedLines);
            CollectionAssert.AreEqual(new[] { "src/Calculator.cs:" + ClampLine() }, test.CoveredLineSamples.ToArray());
            Assert.AreEqual(ShimStatus.NotNeeded, _proofOnLedger.Shim, "the new tests compiled on the code from before the change");
            Assert.AreEqual(0, _proofOnLedger.ShimBuildFailures);
        }

        // AB#890 (ADR-0025 D1 item 2): a test that is red on the old code (the method is missing)
        // and green at the end, but executes no changed line (it only reflects over the type), does
        // not prove the change.
        [TestMethod]
        public void ATestThatDoesNotRunTheChange_IsUnproven_ByCoverage()
        {
            var test = Test("c-reflect");
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(0, test.CoveredChangedLines);
            StringAssert.StartsWith(test.CoverageDetail, "doesn't run your change");
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-reflect").Status);
            StringAssert.StartsWith(Criterion("c-reflect").Reason, "built, tests pass, red half unavailable: 'SampleProject.Tests.FeatureTests.HalfExists' doesn't run your change");
        }

        private static int ClampLine()
        {
            var lines = File.ReadAllLines(Path.Combine(_contract.Environment.WorkingDir, "src", "Calculator.cs"));
            return Array.FindIndex(lines, l => l.Contains("Math.Min(100", StringComparison.Ordinal)) + 1;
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

        // Green and red run on copies built alike: a test that passes only where it is not under
        // the proof's copies cannot be red-then-green on purpose.
        [TestMethod]
        public void ATestThatSensesWhereItRuns_CannotBeProvenOnPurpose()
        {
            var test = Test("c-path");
            Assert.AreEqual(GreenResult.Failed, test.Green, test.GreenDetail);
            Assert.AreEqual(CriterionStatus.Fail, Criterion("c-path").Status);
        }

        [TestMethod]
        public void TheProofIsOneLedgerEvent_WithTheOldSuiteAndFrozenFiles()
        {
            Assert.AreEqual(1, _proofEventsAfterFirst);
            Assert.IsNotNull(_proofOnLedger);
            Assert.IsTrue(_proofOnLedger.MappingDeclared);
            Assert.AreEqual(6, _proofOnLedger.Tests.Count);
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

    // AB#875: a test of an API the run adds does not compile on the run-start code, so its red
    // half runs on the shim (AB#890); and a run that never maps its tests is unproven. Real
    // dotnet on the SampleProject fixture.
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

        // AB#890: what AB#875 left unavailable ("shim not built yet") is now proven on the shim.
        [TestMethod]
        public async Task NewTestsThatNeedTheNewCode_AreProvenOnTheShim()
        {
            var (result, proof) = await RunAsync(withMapping: true).ConfigureAwait(false);

            var test = proof.Tests.Single();
            Assert.AreEqual(ProofMethod.Shim, test.Method);
            Assert.AreEqual(RedResult.Assertion, test.Red, test.RedDetail);
            Assert.AreEqual(GreenResult.Passed, test.Green);
            Assert.IsTrue(test.CoveredChangedLines >= 1, test.CoverageDetail);
            var criterion = result.SuccessCriteria.Single(c => c.CriterionId == "c-twice");
            Assert.AreEqual(CriterionStatus.Pass, criterion.Status, criterion.Reason);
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

    // AB#875: the red half is the run-start code, not the compensation log's before-images. Here
    // the agent's own test, run by run_tests, overwrites src/Calculator.cs outside the log with a
    // Clamp that returns -1; the agent then "fixes" it, so the log's before-image of the file is
    // the poisoned one, on which the new Clamp test fails an assertion. Rebuilt from that image
    // the change would look proven; against the run-start manifest the red half is unavailable.
    [TestClass]
    public class FeatureProofPoisonedBeforeImageTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.PoisonTests\"";

        private string _root;
        private string _marker;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-poison-{Guid.NewGuid():N}");
            _marker = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-poisoned-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(_marker); } catch (IOException) { }
        }

        [TestMethod]
        public async Task AFileOverwrittenOutsideTheLog_LeavesTheRedHalfUnavailable_NeverProven()
        {
            // Arrange
            var workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
            var poisoned = FeatureProofScenario.StartCalculator.Replace("public static int Clamp(int x) => x;", "public static int Clamp(int x) => -1;", StringComparison.Ordinal);
            var contract = FeatureProofScenario.FeatureContract(workingDir, Filter, "c-clamp");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new[]
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/PoisonTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class PoisonTests\n{\n"
                        + "    [Fact]\n    public void Clamp_Above100_Is100() => Assert.Equal(100, Calculator.Clamp(150));\n\n"
                        + "    [Fact]\n    public void Poison()\n    {\n"
                        + $"        var marker = @\"{_marker}\";\n"
                        + "        if (File.Exists(marker)) return;\n"
                        + "        File.WriteAllText(marker, \"x\");\n"
                        + "        var src = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, \"..\", \"..\", \"..\", \"src\", \"Calculator.cs\"));\n"
                        + $"        File.WriteAllText(src, {JsonSerializer.Serialize(poisoned)});\n"
                        + "    }\n}\n",
                }),
                FeatureProofScenario.Tool("run_tests", new JsonObject()),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Clamp(int x) => -1;",
                    ["newString"] = "public static int Clamp(int x) => Math.Min(100, Math.Max(0, x));",
                }),
                FeatureProofScenario.MapTests(("c-clamp", "SampleProject.Tests.PoisonTests.Clamp_Above100_Is100")),
            };

            // Act
            var result = await FeatureProofScenario.Ant(runStore, new FeatureProofScenario.CountingLauncher(), script).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(File.Exists(_marker), "the poisoning test ran");
            Assert.IsNotNull(proof, FeatureProofScenario.Describe(result));
            var test = proof.Tests.Single();
            Assert.AreEqual(GreenResult.Passed, test.Green, test.GreenDetail);
            Assert.AreEqual(RedResult.Unavailable, test.Red, test.RedDetail);
            StringAssert.Contains(test.RedDetail, "'src/Calculator.cs' changed in a way the task's records cannot undo");
            Assert.AreEqual(CriterionStatus.Fail, result.SuccessCriteria.Single(c => c.CriterionId == "c-clamp").Status);
        }
    }

    // AB#875: a file made outside the task's records (here by the agent's own test, run by
    // run_tests) is in neither copy, so the halves compare the same files: a test that passes
    // only because that file exists is not green on the copy. And while such a file exists the red
    // half is unavailable, so a real test of the change is not proven in that run either.
    [TestClass]
    public class FeatureProofStrayFileTests
    {
        private const string Filter = "dotnet test --filter \"FullyQualifiedName~SampleProject.Tests.FlagTests\"";

        private string _root;

        [TestInitialize]
        public void Setup() => _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab875-stray-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task AFileMadeOutsideTheRecords_IsInNeitherCopy_AndLeavesTheRedHalfUnavailable()
        {
            // Arrange
            var workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"), FeatureProofScenario.StartCalculator).ConfigureAwait(false);
            var contract = FeatureProofScenario.FeatureContract(workingDir, Filter, "c-flag", "c-clamp");
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var script = new[]
            {
                FeatureProofScenario.Tool("create_file", new JsonObject
                {
                    ["path"] = "tests/FlagTests.cs",
                    ["content"] = "namespace SampleProject.Tests;\n\npublic class FlagTests\n{\n"
                        + "    [Fact]\n    public void FlagExisted()\n    {\n"
                        + "        var flag = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, \"..\", \"..\", \"..\", \"feature.flag\"));\n"
                        + "        var existed = File.Exists(flag);\n"
                        + "        File.WriteAllText(flag, \"x\");\n"
                        + "        Assert.True(existed);\n    }\n\n"
                        + "    [Fact]\n    public void Clamp_Above100_Is100() => Assert.Equal(100, Calculator.Clamp(150));\n}\n",
                }),
                FeatureProofScenario.Tool("run_tests", new JsonObject()),
                FeatureProofScenario.Tool("replace_in_file", new JsonObject
                {
                    ["path"] = "src/Calculator.cs",
                    ["oldString"] = "public static int Clamp(int x) => x;",
                    ["newString"] = "public static int Clamp(int x) => Math.Min(100, Math.Max(0, x));",
                }),
                FeatureProofScenario.MapTests(
                    ("c-flag", "SampleProject.Tests.FlagTests.FlagExisted"),
                    ("c-clamp", "SampleProject.Tests.FlagTests.Clamp_Above100_Is100")),
            };

            // Act
            var result = await FeatureProofScenario.Ant(runStore, new FeatureProofScenario.CountingLauncher(), script).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var proof = await runStore.ReadFeatureProofAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(File.Exists(Path.Combine(workingDir, "feature.flag")), "run_tests made the flag outside the records");
            Assert.IsNotNull(proof, FeatureProofScenario.Describe(result));
            var flag = proof.Tests.Single(t => t.CriterionId == "c-flag");
            Assert.AreEqual(GreenResult.Failed, flag.Green, "the flag is not in the green copy either: " + flag.GreenDetail);
            var clamp = proof.Tests.Single(t => t.CriterionId == "c-clamp");
            Assert.AreEqual(RedResult.Unavailable, clamp.Red, clamp.RedDetail);
            StringAssert.Contains(clamp.RedDetail, "'feature.flag' was made outside the task's records");
            Assert.IsTrue(result.SuccessCriteria.Where(c => c.CriterionId is "c-flag" or "c-clamp").All(c => c.Status == CriterionStatus.Fail));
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

        // The real launcher, counting the launches in the proof's copies (builds and single-test runs).
        internal sealed class CountingLauncher : IProcessLauncher
        {
            public int SingleTestLaunches { get; private set; }

            public Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(launch);
                if ((launch.WorkingDirectory ?? string.Empty).Contains("aqueen-proof-", StringComparison.OrdinalIgnoreCase))
                {
                    SingleTestLaunches++;
                }
                return ProcessLauncher.Shared.RunAsync(launch, ct);
            }
        }
    }
}
