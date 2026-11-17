using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0025 D2 (AB#913): a "Clean up code" contract freezes every test file (the discovered test
    // roots and tests/**, none added) and the build configuration, keeps every run-start test
    // required and asks for a production change; with the flag off the same run gets the "Fix a bug"
    // contract unchanged.
    [TestClass]
    public class PlannerRefactorContractTests
    {
        private const string StartCalculator = "public static class Calculator\n{\n    public static int Add(int a, int b) { return a + b; }\n}\n";

        private const string PlatformStart = "public static class Platform\n{\n#if NET8_0_OR_GREATER\n    public static int Old() => 1;\n#endif\n}\n";

        private string _dir;

        private string Frozen => Planner.RefactorFrozenGlob(_dir);

        private readonly List<CompensationEntry> _agentLog = [];

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"aqueen-ab913-{Guid.NewGuid():N}");
            Write("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("src/App/Calculator.cs", StartCalculator);
            Write("README.md", "# App");
            Write("src/App/Pages/Index.razor", "<h1>Hello</h1>\n<p>Welcome.</p>\n");
            Write("src/App/Platform.cs", PlatformStart);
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
            var parts = Frozen.Split(',');
            CollectionAssert.IsSubsetOf(new[] { "src/App.Tests/**", "tests/**", "**/*.csproj", "**/*.editorconfig", "**/Directory.Build.*", "**/nuget.config", "**/global.json" }, parts);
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
        [DataRow("change", "src/App/App.csproj", false, DisplayName = "a project file changed")]
        [DataRow("add", "src/App/.editorconfig", false, DisplayName = "analyzer config added")]
        [DataRow("add", "Directory.Build.props", false, DisplayName = "build props added")]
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

        // A production source file the agent's write tools changed, created or deleted counts.
        [TestMethod]
        [DataRow("edit", "src/App/Calculator.cs", "public static class Calculator\n{\n    public static int Add(int a, int b) => a + b;\n}\n", DisplayName = "a method body rewritten")]
        [DataRow("edit", "src/App/Calculator.cs", "public static class Calculator\n{\n    public static int Sum(int a, int b) { return a + b; }\n}\n", DisplayName = "a method renamed")]
        [DataRow("edit", "src/App/Calculator.cs", "public static class Calculator\n{\n    public static int Add(int a, int b) { return Plus(a, b); }\n\n    private static int Plus(int a, int b) => a + b;\n}\n", DisplayName = "a method extracted")]
        [DataRow("create", "src/App/CalculatorParts.cs", "internal static class CalculatorParts { }", DisplayName = "a new type in a new file")]
        [DataRow("delete", "src/App/Calculator.cs", null, DisplayName = "a source file deleted")]
        [DataRow("create", "src/App/C.cs", "namespace App;\npublic class C { }\n", DisplayName = "a new type in a file-scoped namespace")]
        [DataRow("edit", "src/App/Pages/Index.razor", "<h1>Hello, world</h1>\n<p>Welcome.</p>\n", DisplayName = "a razor markup change")]
        [DataRow("edit", "src/App/Platform.cs", "public static class Platform\n{\n#if NET8_0_OR_GREATER\n    public static int New() => 1;\n#endif\n}\n", DisplayName = "a rename inside an #if block")]
        public async Task ProductionChanged_PassesOnACodeChangeTheAgentMade(string what, string path, string content)
        {
            // Arrange
            var (contract, check, manifest) = CleanUpRun();
            AgentWrite(what, path, content);
            var commands = Commands(contract, manifest);

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(check, commands, null, _dir, CancellationToken.None);

            // Assert
            Assert.IsTrue(pass, await CriteriaEvaluator.ProductionChangeFailureAsync(check, commands, _dir, CancellationToken.None));
        }

        [TestMethod]
        [DataRow("none", "", null, DisplayName = "nothing changed")]
        [DataRow("create", "NOTES.md", "", DisplayName = "an empty notes file")]
        [DataRow("edit", "README.md", "# App\n\nMore words.", DisplayName = "a non-source file")]
        [DataRow("edit", "src/App/Calculator.cs", "// Adds numbers.\npublic static class Calculator\n{\n    public static int Add(int a, int b) { return a + b; } // sum\n}\n", DisplayName = "comments only")]
        [DataRow("edit", "src/App/Calculator.cs", "public static class Calculator {\n\tpublic static int Add( int a, int b ) { return a + b; }\n}", DisplayName = "whitespace only")]
        [DataRow("create", "src/App/Empty.cs", "// nothing here yet", DisplayName = "a new C# file declaring nothing")]
        [DataRow("create", "src/App/Ns.cs", "namespace App;\n", DisplayName = "a new C# file with only a namespace")]
        [DataRow("create", "src/App/Script.cs", "System.Console.WriteLine(1);\n", DisplayName = "a new C# file with only a top-level statement")]
        [DataRow("create", "src/App/Notes.fs", "x", DisplayName = "a new F# file in a C# repo")]
        [DataRow("edit", "src/App/Pages/Index.razor", "<h1>Hello</h1>\n\n    <p>Welcome.</p>   \n\n", DisplayName = "a whitespace-only razor edit")]
        [DataRow("edit", "src/App/Platform.cs", "public static class Platform\n{\n#if NET8_0_OR_GREATER\n    public static int Old() => 1;\n#endif\n    // platform helpers\n}\n", DisplayName = "a comment beside an #if block")]
        [DataRow("edit", "src/App.Tests/CalculatorTests.cs", "public class CalculatorTests { public void X() { } }", DisplayName = "a test root file")]
        [DataRow("create", "tests/Smoke/NewTests.cs", "public class NewTests { }", DisplayName = "a file under tests/")]
        [DataRow("edit", "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup /></Project>", DisplayName = "a project file")]
        [DataRow("outside", "src/App/Generated.cs", "public static class Generated { }", DisplayName = "a source file a test run wrote, not the agent")]
        [DataRow("outside", "src/App/obj/App.dll", "x", DisplayName = "build output")]
        public async Task ProductionChanged_FailsWithThePlainReason_WhenNoProductionCodeChanged(string what, string path, string content)
        {
            // Arrange
            var (contract, check, manifest) = CleanUpRun();
            AgentWrite(what, path, content);
            var commands = Commands(contract, manifest);

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(check, commands, null, _dir, CancellationToken.None);

            // Assert
            Assert.IsFalse(pass);
            Assert.AreEqual("No production file changed, so nothing was cleaned up.", await CriteriaEvaluator.ProductionChangeFailureAsync(check, commands, _dir, CancellationToken.None));
        }

        // A changed C# file whose run-start content the log cannot give back is counted, not failed.
        [TestMethod]
        public void ProductionChanged_ARunStartImageThatDoesNotMatch_CountsTheChange()
        {
            // Arrange
            var (_, check, manifest) = CleanUpRun();
            File.WriteAllText(Path.Combine(_dir, "src/App/Calculator.cs"), "// a test run touched this first\n" + StartCalculator);
            AgentWrite("edit", "src/App/Calculator.cs", "// cleaned\n" + StartCalculator);

            // Act
            var failure = ProductionChange.Failure(check, manifest, RunStartTree.FirstLogged(_agentLog), _dir);

            // Assert
            Assert.IsNull(failure);
        }

        [TestMethod]
        public async Task ProductionChanged_WithoutTheRunStartManifest_OrTheAgentsRecord_Fails()
        {
            // Arrange
            var (contract, check, manifest) = CleanUpRun();
            AgentWrite("edit", "src/App/Calculator.cs", "public static class Calculator { }");

            // Act
            var noManifest = await CriteriaEvaluator.ProductionChangeFailureAsync(check, Commands(contract, null), _dir, CancellationToken.None);
            var noRecord = await CriteriaEvaluator.ProductionChangeFailureAsync(check, CriterionCommands.For(contract, 0, runStartFiles: manifest), _dir, CancellationToken.None);

            // Assert
            Assert.AreEqual("the task did not record its files at the start, so a change to them cannot be shown", noManifest);
            Assert.AreEqual("the task's record of its own edits is not available, so a change by it cannot be shown", noRecord);
        }

        // AB#913: a drafted FileUnchanged the planner keeps is graded against the manifest of every
        // file, since the run-start baseline holds only the freeze's files.
        [TestMethod]
        [DataRow(false, true, DisplayName = "untouched")]
        [DataRow(true, false, DisplayName = "edited")]
        public async Task KeptDraftedFreeze_IsGradedAgainstTheManifest(bool edit, bool passes)
        {
            // Arrange
            SuccessCriterion[] drafted = [new("draft-readme", "the readme stays", new FileUnchangedCheck("README.md")), new("draft-run", "the tests pass", new ExitCodeCheck("dotnet test", 0))];
            var contract = CleanUpPlanner().BuildContract("Refactor the calculator", _dir, Ulid.New(), null, drafted);
            var baseline = IdeAnt.CaptureRunStartFiles(contract, _dir);
            var manifest = FileBaseline.Capture(_dir, _ => true).Hashes;
            if (edit)
            {
                await File.AppendAllTextAsync(Path.Combine(_dir, "README.md"), "\nedited");
            }
            var readme = contract.SuccessCriteria.Single(c => c.Id == "draft-readme").Check;

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(readme, CriterionCommands.For(contract, 0, runStartFiles: manifest), baseline, _dir, CancellationToken.None);

            // Assert
            Assert.AreEqual(passes, pass);
        }

        // AB#913: only a clean-up grades a kept freeze against the manifest. An "Add a feature" run and a
        // reference-test run, which journal the manifest too, grade a drafted FileUnchanged exactly as
        // before: against the run-start file baseline.
        [TestMethod]
        public async Task AddFeatureRun_ADraftedFreeze_IsGradedAsBefore()
        {
            // Arrange
            SuccessCriterion[] drafted = [new("draft-readme", "the readme stays", new FileUnchangedCheck("README.md")), new("draft-run", "the tests pass", new ExitCodeCheck("dotnet test", 0))];
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).BuildContract("Add a total", _dir, Ulid.New(), null, drafted);
            var baseline = IdeAnt.CaptureRunStartFiles(contract, _dir);
            var commands = CriterionCommands.For(contract, 0, runStartFiles: FileBaseline.Capture(_dir, _ => true).Hashes, kind: TaskKind.AddFeature);

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(new FileUnchangedCheck("README.md"), commands, baseline, _dir, CancellationToken.None);

            // Assert
            Assert.IsNotNull(TestEditRules.RootsOf(contract), "an add-only contract");
            Assert.AreEqual(!baseline.HasChanged(_dir, "README.md"), pass);
        }

        [TestMethod]
        public async Task ReferenceTestRun_ASecondFreeze_IsGradedAsBefore()
        {
            // Arrange
            var contract = ContractFactory.IdeContract(_dir) with
            {
                SuccessCriteria =
                [
                    new SuccessCriterion("ref", "hidden suite", new ReferenceTestsCheck(Path.Combine(Path.GetTempPath(), "aqueen-hidden"), "dotnet test", 0)),
                    new SuccessCriterion("src", "src stays", new FileUnchangedCheck("src/**")),
                    new SuccessCriterion("readme", "the readme stays", new FileUnchangedCheck("README.md")),
                ],
            };
            var baseline = IdeAnt.CaptureRunStartFiles(contract, _dir);
            var commands = CriterionCommands.For(contract, 0, runStartFiles: FileBaseline.Capture(_dir, _ => true).Hashes);

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(new FileUnchangedCheck("README.md"), commands, baseline, _dir, CancellationToken.None);

            // Assert
            Assert.AreEqual(!baseline.HasChanged(_dir, "README.md"), pass);
        }

        // AB#913: "**/<name>" parts match at any depth only in the clean-up freeze; a drafted
        // FileUnchanged("**/*.cs") on a "Fix a bug" run is the literal path, as before.
        [TestMethod]
        public async Task FixBugRun_ADraftedAnyDepthFreeze_IsTheLiteralPathAsBefore()
        {
            // Arrange
            SuccessCriterion[] drafted = [new("draft-cs", "no C# changes", new FileUnchangedCheck("**/*.cs")), new("draft-run", "the tests pass", new ExitCodeCheck("dotnet test", 0))];
            var contract = new Planner().BuildContract("Fix the total", _dir, Ulid.New(), null, drafted);
            var baseline = IdeAnt.CaptureRunStartFiles(contract, _dir);
            await File.WriteAllTextAsync(Path.Combine(_dir, "src", "App", "Calculator.cs"), "public static class Calculator { }");

            // Act
            var pass = await CriteriaEvaluator.PassesAsync(drafted[0].Check, CriterionCommands.For(contract, 0), baseline, _dir, CancellationToken.None);

            // Assert
            Assert.IsTrue(pass, "the literal path '**/*.cs' names no file, as before AB#913");
            Assert.IsFalse(GlobMatcher.Matches("src/App/Calculator.cs", "**/*.cs"));
            Assert.IsTrue(GlobMatcher.Matches("src/App/Calculator.cs", "**/*.cs", anyDepthNames: true));
        }

        // The dispatch-time guard refuses a write under the freeze glob, build configuration inside the
        // production bound included (the freeze itself refuses those; test folders are outside the bound).
        [TestMethod]
        [DataRow("src/App/.editorconfig", true, DisplayName = "analyzer config")]
        [DataRow("src/App/App.csproj", true, DisplayName = "a project file")]
        [DataRow("src/App.Tests/MoreTests.cs", false, DisplayName = "a test root")]
        [DataRow("tests/Smoke/MoreTests.cs", false, DisplayName = "tests/")]
        public async Task Dispatch_RefusesAWriteUnderTheFreeze(string path, bool byTheFreeze)
        {
            // Arrange
            var contract = CleanUpPlanner().Plan("Refactor the calculator", _dir, Ulid.New());
            var dispatcher = FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.Refactor));

            // Act
            var refused = await Assert.ThrowsExactlyAsync<AQueen.App.Engine.Exceptions.ContractViolationException>(
                () => dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Replace(path, "x", "y"), contract, CancellationToken.None));

            // Assert
            if (byTheFreeze)
            {
                StringAssert.Contains(refused.Message, "forbidden under " + Frozen);
            }
        }

        [TestMethod]
        public async Task Dispatch_AllowsAProductionWrite()
        {
            // Arrange
            var contract = CleanUpPlanner().Plan("Refactor the calculator", _dir, Ulid.New());
            var dispatcher = FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.Refactor));

            // Act
            var result = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Replace("src/App/Calculator.cs", "{ return a + b; }", "=> a + b;"), contract, CancellationToken.None);

            // Assert
            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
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

        private CriterionCommands Commands(ExecutionContract contract, IReadOnlyDictionary<string, string> manifest)
            => CriterionCommands.For(contract, 0, runStartFiles: manifest,
                agentWrites: _ => Task.FromResult<IReadOnlyDictionary<string, CompensationEntry>>(RunStartTree.FirstLogged(_agentLog)));

        // A write through an agent tool: its before-image is logged first, as the compensator does.
        // "outside" writes without a log entry (a test run, say); "none" does nothing.
        private void AgentWrite(string what, string path, string content)
        {
            if (what == "none")
            {
                return;
            }
            var full = Path.Combine(_dir, path);
            if (what != "outside")
            {
                var existed = File.Exists(full);
                _agentLog.Add(new CompensationEntry(Ulid.New(), 1, path, existed ? Convert.ToBase64String(File.ReadAllBytes(full)) : null, existed, DateTimeOffset.UtcNow));
            }
            if (what == "delete")
            {
                File.Delete(full);
                return;
            }
            Write(path, content);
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
