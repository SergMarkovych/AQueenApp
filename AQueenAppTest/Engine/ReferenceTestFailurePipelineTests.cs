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
    // AB#38 — integration test for the ref-test-failure pipeline introduced
    // by AB#23 P2 + AB#35: the components have unit tests in isolation but
    // were never exercised together. This test runs all three concrete
    // components against a real temp working dir + real subprocess (cmd /c
    // exit 1) and asserts the Healer artifact lands on disk with the
    // expected payload.
    //
    // Components under test:
    //   ReferenceTestsRunner (real) ->
    //   Queen.SynthesizeReferenceTestFailure (real, static helper) ->
    //   Healer (real) ->
    //   RunStore (real, temp dir) -> runs/<runId>/artifacts/failure.json
    //
    // Bypasses Queen.RunAsync's full orchestration (Planner + Ant + Critic
    // + DiffSnapshotter + SemanticGrader) because those need fake gateways
    // and a real fixture project — out of scope for this integration test.
    // The synthesize-then-Healer path is the bit AB#35 added and that the
    // existing unit tests don't cover end-to-end.
    [TestClass]
    public class ReferenceTestFailurePipelineTests
    {
        private string _tempRoot = string.Empty;
        private string _runsRoot = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "aqueen-pipeline-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            _runsRoot = Path.Combine(_tempRoot, "runs");
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempRoot))
            {
                try { Directory.Delete(_tempRoot, recursive: true); } catch { }
            }
        }

        [TestMethod]
        public async Task ReferenceTestFailure_FlowsAllTheWayToHealerArtifact()
        {
            // Working dir is empty (the agent did nothing significant).
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);

            // Hidden reference test source — sentinel file so the mirror has
            // something to copy. The Command exits 1 so the runner reports Fail.
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");

            var runId = Ulid.New();
            var contract = BuildContractWithReferenceTests(workingDir, refSource, runId);
            var antCriteria = new List<CriterionResult>
            {
                // Simulates Ant's optimistic in-loop pass — its own tests passed.
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            };

            // Step 1: ReferenceTestsRunner runs the hidden Command (exit 1) and
            // returns Fail for the ref-tests criterion.
            var runner = RunnerAllowingCmd();
            var augmented = await runner.RunAsync(contract, antCriteria, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, augmented[0].Status,
                "Runner must report Fail when the reference-test Command exits non-zero");

            // Step 2: Queen synthesizes FailureHandling because Ant returned
            // no FailureHandling (its loop was happy) but the augmented criteria
            // contain a Fail.
            var failure = Queen.SynthesizeReferenceTestFailure(
                ledger: [],
                augmentedCriteria: augmented);

            Assert.AreEqual(StopCondition.VerificationFailed, failure.StopCondition);
            Assert.IsTrue(failure.HealerCandidate);

            // Step 3: Healer writes the failure.json artifact via RunStore.
            var runStore = new RunStore(_runsRoot);
            var healer = new Healer(runStore);
            await healer.HandleAsync(failure, contract, CancellationToken.None);

            // Final assert: the artifact lands at the expected path with
            // recoverable payload.
            var artifactPath = Path.Combine(_runsRoot, runId.Value, "artifacts", "failure.json");
            Assert.IsTrue(File.Exists(artifactPath),
                $"Healer must write failure.json at {artifactPath}");

            var artifactJson = await File.ReadAllTextAsync(artifactPath);
            using var doc = JsonDocument.Parse(artifactJson);
            var root = doc.RootElement;

            Assert.AreEqual("verificationFailed",
                root.GetProperty("stopCondition").GetString(),
                "Artifact StopCondition must round-trip as the snake_case wire form");

            var observed = root.GetProperty("capturedObservedState");
            Assert.AreEqual("v1-reference-tests-failure",
                observed.GetProperty("schemaRef").GetString());

            var failedCriteria = observed.GetProperty("payload")
                .GetProperty("failedCriteria")
                .EnumerateArray()
                .Select(e => e.GetString())
                .ToList();
            CollectionAssert.Contains(failedCriteria, "ref-tests",
                "Failed criterion id must appear in the artifact payload for forensic recovery");
        }

        [TestMethod]
        public async Task ReferenceTestPass_DoesNotFireHealerPath()
        {
            // Inverse of the failure case: when the hidden tests pass (exit 0),
            // augmented criteria contain no Fail, Queen does NOT synthesize a
            // FailureHandling, Healer should never run, no artifact lands.
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");

            // AB#863: a pass needs positive evidence (every listed test ran and passed), so the
            // suite is a scripted dotnet test with a TRX, and the run-start capture is journaled.
            var runId = Ulid.New();
            var contract = BuildContractWithReferenceTests(workingDir, refSource, runId, command: "dotnet test");
            var antCriteria = new List<CriterionResult>
            {
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            };
            await JournalRunStartAsync(runId);

            var runner = new ReferenceTestsRunner(
                new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [_tempRoot], AllowedCommands = ["dotnet test"] })),
                Options.Create(new ContractCompilerOptions()),
                NullLogger<ReferenceTestsRunner>.Instance,
                launcher: TestBase.ScriptedLauncher.Suite(0, string.Empty, ("A.B.First", "Passed")),
                runStore: new RunStore(_runsRoot));
            var augmented = await runner.RunAsync(contract, antCriteria, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Pass, augmented[0].Status);

            // Queen's gate: only synthesize when finalResult would be patched
            // to Failure. With no Fail in augmented, the gate is false.
            var anyFail = augmented.Any(c => c.Status == CriterionStatus.Fail);
            Assert.IsFalse(anyFail, "Pass path must not trigger the synthesize-and-heal branch");

            // No artifact should land.
            var artifactPath = Path.Combine(_runsRoot, runId.Value, "artifacts", "failure.json");
            Assert.IsFalse(File.Exists(artifactPath),
                "Healer must not write failure.json on the Pass path");
        }

        // AB#818: the runner copies only from a holdout root and runs only an allowlisted
        // command. These tests drive the exit code through cmd, so they allow it here.
        private ReferenceTestsRunner RunnerAllowingCmd() => new(
            new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [_tempRoot], AllowedCommands = ["cmd /c"] })),
            Options.Create(new ContractCompilerOptions()),
            NullLogger<ReferenceTestsRunner>.Instance);

        // The run-start capture and file manifest IdeAnt journals at step 0; this working dir is
        // empty.
        private async Task JournalRunStartAsync(Ulid runId)
        {
            var store = new RunStore(_runsRoot);
            await store.AppendActivityAsync(
                new ActivityJournalEntry(runId, 0, JournaledRunStartBaseline.CaptureKind, JsonSerializer.Serialize(new RunStartCapture([], [], 0, "dotnet test", 0), AQueenJson.Options), DateTimeOffset.UtcNow),
                JournaledRunStartBaseline.CaptureKey(0),
                CancellationToken.None);
            await store.AppendActivityAsync(
                new ActivityJournalEntry(runId, 0, RunStartTree.ManifestKind, JsonSerializer.Serialize(new Dictionary<string, string>(), AQueenJson.Options), DateTimeOffset.UtcNow),
                CancellationToken.None);
        }

        private static ExecutionContract BuildContractWithReferenceTests(
            string workingDir,
            string refSource,
            Ulid runId,
            string command = "cmd /c exit 1")
        {
            var emptyObj = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionContract(
                ContractId: Ulid.New(),
                RunId: runId,
                TaskId: Ulid.New(),
                ParentContractId: null,
                Goal: "Make Calculator.Add handle negatives correctly.",
                Environment: new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
                SuccessCriteria:
                [
                    new SuccessCriterion("ref-tests", "hidden reference tests pass",
                        new ReferenceTestsCheck(refSource, command, 0)),
                ],
                FailureConditions: [],
                VerificationRules: [],
                AllowedActions: [],
                ForbiddenActions: [],
                ObservationSchema: emptyObj,
                MaxSteps: 12,
                Timeout: Duration.Parse("PT5M"),
                TokenBudget: 200000,
                CostBudget: new Money("USD", "1.00"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(5));
        }
    }
}
