using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Repair;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0010 phase 3 (AB#39): Planner reads aqueen-fixture.json from the
    // workingDir to decide the contract shape. Without the marker it emits
    // the standard 2-criterion contract; with the marker (fixtureType =
    // ambiguous-goal) it emits a single ReferenceTestsCheck-bearing
    // criterion, drops tests-untouched + the edit_file forbidden-pattern,
    // and widens the edit_file bound to "**" so the agent may author tests.
    [TestClass]
    public class PlannerAmbiguousFixtureTests
    {
        private string _tempDir = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "aqueen-planner-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch { }
            }
        }

        [TestMethod]
        public void Plan_NoFixtureMarker_EmitsStandardContract()
        {
            // No aqueen-fixture.json in workingDir — Planner falls back to
            // the v1 standard shape (2 criteria, FileUnchangedCheck failure
            // condition, forbidden edit under tests/**).
            var planner = new Planner();

            var contract = planner.Plan("Make the failing test pass.", _tempDir, Ulid.New());

            Assert.AreEqual(2, contract.SuccessCriteria.Count);
            Assert.IsTrue(contract.SuccessCriteria.Any(c => c.Id == "tests-pass"));
            Assert.IsTrue(contract.SuccessCriteria.Any(c => c.Id == "tests-untouched"));
            Assert.AreEqual(1, contract.FailureConditions.Count);
            Assert.AreEqual(3, contract.ForbiddenActions.Count);
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is ReferenceTestsCheck));
        }

        [TestMethod]
        public void Plan_AmbiguousGoalMarker_EmitsReferenceTestsContract()
        {
            // Marker present + fixtureType=ambiguous-goal -> contract carries
            // a single ReferenceTestsCheck criterion, no tests-untouched,
            // no edit-tests forbidden pattern.
            var refSource = Path.Combine(_tempDir, "..", "reference-tests-elsewhere");
            WriteFixtureMarker(_tempDir, fixtureType: "ambiguous-goal",
                referenceTestsSource: refSource,
                referenceTestsCommand: "dotnet test",
                referenceTestsExpectedExit: 0);
            var planner = PlannerWithTempHoldoutRoot();

            var contract = planner.Plan(
                "Make Calculator.Add handle negative operands correctly.",
                _tempDir,
                Ulid.New());

            Assert.AreEqual(1, contract.SuccessCriteria.Count);
            var crit = contract.SuccessCriteria[0];
            Assert.AreEqual("ref-tests-pass", crit.Id);
            Assert.IsInstanceOfType<ReferenceTestsCheck>(crit.Check);
            var rt = (ReferenceTestsCheck)crit.Check;
            Assert.AreEqual(refSource, rt.Source);
            Assert.AreEqual("dotnet test", rt.Command);
            Assert.AreEqual(0, rt.Expected);

            // ADR-0010 explicitly drops these for ambiguous-goal fixtures.
            Assert.AreEqual(0, contract.FailureConditions.Count);
            Assert.AreEqual(0, contract.ForbiddenActions.Count);
        }

        [TestMethod]
        public void Plan_AmbiguousGoalMarker_WidensEditFileBoundToAllowTests()
        {
            // The agent may author tests; the edit_file action bound must
            // permit paths outside src/.
            WriteFixtureMarker(_tempDir, fixtureType: "ambiguous-goal",
                referenceTestsSource: Path.Combine(_tempDir, "..", "ref"),
                referenceTestsCommand: "dotnet test",
                referenceTestsExpectedExit: 0);
            var planner = PlannerWithTempHoldoutRoot();

            var contract = planner.Plan("g", _tempDir, Ulid.New());

            var editAction = contract.AllowedActions.First(a => a.Kind == ActionKind.EditFile);
            var bound = (PathGlobBound)editAction.Bounded[0];
            Assert.AreEqual("**", bound.Pattern,
                "edit_file bound must widen to ** for ambiguous-goal fixtures");
        }

        [TestMethod]
        public void Plan_MalformedFixtureMarker_FallsBackToStandardContract()
        {
            // Corrupt JSON -> Planner ignores marker, falls back to standard.
            // Loud failures here would make the bench harness fragile.
            File.WriteAllText(Path.Combine(_tempDir, "aqueen-fixture.json"), "{not-valid-json");
            var planner = new Planner();

            var contract = planner.Plan("g", _tempDir, Ulid.New());

            Assert.AreEqual(2, contract.SuccessCriteria.Count);
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is ReferenceTestsCheck));
        }

        [TestMethod]
        public void Plan_MarkerMissingReferenceSource_FallsBackToStandardContract()
        {
            // Marker exists but referenceTestsSource is empty -> can't emit a
            // valid ReferenceTestsCheck; safer to fall back than to ship
            // a contract that would trip the sandbox-leak validator at seal time.
            File.WriteAllText(Path.Combine(_tempDir, "aqueen-fixture.json"),
                """{"fixtureType":"ambiguous-goal","referenceTestsSource":"","referenceTestsCommand":"dotnet test","referenceTestsExpectedExit":0}""");
            var planner = new Planner();

            var contract = planner.Plan("g", _tempDir, Ulid.New());

            Assert.AreEqual(2, contract.SuccessCriteria.Count);
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is ReferenceTestsCheck));
        }

        [TestMethod]
        public void Plan_AmbiguousGoalContract_PassesContractValidator()
        {
            // Sandbox-leak invariant from AB#23 P1: referenceTestsSource MUST
            // be outside workingDir. Verify the Planner's emitted contract
            // survives ContractValidator.
            var refSource = Path.Combine(_tempDir, "..", "outside-reference-tests");
            Directory.CreateDirectory(refSource);
            WriteFixtureMarker(_tempDir, fixtureType: "ambiguous-goal",
                referenceTestsSource: refSource,
                referenceTestsCommand: "dotnet test",
                referenceTestsExpectedExit: 0);
            var planner = PlannerWithTempHoldoutRoot();

            var contract = planner.Plan("g", _tempDir, Ulid.New());
            var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);

            Assert.AreEqual(0, violations.Count,
                $"Planner must emit a contract that passes the sandbox-leak validator. Violations: {string.Join("; ", violations)}");
        }

        // AB#818: fixture reference tests are admitted only from a holdout root. These
        // markers point beside the temp working dir, so the temp dir is the root here.
        private static Planner PlannerWithTempHoldoutRoot() => new(
            TimeProvider.System,
            [],
            null,
            null,
            new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [Path.GetTempPath()] })),
            NullLogger<Planner>.Instance);

        private static void WriteFixtureMarker(
            string dir,
            string fixtureType,
            string referenceTestsSource,
            string referenceTestsCommand,
            int referenceTestsExpectedExit)
        {
            var json = JsonSerializer.Serialize(new
            {
                schemaVersion = "1",
                fixtureType,
                referenceTestsSource,
                referenceTestsCommand,
                referenceTestsExpectedExit,
            });
            File.WriteAllText(Path.Combine(dir, "aqueen-fixture.json"), json);
        }
    }
}
