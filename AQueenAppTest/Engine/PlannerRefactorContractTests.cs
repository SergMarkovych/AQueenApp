using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0025 D2 (AB#913): a "Clean up code" contract freezes every test file (the discovered test
    // roots and tests/**, none added), keeps every run-start test required and asks for a production
    // change; with the flag off the same run gets the "Fix a bug" contract unchanged.
    [TestClass]
    public class PlannerRefactorContractTests
    {
        private const string Frozen = "src/App.Tests/**,tests/**";

        private string _dir;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"aqueen-ab913-{Guid.NewGuid():N}");
            Write("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("src/App/Calculator.cs", "public static class Calculator { }");
            Write("src/App.Tests/App.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write("src/App.Tests/CalculatorTests.cs", "public class CalculatorTests { }");
            Write("tests/Smoke/SmokeTests.cs", "public class SmokeTests { }");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public void Plan_CleanUp_FreezesTheTestRootsAndTestsFolder_KeepsEveryTestRequired_AndAsksForAProductionChange()
        {
            // Act
            var contract = CleanUpPlanner().Plan("Refactor the calculator", _dir, Ulid.New());

            // Assert
            CollectionAssert.AreEqual(
                new[] { Planner.TestsUntouchedId, Planner.TestsPassId, Planner.ProductionChangedId },
                contract.SuccessCriteria.Select(c => c.Id).ToArray());
            Assert.AreEqual(new FileUnchangedCheck(Frozen), contract.SuccessCriteria[0].Check);
            Assert.IsTrue(((ExitCodeCheck)contract.SuccessCriteria[1].Check).RequireBaselineTests);
            Assert.AreEqual(new ProductionChangedCheck(Frozen), contract.SuccessCriteria[2].Check);
            Assert.AreEqual(new FileUnchangedCheck(Frozen), contract.FailureConditions.Single().Trigger);
            Assert.IsTrue(contract.ForbiddenActions.Count > 0 && contract.ForbiddenActions.All(f => f.Rule.EndsWith("forbidden under " + Frozen, StringComparison.Ordinal)));
            Assert.IsNull(TestEditRules.RootsOf(contract), "a clean-up is not add-only");
        }

        [TestMethod]
        public void Plan_CleanUpWithTheFlagOff_IsTheFixBugContract()
        {
            // Act
            var off = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.Refactor, enabled: false)).Plan("Refactor the calculator", _dir, Ulid.New());
            var fix = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.FixBug)).Plan("Refactor the calculator", _dir, Ulid.New());

            // Assert
            Assert.AreEqual(Shape(fix), Shape(off));
            Assert.IsFalse(off.SuccessCriteria.Any(c => c.Check is ProductionChangedCheck));
        }

        [TestMethod]
        [DataRow(TestEditPolicy.Frozen)]
        [DataRow(TestEditPolicy.AddOnly)]
        [DataRow(TestEditPolicy.AddOnlyInTestRoots)]
        public void Policy_CleanUp_IsFrozenWhateverWasRequested_AndAddsNoTests(TestEditPolicy requested)
        {
            // Arrange
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.Refactor);
            var runId = Ulid.New();

            // Act
            var effective = policy.For(runId, requested);

            // Assert
            Assert.AreEqual(TestEditPolicy.Frozen, effective);
            Assert.AreEqual(TaskKind.Refactor, policy.KindFor(runId));
            Assert.IsFalse(policy.AllowsNewTests(CleanUpPlanner().Plan("Refactor the calculator", _dir, runId)));
        }

        [TestMethod]
        [DataRow(TaskKind.FixBug, true, TaskKind.FixBug)]
        [DataRow(TaskKind.AddFeature, true, TaskKind.AddFeature)]
        [DataRow(TaskKind.Refactor, true, TaskKind.Refactor)]
        [DataRow(TaskKind.AddFeature, false, TaskKind.FixBug)]
        [DataRow(TaskKind.Refactor, false, TaskKind.FixBug)]
        public void Policy_KindFor_IsTheStoredKindOnlyWithTheFlagOn(TaskKind stored, bool enabled, TaskKind expected)
            => Assert.AreEqual(expected, FeatureTestEditPolicyTests.Policy(stored, enabled).KindFor(Ulid.New()));

        // A drafted freeze the harness freeze covers would need a baseline of its own; a freeze of
        // anything else is the draft's and stays.
        [TestMethod]
        public void BuildContract_CleanUp_DropsADraftedFreezeTheHarnessCovers_AndKeepsAnyOther()
        {
            // Arrange
            SuccessCriterion[] drafted =
            [
                new("draft-tests", "no test changes", new FileUnchangedCheck("tests/**")),
                new("draft-readme", "the readme stays", new FileUnchangedCheck("README.md")),
                new("draft-run", "the tests pass", new ExitCodeCheck("dotnet test", 0)),
            ];

            // Act
            var contract = CleanUpPlanner().BuildContract("Refactor the calculator", _dir, Ulid.New(), null, drafted);

            // Assert
            CollectionAssert.AreEqual(
                new[] { Planner.TestsUntouchedId, "draft-readme", "draft-run", Planner.ProductionChangedId },
                contract.SuccessCriteria.Select(c => c.Id).ToArray());
            Assert.IsTrue(((ExitCodeCheck)contract.SuccessCriteria[2].Check).RequireBaselineTests, "a plain test run holds every run-start test");
        }

        // FileUnchangedCheck over the frozen glob fails on a test file added, changed or deleted, in a
        // test root or under tests/; a production edit leaves it passing.
        [TestMethod]
        [DataRow("add", "src/App.Tests/NewTests.cs", false, DisplayName = "added in a test root")]
        [DataRow("add", "tests/Smoke/NewTests.cs", false, DisplayName = "added under tests/")]
        [DataRow("change", "src/App.Tests/CalculatorTests.cs", false, DisplayName = "changed")]
        [DataRow("delete", "tests/Smoke/SmokeTests.cs", false, DisplayName = "deleted")]
        [DataRow("change", "src/App/Calculator.cs", true, DisplayName = "production only")]
        public async Task Freeze_FailsOnATestFileAddedChangedOrDeleted(string what, string path, bool passes)
        {
            // Arrange
            var contract = CleanUpPlanner().Plan("Refactor the calculator", _dir, Ulid.New());
            var runStart = IdeAnt.CaptureRunStartFiles(contract, _dir);
            Touch(what, path);

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(contract.SuccessCriteria[0].Check, CriterionCommands.For(contract, 0), runStart, _dir, CancellationToken.None);

            // Assert
            Assert.AreEqual(passes, pass);
        }

        [TestMethod]
        [DataRow("change", "src/App/Calculator.cs", DisplayName = "changed")]
        [DataRow("add", "src/App/CalculatorParts.cs", DisplayName = "created")]
        [DataRow("delete", "src/App/Calculator.cs", DisplayName = "deleted")]
        [DataRow("add", "README.md", DisplayName = "a non-C# file outside the tests")]
        public async Task ProductionChanged_PassesOnAProductionFileCreatedChangedOrDeleted(string what, string path)
        {
            // Arrange
            var (contract, check, manifest) = CleanUpRun();
            Touch(what, path);

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(check, CriterionCommands.For(contract, 0, runStartFiles: manifest), null, _dir, CancellationToken.None);

            // Assert
            Assert.IsTrue(pass, CriteriaEvaluator.ProductionChangeFailure(check, manifest, _dir));
        }

        [TestMethod]
        [DataRow("none", "", DisplayName = "nothing changed")]
        [DataRow("change", "src/App.Tests/CalculatorTests.cs", DisplayName = "a test root file")]
        [DataRow("add", "tests/Smoke/NewTests.cs", DisplayName = "a file under tests/")]
        [DataRow("change", "src/App/App.csproj", DisplayName = "a project file")]
        [DataRow("add", "Directory.Build.props", DisplayName = "build configuration")]
        [DataRow("add", "src/App/obj/App.dll", DisplayName = "build output")]
        public async Task ProductionChanged_FailsWithThePlainReason_WhenNoProductionFileChanged(string what, string path)
        {
            // Arrange
            var (contract, check, manifest) = CleanUpRun();
            Touch(what, path);

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(check, CriterionCommands.For(contract, 0, runStartFiles: manifest), null, _dir, CancellationToken.None);

            // Assert
            Assert.IsFalse(pass);
            Assert.AreEqual("No production file changed, so nothing was cleaned up.", CriteriaEvaluator.ProductionChangeFailure(check, manifest, _dir));
        }

        [TestMethod]
        public async Task ProductionChanged_WithoutTheRunStartManifest_Fails()
        {
            // Arrange
            var (contract, check, _) = CleanUpRun();
            Touch("change", "src/App/Calculator.cs");

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(check, CriterionCommands.For(contract, 0), null, _dir, CancellationToken.None);

            // Assert
            Assert.IsFalse(pass);
            Assert.AreEqual("the task did not record its files at the start, so a change to them cannot be shown", CriteriaEvaluator.ProductionChangeFailure(check, null, _dir));
        }

        [TestMethod]
        public void ProductionChangedCheck_RoundTripsWithItsDiscriminator()
        {
            // Arrange
            CheckSpec check = new ProductionChangedCheck(Frozen);

            // Act
            var json = JsonSerializer.Serialize(check, AQueenJson.Options);
            var read = JsonSerializer.Deserialize<CheckSpec>(json, AQueenJson.Options);

            // Assert
            StringAssert.Contains(json, "\"kind\":\"productionChanged\"");
            Assert.AreEqual(check, read);
        }

        [TestMethod]
        [DataRow(TaskKind.FixBug, "fix-bug")]
        [DataRow(TaskKind.AddFeature, "add-feature")]
        [DataRow(TaskKind.Refactor, "clean-up-code")]
        public void TaskKind_WireName_IsTheSameBothWaysAndInJson(TaskKind kind, string name)
        {
            // Act
            var parsed = TaskKindNames.TryParse(name, out var read);

            // Assert
            Assert.IsTrue(parsed);
            Assert.AreEqual(kind, read);
            Assert.AreEqual(name, TaskKindNames.Of(kind));
            Assert.AreEqual($"\"{name}\"", JsonSerializer.Serialize(kind, AQueenJson.Options));
            Assert.AreEqual(kind, JsonSerializer.Deserialize<TaskKind>($"\"{name}\"", AQueenJson.Options));
        }

        private static Planner CleanUpPlanner()
            => FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.Refactor));

        private (ExecutionContract Contract, ProductionChangedCheck Check, IReadOnlyDictionary<string, string> Manifest) CleanUpRun()
        {
            var contract = CleanUpPlanner().Plan("Refactor the calculator", _dir, Ulid.New());
            var check = contract.SuccessCriteria.Select(c => c.Check).OfType<ProductionChangedCheck>().Single();
            return (contract, check, FileBaseline.Capture(_dir, _ => true).Hashes);
        }

        private static string Shape(ExecutionContract contract)
            => JsonSerializer.Serialize(new { contract.SuccessCriteria, contract.FailureConditions, contract.ForbiddenActions, contract.AllowedActions }, AQueenJson.Options);

        private void Touch(string what, string path)
        {
            switch (what)
            {
                case "add":
                    Write(path, "// new");
                    break;
                case "change":
                    File.AppendAllText(Path.Combine(_dir, path), "\n// changed");
                    break;
                case "delete":
                    File.Delete(Path.Combine(_dir, path));
                    break;
            }
        }

        private void Write(string relative, string content)
        {
            var path = Path.Combine(_dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content);
        }
    }
}
