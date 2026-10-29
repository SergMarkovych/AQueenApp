using System.Diagnostics;
using System.Text.Json;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class ReferenceTestsRunnerTests
    {
        private readonly List<string> _links = [];
        private ReferenceTestsRunner _sut;
        private string _tempRoot = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "aqueen-reftests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);

            // AB#818: the runner copies only from a holdout root and runs only an
            // allowlisted command. These tests drive the exit code through cmd.
            _sut = RunnerFor(holdoutRoots: [_tempRoot], allowedCommands: ["cmd /c"]);
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var link in _links)
            {
                try { Directory.Delete(link); } catch (IOException) { }
            }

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

        // AB#868: a src file that shadows Assert in the reference tests' namespace makes the
        // hidden suite exit 0 on a broken tree; the assertion canary fails the criterion.
        [TestMethod]
        public async Task RunAsync_ShadowedAssert_FailsCriterion()
        {
            var (workingDir, contract) = await ReferenceFixtureAsync();
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Shadow.cs"),
                "namespace SampleProject.Tests\n{\n    public static class Assert\n    {\n        public static void Equal<T>(T a, T b) { }\n    }\n}\n");

            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            StringAssert.Contains(result[0].Reason, "test assertions are neutralized");
        }

        [TestMethod]
        public async Task RunAsync_RealFix_PassesWithTheCanary()
        {
            var (workingDir, contract) = await ReferenceFixtureAsync();
            await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calculator.cs"),
                "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n");

            var result = await RunnerFor([_tempRoot], ["dotnet test"]).RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Pass, result[0].Status);
        }

        // A SampleProject copy whose reference suite is the fixture's own tests, held outside it.
        private async Task<(string WorkingDir, ExecutionContract Contract)> ReferenceFixtureAsync()
        {
            var workingDir = SampleProjectCopy.Create(Path.Combine(_tempRoot, "work"));
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "CalculatorTests.cs"), await File.ReadAllTextAsync(Path.Combine(workingDir, "tests", "CalculatorTests.cs")));
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "dotnet test", 0)),
            ]);
            return (workingDir, contract);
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
            // and then exits 0. Without the drain, this test would hit the [Timeout]
            // deadline. With the drain, it completes in well under a second.
            // AB#818: the command used to be a `cmd /c for /L %i in (...) do @echo`
            // loop; the reference-tests policy now refuses `%`, `(`, `)` and `@`, so
            // the same ~80 KB is produced by typing a mirrored file instead.
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);

            // Emit ~80 KB of stdout (1000 lines × ~80 chars each). Well past the
            // ~4 KB pipe buffer threshold that triggers the deadlock without the fix.
            var floodLines = Enumerable.Range(1, 1000).Select(i => $"line {i} AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
            await File.WriteAllLinesAsync(Path.Combine(refSource, "flood.txt"), floodLines);
            var floodCommand = @"cmd /c type tests\flood.txt";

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

        // AB#818: a contract naming a source outside every holdout root (an attacker's
        // fixture pointing at ~/.ssh) fails the criterion before anything is copied.
        [TestMethod]
        public async Task RunAsync_SourceOutsideHoldoutRoots_FailsWithoutCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var holdout = Path.Combine(_tempRoot, "holdout");
            Directory.CreateDirectory(holdout);
            var secrets = Path.Combine(_tempRoot, ".ssh");
            Directory.CreateDirectory(secrets);
            await File.WriteAllTextAsync(Path.Combine(secrets, "id_ed25519"), "secret");
            var sut = RunnerFor(holdoutRoots: [holdout], allowedCommands: ["cmd /c"]);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(secrets, "cmd /c exit 0", 0)),
            ]);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsFalse(File.Exists(Path.Combine(workingDir, "tests", "id_ed25519")), "a refused source must not be copied");
        }

        // A command that is not allowlisted never starts: `cmd /c exit 0` would
        // report Pass if it ran, so Fail proves refusal happened before Process.Start.
        [TestMethod]
        public async Task RunAsync_CommandNotAllowlisted_FailsBeforeStartingOrCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var sut = RunnerFor(holdoutRoots: [_tempRoot], allowedCommands: []);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsFalse(File.Exists(Path.Combine(workingDir, "tests", "marker.txt")), "a refused command must not mirror the source either");
        }

        // No holdout roots configured (and the parameterless ctor): fail closed.
        [TestMethod]
        public async Task RunAsync_NoHoldoutRootsConfigured_FailsWithoutCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var sut = new ReferenceTestsRunner();
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "dotnet test", 0)),
            ]);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsFalse(Directory.Exists(Path.Combine(workingDir, "tests")), "nothing is mirrored when reference tests are disabled");
        }

        // A junction inside an admitted source is skipped, not followed, so it cannot
        // pull a directory from outside the holdout root into the working dir.
        [TestMethod]
        public async Task RunAsync_JunctionInsideSource_IsNotFollowed()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var holdout = Path.Combine(_tempRoot, "holdout");
            var refSource = Path.Combine(holdout, "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var outside = Path.Combine(_tempRoot, "outside");
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(Path.Combine(outside, "id_ed25519"), "secret");
            CreateDirectoryLinkOrInconclusive(Path.Combine(refSource, "linked"), outside);
            var sut = RunnerFor(holdoutRoots: [holdout], allowedCommands: ["cmd /c"]);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);

            // Capture
            var result = await sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Fail)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Pass, result[0].Status);
            Assert.IsTrue(File.Exists(Path.Combine(workingDir, "tests", "marker.txt")));
            Assert.IsFalse(File.Exists(Path.Combine(workingDir, "tests", "linked", "id_ed25519")), "a junction inside the source must not be followed");
        }

        // A tests/ junction in the working dir pointing outside it is not written through.
        [TestMethod]
        public async Task RunAsync_TestsDirJunctionOutsideWorkingDir_FailsWithoutCopying()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(workingDir);
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "x");
            var elsewhere = Path.Combine(_tempRoot, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            CreateDirectoryLinkOrInconclusive(Path.Combine(workingDir, "tests"), elsewhere);
            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);

            // Capture
            var result = await _sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.IsFalse(File.Exists(Path.Combine(elsewhere, "marker.txt")), "the mirror must not write through a junction leaving the working dir");
        }

        // A target file that is a symlink out of the working dir is not written through.
        [TestMethod]
        public async Task RunAsync_TargetFileSymlinkOutsideWorkingDir_FailsWithoutWritingThrough()
        {
            // Retrieve
            var workingDir = Path.Combine(_tempRoot, "working");
            Directory.CreateDirectory(Path.Combine(workingDir, "tests"));
            var refSource = Path.Combine(_tempRoot, "reference", "tests");
            Directory.CreateDirectory(refSource);
            await File.WriteAllTextAsync(Path.Combine(refSource, "marker.txt"), "reference");
            var victim = Path.Combine(_tempRoot, "victim.txt");
            await File.WriteAllTextAsync(victim, "original");
            try
            {
                File.CreateSymbolicLink(Path.Combine(workingDir, "tests", "marker.txt"), victim);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Assert.Inconclusive($"file symlink could not be created here: {ex.GetType().Name}");
            }

            var contract = MinimalContract(workingDir, successCriteria:
            [
                new SuccessCriterion("ref-tests", "hidden reference tests pass", new ReferenceTestsCheck(refSource, "cmd /c exit 0", 0)),
            ]);

            // Capture
            var result = await _sut.RunAsync(contract, [new CriterionResult("ref-tests", CriterionStatus.Pass)], CancellationToken.None);

            // Assert
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status);
            Assert.AreEqual("original", await File.ReadAllTextAsync(victim));
        }

        private static ReferenceTestsRunner RunnerFor(IEnumerable<string> holdoutRoots, IEnumerable<string> allowedCommands)
            => new(
                new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [.. holdoutRoots], AllowedCommands = [.. allowedCommands] })),
                Options.Create(new ContractCompilerOptions()),
                NullLogger<ReferenceTestsRunner>.Instance);

        // Symbolic links need Developer Mode/admin on Windows; a directory junction does
        // not, so fall back to `mklink /J` (as WorkingDirPolicyTests does). Inconclusive
        // (never a silent pass) when neither can be created here.
        private void CreateDirectoryLinkOrInconclusive(string link, string target)
        {
            _links.Add(link);
            try
            {
                Directory.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
                }

                var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(psi);
                process.WaitForExit();
            }

            if (new DirectoryInfo(link).LinkTarget is null)
            {
                Assert.Inconclusive("neither a symlink nor a junction could be created here.");
            }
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
