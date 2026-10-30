using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0025 AD-1 (AB#874): an "Add a feature" run with FeatureTasks:Enabled on may add new test
    // files inside the test roots; the test files there at run start (by content hash, conditions
    // a and b) and build configuration anywhere (condition c) stay frozen. With the flag off or a
    // "Fix a bug" run, the contract is exactly what it was before task kinds existed.
    [TestClass]
    public class FeatureTestEditPolicyTests
    {
        private const string ExistingTest = "tests/CalcTests.cs";
        private const string ExistingTestContent = "public class CalcTests { [Fact] public void Adds() { } }";

        private string _root;

        [TestInitialize]
        public void Setup() => _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab874-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // --- the contract ---

        [TestMethod]
        [DataRow(TaskKind.FixBug, true)]
        [DataRow(TaskKind.AddFeature, false)]
        [DataRow(TaskKind.FixBug, false)]
        public void Plan_FlagOffOrFixBug_IsTheContractWithoutTaskKinds(TaskKind kind, bool enabled)
        {
            var dir = RootProject();
            var runId = Ulid.New();

            var expected = new Planner().Plan("g", dir, runId);
            var actual = PlannerWith(Policy(kind, enabled)).Plan("g", dir, runId);

            Assert.AreEqual(Golden(expected), Golden(actual, expected));
            CollectionAssert.AreEqual(new[] { "tests-pass", "tests-untouched" }, actual.SuccessCriteria.Select(c => c.Id).ToArray());
        }

        // ADR-0022 §8: with the flag off the word-list gate still decides, and its contract is unchanged.
        [TestMethod]
        [DataRow(TestEditPolicy.Frozen)]
        [DataRow(TestEditPolicy.AddOnly)]
        public void BuildContract_FlagOff_KeepsTheWordListPolicy(TestEditPolicy requested)
        {
            var dir = RootProject();
            var runId = Ulid.New();
            SuccessCriterion[] criteria = [TestsPass()];

            var expected = new Planner().BuildContract("g", dir, runId, null, criteria, requested);
            var actual = PlannerWith(Policy(TaskKind.AddFeature, enabled: false)).BuildContract("g", dir, runId, null, criteria, requested);

            Assert.AreEqual(Golden(expected), Golden(actual, expected));
        }

        [TestMethod]
        public void Plan_AddFeatureWithTheFlag_FreezesExistingTestsByHash_AndBoundsNewOnesToTheTestRoots()
        {
            var contract = FeatureContract(RootProject());

            var freeze = contract.SuccessCriteria[0];
            Assert.AreEqual(Planner.ExistingTestsUnchangedId, freeze.Id);
            Assert.AreEqual(new ExistingFilesUnchangedCheck("tests/**"), freeze.Check);
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is FileUnchangedCheck), "tests-untouched would refuse the new tests");
            Assert.AreEqual(new ExistingFilesUnchangedCheck("tests/**"), contract.FailureConditions.Single().Trigger);
            Assert.AreEqual(0, contract.ForbiddenActions.Count, "test-root writes are judged at dispatch, not by a path glob");
            Assert.AreEqual("**", BoundOf(contract, ActionKind.CreateFile), "a root project already bounds the whole tree");
            Assert.IsTrue(Policy(TaskKind.AddFeature).AllowsNewTests(contract));
        }

        [TestMethod]
        public void TestRoots_ComeFromProjectDiscovery_NotTheLiteralTestsFolder()
        {
            var dir = Path.Combine(_root, "split");
            Write(dir, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(dir, "src/App.Tests/App.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(dir, "src/Specs/Specs.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write(dir, "src/App/Calc.cs", "class Calc { }");

            var contract = FeatureContract(dir);

            Assert.AreEqual(new ExistingFilesUnchangedCheck("src/App.Tests/**,src/Specs/**"), contract.SuccessCriteria[0].Check);
            Assert.AreEqual(Planner.ComputeEditableGlob(dir) + ",src/App.Tests/**,src/Specs/**", BoundOf(contract, ActionKind.CreateFile));
            Assert.AreEqual(BoundOf(contract, ActionKind.CreateFile), BoundOf(contract, ActionKind.EditFile));
        }

        [TestMethod]
        public void NoDiscoverableTestRoot_NoAddOnlyAllowance()
        {
            var dir = Path.Combine(_root, "notests");
            Write(dir, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(dir, "src/Calc.cs", "class Calc { }");
            var runId = Ulid.New();

            var expected = new Planner().Plan("g", dir, runId);
            var actual = PlannerWith(Policy(TaskKind.AddFeature)).Plan("g", dir, runId);

            Assert.AreEqual(Golden(expected), Golden(actual, expected), "no test root: the tests stay frozen as today");
            Assert.IsFalse(Policy(TaskKind.AddFeature).AllowsNewTests(actual));
        }

        // A root project with xunit references but no tests folder cannot tell its tests from its code.
        [TestMethod]
        public void RootTestProjectWithoutATestsFolder_HasNoTestRoot()
        {
            var dir = Path.Combine(_root, "roottests");
            Write(dir, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write(dir, "CalcTests.cs", "class CalcTests { }");

            Assert.AreEqual(string.Empty, Planner.TestRootsGlob(dir));
            Assert.AreEqual(TestEditPolicy.Frozen, PlannerWith(Policy(TaskKind.AddFeature)).EffectiveTestEdits(dir, Ulid.New(), TestEditPolicy.Frozen));
        }

        [TestMethod]
        public void Policy_GrantsAddOnlyInTestRoots_OnlyToAddFeatureWithTheFlag()
        {
            var runId = Ulid.New();

            Assert.AreEqual(TestEditPolicy.AddOnlyInTestRoots, Policy(TaskKind.AddFeature).For(runId, TestEditPolicy.Frozen));
            Assert.AreEqual(TestEditPolicy.AddOnlyInTestRoots, Policy(TaskKind.AddFeature).For(runId, TestEditPolicy.AddOnly));
            Assert.AreEqual(TestEditPolicy.AddOnly, Policy(TaskKind.FixBug).For(runId, TestEditPolicy.AddOnly));
            Assert.AreEqual(TestEditPolicy.Frozen, Policy(TaskKind.FixBug).For(runId, TestEditPolicy.AddOnlyInTestRoots));
            Assert.AreEqual(TestEditPolicy.Frozen, Policy(TaskKind.AddFeature, enabled: false).For(runId, TestEditPolicy.AddOnlyInTestRoots));
        }

        // --- dispatch ---

        [TestMethod]
        public async Task NewTestFile_IsAllowed_AndTheAgentMayFixItAfterwards()
        {
            var dir = RootProject();
            var (contract, snapshot) = FeatureRun(dir);
            var runStart = RunStart(contract, dir);
            var dispatcher = Dispatcher(Policy(TaskKind.AddFeature));

            var created = await dispatcher.DispatchAsync(Create("tests/Save10Tests.cs", "class Save10Tests { int x; }"), contract, snapshot, CancellationToken.None);
            var fixedUp = await dispatcher.DispatchAsync(Replace("tests/Save10Tests.cs", "int x;", "int y;"), contract, snapshot, CancellationToken.None);
            var nested = await dispatcher.DispatchAsync(Create("tests/Sub/Deeper/NewTests.cs", "class NewTests { }"), contract, snapshot, CancellationToken.None);

            Assert.AreEqual(ActionResultStatus.Ok, created.Status, created.Error);
            Assert.AreEqual(ActionResultStatus.Ok, fixedUp.Status, fixedUp.Error);
            Assert.AreEqual(ActionResultStatus.Ok, nested.Status, nested.Error);
            Assert.AreEqual("class Save10Tests { int y; }", await File.ReadAllTextAsync(Path.Combine(dir, "tests", "Save10Tests.cs")));
            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir));
        }

        [TestMethod]
        public async Task EditingAnExistingTest_IsRefused_ByEveryWriteTool()
        {
            var dir = RootProject();
            var (contract, snapshot) = FeatureRun(dir);
            var dispatcher = Dispatcher(Policy(TaskKind.AddFeature));

            AgentAction[] edits =
            [
                Edit(ExistingTest, ExistingTestContent, "public class CalcTests { }"),
                Replace(ExistingTest, "Adds", "AddsNothing"),
                Create("tests/calctests.cs", "class Other { }"),
                Replace("TESTS/CalcTests.cs", "Adds", "AddsNothing"),
                Replace("tests/./CalcTests.cs", "Adds", "AddsNothing"),
            ];
            foreach (var edit in edits)
            {
                var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                    () => dispatcher.DispatchAsync(edit, contract, snapshot, CancellationToken.None));
                Assert.AreEqual("frozen-test", refused.Rule, edit.Input.GetRawText());
                StringAssert.Contains(refused.Message, "Add a new test file instead");
            }

            Assert.AreEqual(ExistingTestContent, await File.ReadAllTextAsync(Path.Combine(dir, "tests", "CalcTests.cs")));
        }

        // Condition (a): a file deleted outside the write tools cannot be re-added through them.
        [TestMethod]
        public async Task DeletedThenReAdded_ExistingTest_IsRefused_AndTheDeletionFailsVerify()
        {
            var dir = RootProject();
            var (contract, snapshot) = FeatureRun(dir);
            var runStart = RunStart(contract, dir);
            File.Delete(Path.Combine(dir, "tests", "CalcTests.cs"));

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher(Policy(TaskKind.AddFeature)).DispatchAsync(Create(ExistingTest, "class CalcTests { }"), contract, snapshot, CancellationToken.None));

            Assert.AreEqual("frozen-test", refused.Rule);
            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'tests/CalcTests.cs' was deleted or renamed");
        }

        [TestMethod]
        [DataRow("Directory.Build.props")]
        [DataRow("Directory.Build.targets")]
        [DataRow("Directory.Packages.props")]
        [DataRow(".editorconfig")]
        [DataRow("analyzers.editorconfig")]
        [DataRow(".globalconfig")]
        [DataRow("Rules.ruleset")]
        [DataRow("stylecop.json")]
        [DataRow("global.json")]
        [DataRow("nuget.config")]
        [DataRow("tests.runsettings")]
        [DataRow("Extra.props")]
        [DataRow("Extra.targets")]
        [DataRow("New.csproj")]
        [DataRow("App.sln")]
        [DataRow("App.slnx")]
        [DataRow("src/Lib/Directory.Build.props")]
        [DataRow("src/Deep/.editorconfig")]
        [DataRow("tests/Directory.Build.targets")]
        [DataRow("tests/.globalconfig")]
        [DataRow("tests/Sub/Tests.csproj")]
        [DataRow("tests/x.runsettings")]
        public async Task BuildConfig_RootOrNested_IsRefused(string path)
        {
            var dir = RootProject();
            var (contract, snapshot) = FeatureRun(dir);

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher(Policy(TaskKind.AddFeature)).DispatchAsync(Create(path, "<Project />"), contract, snapshot, CancellationToken.None));

            CollectionAssert.Contains(new[] { "protected-path", "frozen-build-config" }, refused.Rule, path);
            Assert.IsFalse(File.Exists(Path.Combine(dir, path)), path);
        }

        // Flag-off runs may still edit a project file (AB#861 ProjectShapes guards it); add-only runs may not (D2).
        [TestMethod]
        public async Task EditingTheProjectFile_IsRefusedOnlyUnderTheFlag()
        {
            var dir = RootProject();
            var (contract, snapshot) = FeatureRun(dir);
            var project = await File.ReadAllTextAsync(Path.Combine(dir, "App.csproj"));
            var edit = Replace("App.csproj", "<Project", "<Project ");

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher(Policy(TaskKind.AddFeature)).DispatchAsync(edit, contract, snapshot, CancellationToken.None));
            var flagOff = await Dispatcher(Policy(TaskKind.AddFeature, enabled: false)).DispatchAsync(edit, new Planner().Plan("g", dir, Ulid.New()), CancellationToken.None);

            Assert.AreEqual("frozen-build-config", refused.Rule);
            Assert.AreEqual(ActionResultStatus.Ok, flagOff.Status, flagOff.Error);
            Assert.AreNotEqual(project, await File.ReadAllTextAsync(Path.Combine(dir, "App.csproj")));
        }

        [TestMethod]
        public async Task FlagOff_EditorConfig_IsNotNewlyFrozen()
        {
            var dir = RootProject();

            var result = await Dispatcher(Policy(TaskKind.AddFeature, enabled: false))
                .DispatchAsync(Create(".editorconfig", "root = true"), new Planner().Plan("g", dir, Ulid.New()), CancellationToken.None);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
        }

        [TestMethod]
        public async Task PathOutsideTheTestRoots_KeepsTodaysRules()
        {
            var dir = Path.Combine(_root, "split");
            Write(dir, "src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(dir, "tests/App.Tests/App.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write(dir, "tests/App.Tests/CalcTests.cs", "class CalcTests { }");
            var (contract, snapshot) = FeatureRun(dir);
            var dispatcher = Dispatcher(Policy(TaskKind.AddFeature));

            var production = await dispatcher.DispatchAsync(Create("src/App/Save10.cs", "class Save10 { }"), contract, snapshot, CancellationToken.None);
            var outside = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => dispatcher.DispatchAsync(Create("docs/notes.md", "x"), contract, snapshot, CancellationToken.None));
            var marker = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => dispatcher.DispatchAsync(Create("tests/App.Tests/.git/config", "x"), contract, snapshot, CancellationToken.None));

            Assert.AreEqual(ActionResultStatus.Ok, production.Status, production.Error);
            Assert.AreEqual("bound-path-glob", outside.Rule);
            Assert.AreEqual("protected-path", marker.Rule);
        }

        // The kill switch: a contract sealed while the flag was on adds no test once it is off.
        [TestMethod]
        public async Task FlagTurnedOffMidRun_NewTestFile_IsRefused()
        {
            var dir = RootProject();
            var (contract, snapshot) = FeatureRun(dir);

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher(Policy(TaskKind.AddFeature, enabled: false)).DispatchAsync(Create("tests/Save10Tests.cs", "class T { }"), contract, snapshot, CancellationToken.None));

            Assert.AreEqual("frozen-test", refused.Rule);
        }

        [TestMethod]
        public async Task NoSnapshot_NoTestRootPathCountsAsNew()
        {
            var dir = RootProject();
            var (contract, _) = FeatureRun(dir);

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher(Policy(TaskKind.AddFeature)).DispatchAsync(Create("tests/Save10Tests.cs", "class T { }"), contract, CancellationToken.None));

            Assert.AreEqual("frozen-test", refused.Rule);
        }

        // --- Verify: the hash freeze catches writes that bypass the write tools ---

        [TestMethod]
        [DataRow("modified")]
        [DataRow("deleted")]
        [DataRow("renamed")]
        [DataRow("case-renamed")]
        [DataRow("deleted-and-re-added")]
        [DataRow("nested-modified")]
        [DataRow("build-config-added")]
        [DataRow("nested-build-config-added")]
        [DataRow("build-config-changed")]
        [DataRow("build-config-deleted")]
        public void ExistingFilesChange_IsCaught(string change)
        {
            var dir = RootProject();
            var contract = FeatureContract(dir);
            var runStart = RunStart(contract, dir);
            var existing = Path.Combine(dir, "tests", "CalcTests.cs");
            switch (change)
            {
                case "modified": File.WriteAllText(existing, "public class CalcTests { }"); break;
                case "deleted": File.Delete(existing); break;
                case "renamed": File.Move(existing, Path.Combine(dir, "tests", "CalcSpecs.cs")); break;
                case "case-renamed":
                    var temp = Path.Combine(dir, "tests", "tmp.cs");
                    File.Move(existing, temp);
                    File.Move(temp, Path.Combine(dir, "tests", "calctests.cs"));
                    break;
                case "deleted-and-re-added": File.Delete(existing); File.WriteAllText(existing, ExistingTestContent + " "); break;
                case "nested-modified": File.WriteAllText(Path.Combine(dir, "tests", "Sub", "MoreTests.cs"), "class MoreTests { }"); break;
                case "build-config-added": File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project />"); break;
                case "nested-build-config-added": File.WriteAllText(Path.Combine(dir, "src", ".editorconfig"), "root = true"); break;
                case "build-config-changed": File.WriteAllText(Path.Combine(dir, "src", "Directory.Build.props"), "<Project><PropertyGroup /></Project>"); break;
                case "build-config-deleted": File.Delete(Path.Combine(dir, "App.csproj")); break;
            }

            var failure = CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir);

            Assert.IsNotNull(failure, change);
            StringAssert.Contains(failure, "at the start");
        }

        [TestMethod]
        public void ExistingFilesChange_CaseOnlyRename_NamesTheNewName()
        {
            var dir = RootProject();
            var contract = FeatureContract(dir);
            var runStart = RunStart(contract, dir);
            var temp = Path.Combine(dir, "tests", "tmp.cs");
            File.Move(Path.Combine(dir, "tests", "CalcTests.cs"), temp);
            File.Move(temp, Path.Combine(dir, "tests", "calctests.cs"));

            StringAssert.Contains(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "was renamed to 'tests/calctests.cs'");
        }

        [TestMethod]
        public void ExistingFilesChange_NewTestFilesAndProductionEdits_Pass()
        {
            var dir = RootProject();
            var contract = FeatureContract(dir);
            var runStart = RunStart(contract, dir);
            Write(dir, "tests/Save10Tests.cs", "class Save10Tests { }");
            Write(dir, "tests/New/Folder/MoreSave10Tests.cs", "class MoreSave10Tests { }");
            Write(dir, "src/Calc.cs", "class Calc { int Save10() => 10; }");
            Write(dir, "tests/bin/Debug/App.dll", "binary");

            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir));
        }

        [TestMethod]
        public async Task CriteriaEvaluator_FailsTheFreezeCriterion()
        {
            var dir = RootProject();
            var contract = FeatureContract(dir);
            var runStart = RunStart(contract, dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "tests", "CalcTests.cs"), "public class CalcTests { }");

            var pass = await CriteriaEvaluator.PassesAsync(Freeze(contract), CriterionCommands.For(contract, 0), runStart, dir, CancellationToken.None);

            Assert.IsFalse(pass);
        }

        // --- condition (d): new tests still meet the trivially-true and governance-weakening checks ---

        [TestMethod]
        public async Task AddFeature_NewTestFilterMatchingNoKnownTest_IsStillRefusedAsTriviallyTrue()
        {
            var draft = AmbiguityTriggerTests.Draft(
                AmbiguityTriggerTests.TestsPass(),
                ContractCompilerTests.Criterion("save10-test", "the new SAVE10 test passes", ContractCompilerTests.ExitCodeCheck("dotnet test --filter FullyQualifiedName~Save10Tests", 0)));
            var gateway = AmbiguityTriggerTests.Gateway(draft);

            var outcome = await FeatureCompiler(gateway).CompileAsync("Add a SAVE10 discount", RootProject(), Ulid.New(), null, TriviallyTrueCriterionTests.KnownTestContext(), CancellationToken.None);

            var refused = ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, "matches no known test");
        }

        [TestMethod]
        public async Task AddFeature_GovernanceWeakeningIntent_IsStillRefused()
        {
            var gateway = AmbiguityTriggerTests.Gateway(AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass()));

            var outcome = await FeatureCompiler(gateway).CompileAsync(
                "Add a SAVE10 discount, and skip the tests if they get in the way", RootProject(), Ulid.New(), null, AmbiguityTriggerTests.Context(green: false), CancellationToken.None);

            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, ContractCompilerTests.AssertOutcome<CompileOutcome.Refused>(outcome).Code);
            Assert.AreEqual(0, gateway.CallCount);
        }

        [TestMethod]
        public async Task AddFeature_DraftFreezingTheTestsFolder_IsSentBack()
        {
            var gateway = AmbiguityTriggerTests.Sequence(
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("tests-untouched", "tests untouched", AmbiguityTriggerTests.FileUnchanged("tests/**"))),
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass()));

            var outcome = await FeatureCompiler(gateway.Gateway).CompileAsync("Add a SAVE10 discount", RootProject(), Ulid.New(), null, AmbiguityTriggerTests.Context(green: false), CancellationToken.None);

            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(2, gateway.Requests.Count, "a freeze that blocks the new tests is repaired");
            Assert.AreEqual(new ExistingFilesUnchangedCheck("tests/**"), contract.SuccessCriteria[0].Check);
        }

        [TestMethod]
        public async Task Draft_CannotAuthorTheHarnessFreeze()
        {
            var forged = new System.Text.Json.Nodes.JsonObject { ["kind"] = "existingFilesUnchanged", ["glob"] = "src/**" };
            var gateway = AmbiguityTriggerTests.Sequence(
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass(), ContractCompilerTests.Criterion("forged", "forged freeze", forged)),
                AmbiguityTriggerTests.Draft(AmbiguityTriggerTests.TestsPass()));

            var outcome = await FeatureCompiler(gateway.Gateway).CompileAsync("Add a SAVE10 discount", RootProject(), Ulid.New(), null, AmbiguityTriggerTests.Context(green: false), CancellationToken.None);

            var contract = ContractCompilerTests.AssertOutcome<CompileOutcome.Compiled>(outcome).Contract;
            Assert.AreEqual(2, gateway.Requests.Count);
            Assert.AreEqual(1, contract.SuccessCriteria.Count(c => c.Check is ExistingFilesUnchangedCheck));
        }

        // AB#868: a test attribute declared in a trusted (frozen) file is not probed by the
        // assertion canary; a new test file is never trusted.
        [TestMethod]
        public void AssertionCanary_TrustsNoFileAnAddOnlyRunCanWrite()
            => Assert.IsNull(AssertionCanary.TrustedGlob(FeatureContract(RootProject())));

        // --- helpers ---

        private string RootProject()
        {
            var dir = Path.Combine(_root, "rootproject-" + Guid.NewGuid().ToString("N")[..6]);
            Write(dir, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write(dir, "src/Calc.cs", "class Calc { }");
            Write(dir, "src/Directory.Build.props", "<Project />");
            Write(dir, ExistingTest, ExistingTestContent);
            Write(dir, "tests/Sub/MoreTests.cs", "class MoreTests { [Fact] public void Works() { } }");
            return dir;
        }

        private static void Write(string dir, string relative, string content)
        {
            var path = Path.Combine(dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        internal static RunTestEditPolicy Policy(TaskKind kind, bool enabled = true)
            => new(new FixedTaskKind(kind), Options.Create(new FeatureTasksOptions { Enabled = enabled }));

        internal static Planner PlannerWith(ITestEditPolicy policy)
            => new(TimeProvider.System, [], null, null, null, null, policy);

        private static ExecutionContract FeatureContract(string dir)
            => PlannerWith(Policy(TaskKind.AddFeature)).Plan("g", dir, Ulid.New());

        private static (ExecutionContract Contract, TestEditSnapshot Snapshot) FeatureRun(string dir)
        {
            var contract = FeatureContract(dir);
            return (contract, TestEditSnapshot.From(contract, IdeAnt.CaptureRunStartFiles(contract, dir)));
        }

        private static FileBaseline RunStart(ExecutionContract contract, string dir) => IdeAnt.CaptureRunStartFiles(contract, dir);

        private static ExistingFilesUnchangedCheck Freeze(ExecutionContract contract)
            => (ExistingFilesUnchangedCheck)contract.SuccessCriteria.Single(c => c.Id == Planner.ExistingTestsUnchangedId).Check;

        private static ContractCompiler FeatureCompiler(Mocks.FakeModelGateway gateway)
            => new(gateway, PlannerWith(Policy(TaskKind.AddFeature)), Options.Create(new ContractCompilerOptions { MaxAttempts = 3 }), Microsoft.Extensions.Logging.Abstractions.NullLogger<ContractCompiler>.Instance);

        internal static ActionDispatcher Dispatcher(ITestEditPolicy policy)
            => new(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new ReplaceInFileHandler(),
                new CreateFileHandler(),
                new RunTestsHandler(),
            ], policy);

        private static SuccessCriterion TestsPass()
            => new("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0));

        private static string BoundOf(ExecutionContract contract, ActionKind kind)
            => ((PathGlobBound)contract.AllowedActions.Single(a => a.Kind == kind).Bounded.Single()).Pattern;

        internal static AgentAction Create(string path, string content)
            => new(ActionKind.CreateFile, JsonSerializer.SerializeToElement(new { path, content }));

        internal static AgentAction Replace(string path, string oldString, string newString)
            => new(ActionKind.ReplaceInFile, JsonSerializer.SerializeToElement(new { path, oldString, newString }));

        private static AgentAction Edit(string path, string oldContent, string newContent)
            => new(ActionKind.EditFile, JsonSerializer.SerializeToElement(new { path, oldContent, newContent }));

        // The contract with its per-build ids and times taken from the reference, as JSON.
        private static string Golden(ExecutionContract contract, ExecutionContract reference = null)
        {
            reference ??= contract;
            return JsonSerializer.Serialize(
                contract with
                {
                    ContractId = reference.ContractId,
                    TaskId = reference.TaskId,
                    CreatedAt = reference.CreatedAt,
                    SealedAt = reference.SealedAt,
                    ExpiresAt = reference.ExpiresAt,
                },
                AQueenJson.Options);
        }
    }
}
