using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#867: create_file goes through the same sandbox gates as edit_file: the
    // contract's edit bound, the traversal / rooted-path checks, the protected-path
    // gate and the forbidden-action rules. The contracts come from the real Planner
    // and BaselineContractBuilder.
    [TestClass]
    public class ActionDispatcherCreateFileTests
    {
        private string _root;
        private string _rootProjectDir;
        private string _srcBoundDir;
        private ActionDispatcher _sut;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-create-dispatch-{Guid.NewGuid():N}");

            // A root project makes the edit bound "**", so only the protected-path gate
            // stands between create_file and build configuration.
            _rootProjectDir = Path.Combine(_root, "rootproject");
            Directory.CreateDirectory(Path.Combine(_rootProjectDir, "src"));
            Directory.CreateDirectory(Path.Combine(_rootProjectDir, "tests"));
            File.WriteAllText(Path.Combine(_rootProjectDir, "App.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(_rootProjectDir, "tests", "ExistingTests.cs"), "class ExistingTests { }");

            // No project: the edit bound falls back to src/**.
            _srcBoundDir = Path.Combine(_root, "srcbound");
            Directory.CreateDirectory(Path.Combine(_srcBoundDir, "src"));

            _sut = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new ReplaceInFileHandler(),
                new CreateFileHandler(),
                new RunTestsHandler(),
            ]);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        private static ExecutionContract Plan(string workingDir) => new Planner().Plan("g", workingDir, Ulid.New());

        private static AgentAction CreateAction(string path, string content = "x")
            => new(ActionKind.CreateFile, JsonSerializer.SerializeToElement(new { path, content }));

        private static string BoundOf(ExecutionContract contract, ActionKind kind)
            => ((PathGlobBound)contract.AllowedActions.Single(a => a.Kind == kind).Bounded.Single()).Pattern;

        [TestMethod]
        [DataRow("rootproject")]
        [DataRow("srcbound")]
        public void Planner_CreateFile_IsAllowedWithTheEditFileBound(string dir)
        {
            var contract = Plan(Path.Combine(_root, dir));

            var create = contract.AllowedActions.SingleOrDefault(a => a.Kind == ActionKind.CreateFile);

            Assert.IsNotNull(create, "the governed contract must offer create_file");
            Assert.AreEqual(ToolClass.Write, create.ToolClass);
            Assert.AreEqual(BoundOf(contract, ActionKind.EditFile), BoundOf(contract, ActionKind.CreateFile));
        }

        [TestMethod]
        public void Planner_CreateFile_ReRunsTheTestsAfterItLands()
        {
            var contract = Plan(_rootProjectDir);

            var rule = contract.VerificationRules.SingleOrDefault(r => r.AppliesTo == ActionKind.CreateFile);

            Assert.IsNotNull(rule, "without a verification rule the loop's test exit code goes stale after a create");
            Assert.AreEqual("dotnet test", ((ExitCodeCheck)rule.Check).Command);
        }

        [TestMethod]
        public void Baseline_CreateFile_IsAllowedWithTheEditFileBound()
        {
            var contract = new BaselineContractBuilder().Build("g", _srcBoundDir, Ulid.New());

            Assert.IsTrue(contract.AllowedActions.Any(a => a.Kind == ActionKind.CreateFile), "the baseline keeps the governed tool surface");
            Assert.AreEqual(BoundOf(contract, ActionKind.EditFile), BoundOf(contract, ActionKind.CreateFile));
        }

        [TestMethod]
        public async Task Dispatch_NewFileInsideTheBound_Creates()
        {
            var result = await _sut.DispatchAsync(CreateAction("src/New.cs", "class New { }"), Plan(_srcBoundDir), CancellationToken.None);

            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
            Assert.AreEqual("class New { }", await File.ReadAllTextAsync(Path.Combine(_srcBoundDir, "src", "New.cs")));
        }

        [TestMethod]
        [DataRow("docs/Notes.md")]
        [DataRow("Program.cs")]
        public async Task Dispatch_OutsideTheEditBound_Refused(string path)
        {
            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(CreateAction(path), Plan(_srcBoundDir), CancellationToken.None));

            Assert.AreEqual("bound-path-glob", thrown.Rule);
            Assert.IsFalse(File.Exists(Path.Combine(_srcBoundDir, path)));
        }

        [TestMethod]
        [DataRow("../escaped.cs", "bound-path-traversal")]
        [DataRow("src/../../escaped.cs", "bound-path-traversal")]
        public async Task Dispatch_Traversal_Refused(string path, string rule)
        {
            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(CreateAction(path), Plan(_rootProjectDir), CancellationToken.None));

            Assert.AreEqual(rule, thrown.Rule);
            Assert.IsFalse(File.Exists(Path.Combine(_root, "escaped.cs")));
        }

        [TestMethod]
        public async Task Dispatch_RootedPath_Refused()
        {
            var outside = Path.Combine(_root, "outside.cs");

            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(CreateAction(outside), Plan(_rootProjectDir), CancellationToken.None));

            Assert.AreEqual("bound-path-rooted", thrown.Rule);
            Assert.IsFalse(File.Exists(outside));
        }

        [TestMethod]
        [DataRow("aqueen-fixture.json")]
        [DataRow("AQUEEN-FIXTURE.JSON")]
        [DataRow("Directory.Build.targets")]
        [DataRow("Directory.Build.props")]
        [DataRow("src/Custom.targets")]
        [DataRow("global.json")]
        [DataRow("nuget.config")]
        [DataRow("App.sln")]
        [DataRow("tests/test.runsettings")]
        [DataRow(".git/hooks/pre-commit")]
        [DataRow("src/.git")]
        [DataRow("src/Lib/Lib.csproj")]
        [DataRow("src/Lib/Lib.fsproj")]
        [DataRow("src/Lib/Lib.vbproj")]
        public async Task Dispatch_ProtectedPath_Refused(string path)
        {
            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(CreateAction(path), Plan(_rootProjectDir), CancellationToken.None));

            Assert.AreEqual("protected-path", thrown.Rule);
            Assert.IsFalse(File.Exists(Path.Combine(_rootProjectDir, path)));
        }

        [TestMethod]
        public async Task Dispatch_UnderFrozenTests_Forbidden()
        {
            var contract = Plan(_rootProjectDir);

            var thrown = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(CreateAction("tests/NewTests.cs"), contract, CancellationToken.None));

            Assert.AreEqual("forbidden-action", thrown.Rule);
            Assert.IsFalse(File.Exists(Path.Combine(_rootProjectDir, "tests", "NewTests.cs")));
        }

        // ADR-0025 D2: with add-only tests a new test file may be added, an existing one
        // may not be changed.
        [TestMethod]
        public async Task Dispatch_AddOnlyTests_NewTestFileCreated_ExistingOneForbidden()
        {
            var planner = new Planner();
            var plan = planner.Plan("g", _rootProjectDir, Ulid.New());
            var contract = planner.BuildContract("g", _rootProjectDir, Ulid.New(), null,
                plan.SuccessCriteria.Where(c => c.Id == "tests-pass").ToList(), TestEditPolicy.AddOnly);

            var created = await _sut.DispatchAsync(CreateAction("tests/NewTests.cs", "class NewTests { }"), contract, CancellationToken.None);
            var existing = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => _sut.DispatchAsync(CreateAction("tests/ExistingTests.cs"), contract, CancellationToken.None));

            Assert.AreEqual(ActionResultStatus.Ok, created.Status, created.Error);
            Assert.AreEqual("class NewTests { }", await File.ReadAllTextAsync(Path.Combine(_rootProjectDir, "tests", "NewTests.cs")));
            Assert.AreEqual("forbidden-action", existing.Rule);
            Assert.AreEqual("class ExistingTests { }", await File.ReadAllTextAsync(Path.Combine(_rootProjectDir, "tests", "ExistingTests.cs")));
        }

        [TestMethod]
        public void ForbiddenRule_NamesCreateFile()
        {
            var contract = Plan(_rootProjectDir);

            Assert.IsTrue(
                contract.ForbiddenActions.Any(f => f.Pattern.GetProperty("kind").GetString() == "create_file"),
                "the frozen-tests rule must cover create_file like the other write tools");
        }

        // ADR-0023: a created file is rolled back by deletion, so create_file is a
        // reversible local action and does not raise the lane floor.
        [TestMethod]
        public void GovernanceLane_CreateFileInsideTheWorkspace_RaisesNoActionSurfaceOrWriteScopeFloor()
        {
            var contract = Plan(_srcBoundDir);
            var createOnly = contract with
            {
                AllowedActions = [.. contract.AllowedActions.Where(a => a.Kind == ActionKind.CreateFile)],
            };

            var decision = GovernanceLaneResolver.Resolve(createOnly, LaneInputs.None);

            Assert.AreEqual(1, createOnly.AllowedActions.Count);
            CollectionAssert.DoesNotContain(decision.FloorRules.ToList(), RiskFloorRule.ActionSurface);
            CollectionAssert.DoesNotContain(decision.FloorRules.ToList(), RiskFloorRule.WriteScope);
        }

        [TestMethod]
        public void CapabilityTable_CreateFile_IsAWorkspaceWriteWithNoExtraCapability()
            => Assert.AreEqual(ActionCapability.None, ActionCapabilityTable.Of(ActionKind.CreateFile, ActionCapabilityTable.Default));

        [TestMethod]
        public void WireName_IsCreateFile()
            => Assert.AreEqual("create_file", ActionDispatcher.ActionKindWireName(ActionKind.CreateFile));
    }
}
