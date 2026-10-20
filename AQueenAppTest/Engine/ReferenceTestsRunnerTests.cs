using System.Text.Json;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class ReferenceTestsRunnerTests
    {
        private readonly ReferenceTestsRunner _sut = new(Options.Create(new ContractCompilerOptions()));
        private string _tempRoot = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "aqueen-reftests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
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
        public async Task RunAsync_NoReferenceTestsCriteria_PassesThrough()
        {
            var contract = MinimalContract(_tempRoot, successCriteria:
            [
                new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("tests-pass", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreSame(antResults, result, "No reference-test criteria — should pass-through the input reference");
        }

        [TestMethod]
        public async Task RunAsync_ReferenceTestsSourceInsideWorkingDir_FailsCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var badSource = Path.Combine(workingDir, "hidden");
            Directory.CreateDirectory(badSource);

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(badSource, "dotnet test", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Pass), // Ant said pass but the contract is invalid
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status,
                "Sandbox-leak violation must override Ant's optimistic Pass");
        }

        [TestMethod]
        public async Task RunAsync_ReferenceSourceDirMissing_FailsCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var nonExistentSource = Path.Combine(_tempRoot, "does-not-exist");

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(nonExistentSource, "dotnet test", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
        }

        [TestMethod]
        public async Task RunAsync_ReferenceTestsExitZero_PassesCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            // Drop a sentinel file so MirrorDirectory has something to copy.
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "ref-tests-content");

            // Use a portable command that always exits 0 — `cmd /c exit 0` on
            // Windows. Cross-platform alternative: use the dotnet host with a
            // no-op command. For this v1 test we lean on cmd since the rest of
            // AQueen is Windows-bound by ADR-0001.
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Fail),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Pass, result[0].Status);
            // Mirror happened: marker.txt landed in workingDir/tests/
            Assert.IsTrue(File.Exists(Path.Combine(workingDir, "tests", "marker.txt")),
                "Reference tests should be mirrored into workingDir/tests/");
        }

        [TestMethod]
        public async Task RunAsync_ReferenceTestsExitNonZero_FailsCriterion()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(refSource, "cmd /c exit 1", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Pass),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
        }

        [TestMethod]
        [Timeout(15000)]
        public async Task RunAsync_SubprocessFloodsStdout_DoesNotDeadlock()
        {
            // Regression for the WaitForExit-without-draining deadlock:
            // RedirectStandardOutput=true + pipe-buffer-full (~4 KB on Windows) +
            // WaitForExit with no drain = hang. The runner must drain stdout +
            // stderr in parallel with the wait.
            //
            // We pick a Command that emits substantially more than 4 KB of stdout
            // (`cmd /c for /L %i in (1,1,1000) do @echo line %i ...`) and then
            // exits 0. Without the drain, this test would hit the [Timeout]
            // deadline. With the drain, it completes in well under a second.
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");

            // Emit ~80 KB of stdout (1000 lines × ~80 chars each). Well past the
            // ~4 KB pipe buffer threshold that triggers the deadlock without the fix.
            var floodCommand = "cmd /c for /L %i in (1,1,1000) do @echo line %i AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "flood stdout, exit 0",
                    new ReferenceTestsCheck(refSource, floodCommand, 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("ref-tests", CriterionStatus.Fail),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Pass, result[0].Status,
                "Subprocess flooding stdout must not deadlock the wait; exit 0 should still register as Pass");
        }

        [TestMethod]
        public async Task RunAsync_MixedCriteria_PreservesNonReferenceResults()
        {
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("tests-untouched", "tests not modified", new FileUnchangedCheck("tests/**")),
                new SuccessCriterion("ref-tests", "hidden reference tests pass",
                    new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("tests-untouched", CriterionStatus.Pass),
                new CriterionResult("ref-tests", CriterionStatus.Fail),
            ];

            var result = await _sut.RunAsync(contract, antResults, CancellationToken.None);

            Assert.AreEqual(2, result.Count);
            var byId = result.ToDictionary(r => r.CriterionId);
            Assert.AreEqual(CriterionStatus.Pass, byId["tests-untouched"].Status, "Non-reference criterion preserved");
            Assert.AreEqual(CriterionStatus.Pass, byId["ref-tests"].Status, "Reference criterion overridden by runner result");
        }

        private static ExecutionContract MinimalContract(string workingDir, IReadOnlyList<SuccessCriterion> successCriteria)
        {
            var emptyObj = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionContract(
                ContractId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ParentContractId: null,
                Goal: "test",
                Environment: new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
                SuccessCriteria: successCriteria,
                FailureConditions: [],
                VerificationRules: [],
                AllowedActions: [],
                ForbiddenActions: [],
                ObservationSchema: emptyObj,
                MaxSteps: 1,
                Timeout: new Duration(TimeSpan.FromMinutes(1)),
                TokenBudget: 1000,
                CostBudget: new Money("USD", "0"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }
    }
}
