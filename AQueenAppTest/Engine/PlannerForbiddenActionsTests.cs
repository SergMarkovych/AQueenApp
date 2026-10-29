using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // The standard contract derives its tests/** forbidden rules from the
    // allowed-action surface: every path-targeting write tool gets one, so a new
    // write tool cannot slip past the forbidden gate when the editable bound is "**".
    [TestClass]
    public class PlannerForbiddenActionsTests
    {
        private string _tempDir = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "aqueen-planner-forbidden-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public void Plan_StandardContract_ForbidsTestsForEveryPathTargetingWriteTool()
        {
            var planner = new Planner();

            var contract = planner.Plan("Make the failing test pass.", _tempDir, Ulid.New());
            var writeKinds = contract.AllowedActions
                .Where(a => a.ToolClass == ToolClass.Write && a.Bounded.Any(b => b is PathGlobBound))
                .Select(a => ActionDispatcher.ActionKindWireName(a.Kind))
                .ToList();
            var forbiddenKinds = contract.ForbiddenActions
                .Select(f => f.Pattern.GetProperty("kind").GetString())
                .ToList();

            CollectionAssert.AreEqual(new[] { "edit_file", "replace_in_file", "create_file" }, writeKinds);
            CollectionAssert.AreEqual(writeKinds, forbiddenKinds);
            Assert.IsTrue(
                contract.ForbiddenActions.All(f => string.Equals(
                    f.Pattern.GetProperty("pathGlob").GetString(), "tests/**", StringComparison.Ordinal)),
                "Every generated forbidden rule must target tests/**.");
        }

        [TestMethod]
        public void Plan_StandardContract_PreservesEditFileForbiddenShape()
        {
            var planner = new Planner();

            var contract = planner.Plan("Make the failing test pass.", _tempDir, Ulid.New());
            var editFile = contract.ForbiddenActions[0];

            Assert.AreEqual("edit_file forbidden under tests/**", editFile.Rule);
            Assert.AreEqual("""{"kind":"edit_file","pathGlob":"tests/**"}""", editFile.Pattern.GetRawText());
        }

        [TestMethod]
        public void Plan_AmbiguousGoalContract_HasNoForbiddenActions()
        {
            var marker = JsonSerializer.Serialize(new
            {
                schemaVersion = "1",
                fixtureType = "ambiguous-goal",
                referenceTestsSource = Path.Combine(_tempDir, "..", "ref"),
                referenceTestsCommand = "dotnet test",
                referenceTestsExpectedExit = 0,
            });
            File.WriteAllText(Path.Combine(_tempDir, "aqueen-fixture.json"), marker);

            // AB#818: the marker's source sits beside the temp working dir, so the temp
            // dir is the holdout root that admits it.
            var planner = new Planner(
                TimeProvider.System,
                [],
                null,
                null,
                new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [Path.GetTempPath()] })),
                NullLogger<Planner>.Instance);

            var contract = planner.Plan("g", _tempDir, Ulid.New());
            var writeToolCount = contract.AllowedActions.Count(a => a.ToolClass == ToolClass.Write);

            Assert.AreEqual(4, writeToolCount, "edit_file, replace_in_file, create_file and ask_owner are write-class.");
            Assert.AreEqual(0, contract.ForbiddenActions.Count);
        }
    }
}
