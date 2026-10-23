using System.Diagnostics;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#843: a criterion run is bounded. A test that never returns is killed with its
    // whole process tree (dotnet test -> vstest -> testhost) on timeout or cancellation,
    // and the criterion fails. The fixture copy is built once; runs use --no-build so the
    // hang is reached in the testhost, not during the build.
    [TestClass]
    public class CriterionRunTimeoutTests
    {
        private const string HangFilter = "dotnet test --no-build --filter Hang";

        private static string _root;
        private static string _workingDir;
        private static string _pidFile;

        [ClassInitialize]
        public static async Task ClassSetup(TestContext context)
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab843-hang-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            _pidFile = Path.Combine(_root, "testhost.pid");
            await File.WriteAllTextAsync(
                Path.Combine(_workingDir, "tests", "HangTests.cs"),
                "namespace SampleProject.Tests;\n\npublic class HangTests\n{\n    [Fact]\n    public void Hang()\n    {\n"
                + $"        System.IO.File.WriteAllText(@\"{_pidFile}\", System.Environment.ProcessId.ToString());\n"
                + "        System.Threading.Thread.Sleep(System.TimeSpan.FromMinutes(10));\n    }\n}\n");
            var build = await ProcessLauncher.Shared.RunAsync(ProcessLaunch.ForCommand("dotnet build", _workingDir, TimeSpan.FromMinutes(10)), CancellationToken.None);
            Assert.AreEqual(0, build.ExitCode, build.Stdout + build.Stderr);
        }

        [ClassCleanup]
        public static void ClassCleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestInitialize]
        public void Setup() => File.Delete(_pidFile);

        [TestMethod]
        public async Task HangingCriterionRun_IsKilledAtTheTimeout_AndTheCriterionFails()
        {
            var timeout = TimeSpan.FromSeconds(20);
            CriterionRun run = null;
            var commands = CriterionCommands.For(ContractFactory.IdeContract(_workingDir), 0, async (command, ct) =>
            {
                run = await CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, timeout, ct);
                return run;
            });
            var clock = Stopwatch.StartNew();

            var passed = await commands.PassesAsync(new ExitCodeCheck(HangFilter, 0), CancellationToken.None);

            Assert.IsFalse(passed);
            Assert.IsTrue(clock.Elapsed < timeout + TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
            StringAssert.StartsWith(run.Failure, "timed out");
            Assert.IsTrue(File.Exists(_pidFile), "the hang was reached in the testhost");
            await AssertExitedAsync(int.Parse(await File.ReadAllTextAsync(_pidFile), System.Globalization.CultureInfo.InvariantCulture));
        }

        [TestMethod]
        public async Task CancelledCriterionRun_KillsTheProcessTree()
        {
            using var cts = new CancellationTokenSource();
            var running = CriterionCommands.RunAsync(ProcessLauncher.Shared, HangFilter, _workingDir, TimeSpan.FromMinutes(5), cts.Token);
            var waited = Stopwatch.StartNew();
            while (!File.Exists(_pidFile) && waited.Elapsed < TimeSpan.FromSeconds(90) && !running.IsCompleted)
            {
                await Task.Delay(200);
            }
            Assert.IsTrue(File.Exists(_pidFile), "the hang was reached in the testhost");
            var testhost = int.Parse(await File.ReadAllTextAsync(_pidFile), System.Globalization.CultureInfo.InvariantCulture);

            await cts.CancelAsync();
            var cancelled = false;
            try
            {
                await running;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(cancelled, "cancellation propagates, so a cancelled run is never journaled as a verdict");
            await AssertExitedAsync(testhost);
        }

        private static async Task AssertExitedAsync(int pid)
        {
            var waited = Stopwatch.StartNew();
            while (IsRunning(pid) && waited.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(200);
            }
            Assert.IsFalse(IsRunning(pid), $"testhost {pid} must be killed with the tree");
        }

        private static bool IsRunning(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }
}
