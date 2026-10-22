using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // CriteriaEvaluator.PassesAsync is the in-loop pass/fail decision. These pin it —
    // including the load-bearing default branch. Every case here grades without starting
    // a process: the plain test command is graded from the loop's own run (AB#843).
    [TestClass]
    public class CriteriaEvaluatorTests
    {
        private string _root = null!;
        private FileBaseline _baseline = null!;
        private ExecutionContract _contract = null!;
        private List<string> _runs = null!;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-crit-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "tests"));
            File.WriteAllText(Path.Combine(_root, "tests", "a.cs"), "x");
            _baseline = FileBaseline.Capture(_root, "tests/**");
            _contract = ContractFactory.IdeContract(_root);
            _runs = [];
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
        }

        [DataTestMethod]
        [DataRow(0, 0, true)]   // loop's exit == expected -> pass
        [DataRow(1, 0, false)]  // mismatch -> fail
        [DataRow(0, 1, false)]
        public async Task ExitCodeCheck_PlainTestCommand_ComparesTheLoopRunExitToExpected(int actual, int expected, bool pass)
        {
            Assert.AreEqual(pass, await PassesAsync(new ExitCodeCheck("dotnet test", expected), actual));
            Assert.AreEqual(0, _runs.Count, "the plain test command is graded from the loop's run, not run again");
        }

        [TestMethod]
        public async Task ExitCodeCheck_PlainTestCommand_NoLoopRun_DoesNotPass()
        {
            Assert.IsFalse(await PassesAsync(new ExitCodeCheck("dotnet test", 0), null));
            Assert.AreEqual(0, _runs.Count);
        }

        // A contract whose test command stands in for `dotnet test` still grades its plain
        // run_tests criterion from the loop's run of that test command, as before.
        [DataTestMethod]
        [DataRow(0, true)]
        [DataRow(1, false)]
        public async Task ExitCodeCheck_PlainRunTestsCommand_WithAStandInTestCommand_IsGradedByTheLoopRun(int actual, bool pass)
        {
            _contract = _contract with { Environment = _contract.Environment with { TestCommand = "dotnet --version" } };

            Assert.AreEqual(pass, await PassesAsync(new ExitCodeCheck("dotnet test", 0), actual));
            Assert.AreEqual(0, _runs.Count);
        }

        // AB#843: a command outside the compiler's run_tests allowlist (the run_tests
        // CommandBound prefix, no shell metacharacters, expecting exit 0) is unverifiable:
        // it fails without anything being started, whatever the loop's last exit code.
        [DataTestMethod]
        [DataRow("dotnet build")]
        [DataRow("dotnet test; del /q src")]
        [DataRow("dotnet test --filter NegativeAdd && echo ok")]
        [DataRow("dotnet test --filter NegativeAdd | findstr Passed")]
        [DataRow("dotnet test --filter $(whoami)")]
        [DataRow("pwsh -c dotnet test")]
        [DataRow("dotnettest --filter NegativeAdd")]
        public async Task ExitCodeCheck_CommandOutsideTheAllowlist_FailsClosedWithoutRunning(string command)
        {
            Assert.IsFalse(await PassesAsync(new ExitCodeCheck(command, 0), 0));
            Assert.AreEqual(0, _runs.Count, $"'{command}' must not be started");
        }

        [TestMethod]
        public async Task ExitCodeCheck_FilteredCommandExpectingNonZero_FailsClosedWithoutRunning()
        {
            Assert.IsFalse(await PassesAsync(new ExitCodeCheck("dotnet test --filter NegativeAdd", 1), 1));
            Assert.AreEqual(0, _runs.Count);
        }

        [TestMethod]
        public async Task FileUnchangedCheck_Unchanged_Passes()
            => Assert.IsTrue(await PassesAsync(new FileUnchangedCheck("tests/**"), 0));

        [TestMethod]
        public async Task FileUnchangedCheck_Changed_DoesNotPass()
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "tests", "a.cs"), "modified");
            Assert.IsFalse(await PassesAsync(new FileUnchangedCheck("tests/**"), 0));
        }

        // Load-bearing: a ReferenceTestsCheck (any spec that isn't ExitCode/FileUnchanged)
        // must evaluate FALSE in-loop — it's graded later by ReferenceTestsRunner. Queen's
        // AB#45 Failure->Success reconciliation relies on this; if it returned true here,
        // that logic would silently break.
        [TestMethod]
        public async Task ReferenceTestsCheck_AlwaysFalseInLoop()
        {
            Assert.IsFalse(await PassesAsync(new ReferenceTestsCheck("hidden", "dotnet test", 0), 0));
            Assert.AreEqual(0, _runs.Count);
        }

        private Task<bool> PassesAsync(CheckSpec check, int? loopExitCode)
        {
            var commands = CriterionCommands.For(_contract, loopExitCode, (command, _) =>
            {
                _runs.Add(command);
                return Task.FromResult(new CriterionRun(0, true, null));
            });
            return CriteriaEvaluator.PassesAsync(check, commands, _baseline, _root, CancellationToken.None);
        }
    }
}
