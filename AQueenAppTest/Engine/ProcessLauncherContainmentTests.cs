using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#845 / ADR-0024 Phase 1: every agent-executed command runs in a kill-on-close job, so
    // its whole process tree dies on every exit path. These tests run against the REAL job
    // object. The command is Windows PowerShell, which starts ping detached with
    // Start-Process -NoNewWindow (ping shares the output pipes, as a build server or a stray
    // test helper would), records both PIDs, and either exits or stays alive. ping is the
    // grandchild; every process these tests stop is one they started.
    [TestClass]
    public class ProcessLauncherContainmentTests
    {
        private static readonly TimeSpan DeathBudget = TimeSpan.FromSeconds(15);

        private readonly List<int> _startedGrandchildren = [];
        private string _root;
        private string _pidFile;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab845-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            _pidFile = Path.Combine(_root, "pids.txt");
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var pid in _startedGrandchildren)
            {
                KillIfStillOurs(pid);
            }

            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task DetachedGrandchild_IsDead_AfterTheCommandReturns()
        {
            RequireWindows();

            // A reap budget far above the assertion below: if the grandchild survived, holding
            // the output pipes, the launcher would wait it out and the elapsed check would fail.
            var launcher = new ProcessLauncher(ProcessContainment.ForCurrentPlatform(), reapTimeout: TimeSpan.FromMinutes(2));
            var clock = Stopwatch.StartNew();

            var outcome = await launcher.RunAsync(Detaching(stayAlive: false, TimeSpan.FromMinutes(2)), CancellationToken.None);

            Assert.AreEqual(0, outcome.ExitCode, outcome.Stdout + outcome.Stderr);
            Assert.IsFalse(outcome.TimedOut);
            var (_, grandchild) = ReadPids();
            Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(60), $"a grandchild holding the output pipes must not hold the launcher; took {clock.Elapsed}");
            await AssertDeadAsync(grandchild, "PING");
        }

        // The control for the test above: with the assignment disabled the same command leaves
        // ping running, so the containment, not the command, is what kills it.
        [TestMethod]
        public async Task DetachedGrandchild_Survives_WhenNotAssignedToTheJob()
        {
            RequireWindows();
            var launcher = new ProcessLauncher(RecordingContainment.Uncontained(), reapTimeout: TimeSpan.FromSeconds(2));

            var outcome = await launcher.RunAsync(Detaching(stayAlive: false, TimeSpan.FromMinutes(2)), CancellationToken.None);

            Assert.AreEqual(0, outcome.ExitCode, outcome.Stdout + outcome.Stderr);
            var (_, grandchild) = ReadPids();
            Assert.IsTrue(IsRunning(grandchild, "PING"), "without the job, the detached ping outlives the command");
        }

        [TestMethod]
        public async Task Timeout_KillsTheWholeTree()
        {
            RequireWindows();
            var launcher = new ProcessLauncher(ProcessContainment.ForCurrentPlatform());

            var outcome = await launcher.RunAsync(Detaching(stayAlive: true, TimeSpan.FromSeconds(20)), CancellationToken.None);

            Assert.IsTrue(outcome.TimedOut, "the command never exits on its own");
            Assert.AreEqual(-1, outcome.ExitCode);
            var (child, grandchild) = ReadPids();
            await AssertDeadAsync(child, "powershell");
            await AssertDeadAsync(grandchild, "PING");
        }

        [TestMethod]
        public async Task Cancel_KillsTheWholeTree()
        {
            RequireWindows();
            var launcher = new ProcessLauncher(ProcessContainment.ForCurrentPlatform());
            using var cts = new CancellationTokenSource();

            var running = launcher.RunAsync(Detaching(stayAlive: true, TimeSpan.FromMinutes(5)), cts.Token);
            var (child, grandchild) = await WaitForPidsAsync(running);
            await cts.CancelAsync();

#pragma warning disable VSTHRD003 // deliberately awaiting the launch started above
            await Assert.ThrowsAsync<OperationCanceledException>(() => running);
#pragma warning restore VSTHRD003
            await AssertDeadAsync(child, "powershell");
            await AssertDeadAsync(grandchild, "PING");
        }

        // Host shutdown: the container disposes the containment singleton, which closes every
        // job still open. A crash closes the same handles, by the OS.
        [TestMethod]
        public async Task DisposedHost_KillsTheWholeTree()
        {
            RequireWindows();
            var services = new ServiceCollection();
            services.AddProcessLauncher();
            var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            var launcher = host.GetRequiredService<IProcessLauncher>();

            var running = launcher.RunAsync(Detaching(stayAlive: true, TimeSpan.FromMinutes(5)), CancellationToken.None);
            var (child, grandchild) = await WaitForPidsAsync(running);
            await host.DisposeAsync();

#pragma warning disable VSTHRD003 // deliberately awaiting the launch started above
            await Assert.ThrowsAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(30)));
#pragma warning restore VSTHRD003
            await AssertDeadAsync(child, "powershell");
            await AssertDeadAsync(grandchild, "PING");
        }

        // The process is created suspended and resumed only once it is in the job: when the
        // assignment fails it is killed before it runs a single instruction of its own.
        [TestMethod]
        public async Task RefusedContainment_TheCommandNeverRuns()
        {
            RequireWindows();
            var marker = Path.Combine(_root, "ran.txt");
            var launcher = new ProcessLauncher(RecordingContainment.Refusing());

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => launcher.RunAsync(
                new ProcessLaunch { FileName = "cmd", ArgumentList = ["/c", $"echo ran> \"{marker}\""], WorkingDirectory = _root, Timeout = TimeSpan.FromSeconds(30) },
                CancellationToken.None));

            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.IsFalse(File.Exists(marker), "an uncontained process must never be resumed");
        }

        [TestMethod]
        public async Task EveryLaunch_GetsItsOwnContainer_ClosedAfterTheCommand()
        {
            RequireWindows();
            var containment = new RecordingContainment(contain: true);
            var launcher = new ProcessLauncher(containment);
            var launch = new ProcessLaunch { FileName = "cmd", ArgumentList = ["/c", "exit 3"], WorkingDirectory = _root, Timeout = TimeSpan.FromSeconds(30) };

            var first = await launcher.RunAsync(launch, CancellationToken.None);
            var second = await launcher.RunAsync(launch, CancellationToken.None);

            Assert.AreEqual(3, first.ExitCode);
            Assert.AreEqual(3, second.ExitCode);
            Assert.AreEqual(2, containment.Containers.Count, "one job per command");
            foreach (var container in containment.Containers)
            {
                Assert.AreEqual(1, container.Added.Count, "the command's process is assigned to its job");
                Assert.IsTrue(container.Terminations >= 1, "the tree is terminated on normal exit too");
                Assert.IsTrue(container.Disposed, "the job is closed after the command");
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        public async Task NonPositiveTimeout_IsRejected(int seconds)
        {
            var launcher = new ProcessLauncher(RecordingContainment.Uncontained());

            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => launcher.RunAsync(
                new ProcessLaunch { FileName = "cmd", WorkingDirectory = _root, Timeout = TimeSpan.FromSeconds(seconds) },
                CancellationToken.None));
        }

        [TestMethod]
        public async Task StandardInput_ReachesTheChild()
        {
            RequireWindows();
            var launcher = new ProcessLauncher(ProcessContainment.ForCurrentPlatform());

            var outcome = await launcher.RunAsync(
                new ProcessLaunch { FileName = "sort", WorkingDirectory = _root, Timeout = TimeSpan.FromSeconds(30), StandardInput = "pear\r\napple\r\n" },
                CancellationToken.None);

            Assert.AreEqual(0, outcome.ExitCode, outcome.Stderr);
            Assert.AreEqual("apple\r\npear\r\n", outcome.Stdout);
        }

        // Host secrets are scrubbed as before (AB#818), and the MSBuild / compiler servers are
        // off: a reused server started outside the job would run repo code outside it.
        [TestMethod]
        public async Task ChildEnvironment_IsScrubbed_AndBuildServersAreOff()
        {
            RequireWindows();
            var secretName = $"AQT_{Guid.NewGuid():N}_TOKEN";
            const string secretValue = "SENTINEL_SECRET_AB845";
            Environment.SetEnvironmentVariable(secretName, secretValue);
            try
            {
                var launcher = new ProcessLauncher(ProcessContainment.ForCurrentPlatform());

                var outcome = await launcher.RunAsync(
                    new ProcessLaunch { FileName = "cmd", ArgumentList = ["/c", "set"], WorkingDirectory = _root, Timeout = TimeSpan.FromSeconds(30) },
                    CancellationToken.None);

                Assert.IsFalse(outcome.Stdout.Contains(secretValue, StringComparison.Ordinal), "a TOKEN-named variable must not reach the child");
                StringAssert.Contains(outcome.Stdout, "MSBUILDDISABLENODEREUSE=1");
                StringAssert.Contains(outcome.Stdout, "DOTNET_CLI_USE_MSBUILD_SERVER=0");
                StringAssert.Contains(outcome.Stdout, "UseSharedCompilation=false");
            }
            finally
            {
                Environment.SetEnvironmentVariable(secretName, null);
            }
        }

        // ADR-0024 D1: the launcher is the only place a process is created. A new spawn site in
        // any shipped project fails this test: Process / ProcessStartInfo / CreateProcess /
        // ShellExecute, WMI (System.Management, Win32_Process), Process reached by reflection,
        // and Microsoft.VisualBasic's Interaction.Shell.
        [TestMethod]
        public void NoProcessIsStarted_OutsideTheLauncher()
        {
            var root = RepoRoot();
            string[] sourceProjects = ["AQueenApp", "AQueenHelper", "AQueenTypes", "AQueenTester", "AQueenNuGet"];
            string[] launcherFiles = ["ProcessLauncher.cs", "WindowsProcessSpawn.cs", "PortableProcessSpawn.cs", "NativeMethods.cs"];
            var spawn = SpawnPattern();

            var sources = sourceProjects
                .Select(project => Path.Combine(root, project))
                .Where(Directory.Exists)
                .SelectMany(dir => Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .Where(path => !IsBuildOutput(path) && !launcherFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                .ToList();
            Assert.IsTrue(sources.Count > 100, $"the scan must cover the source tree; found {sources.Count} files");

            var offenders = sources
                .SelectMany(path => File.ReadLines(path)
                    .Select((line, index) => (path, line, index))
                    .Where(entry => !entry.line.TrimStart().StartsWith("//", StringComparison.Ordinal) && spawn.IsMatch(entry.line)))
                .Select(entry => $"{Path.GetRelativePath(root, entry.path)}:{entry.index + 1}: {entry.line.Trim()}")
                .ToList();

            Assert.AreEqual(0, offenders.Count, "spawn outside the launcher:\n" + string.Join('\n', offenders));
        }

        // The guard's patterns catch each spawn route it names (a pattern that matched nothing
        // would pass the scan above vacuously).
        [TestMethod]
        [DataRow("Process.Start(\"git\");")]
        [DataRow("using var p = new Process();")]
        [DataRow("var psi = new ProcessStartInfo(\"cmd\");")]
        [DataRow("using System.Management;")]
        [DataRow("new ManagementClass(\"Win32_Process\").InvokeMethod(\"Create\", args);")]
        [DataRow("var t = Type.GetType(\"System.Diagnostics.Process, System.Diagnostics.Process\");")]
        [DataRow("Microsoft.VisualBasic.Interaction.Shell(\"calc\");")]
        [DataRow("<PackageReference Include=\"System.Management\" />")]
        public void SpawnGuard_Patterns_MatchEachRoute(string line)
        {
            Assert.IsTrue(SpawnPattern().IsMatch(line), line);
        }

        private static Regex SpawnPattern() => new(
                @"\bProcess\.Start\b|\bnew\s+Process\b|\bProcessStartInfo\b|\bCreateProcess\w*\b|\bShellExecute\w*\b"
                + @"|\bSystem\.Management\b|\bWin32_Process\b|\bManagementClass\b"
                + @"|GetType\s*\(\s*""System\.Diagnostics\.Process|typeof\s*\(\s*(System\.Diagnostics\.)?Process\s*\)"
                + @"|\bMicrosoft\.VisualBasic\b|\bInteraction\.Shell\b",
                RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
                TimeSpan.FromSeconds(5));

        private ProcessLaunch Detaching(bool stayAlive, TimeSpan timeout)
        {
            var staging = _pidFile + ".tmp";
            var script =
                "$p = Start-Process -FilePath ping.exe -ArgumentList '-n','600','127.0.0.1' -NoNewWindow -PassThru; "
                + $"Set-Content -LiteralPath '{Quote(staging)}' -Value ([string]$PID + ' ' + [string]$p.Id); "
                + $"Move-Item -LiteralPath '{Quote(staging)}' -Destination '{Quote(_pidFile)}'"
                + (stayAlive ? "; Start-Sleep -Seconds 600" : string.Empty);
            return new ProcessLaunch
            {
                FileName = "powershell",
                ArgumentList = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
                WorkingDirectory = _root,
                Timeout = timeout,
            };

            static string Quote(string path) => path.Replace("'", "''", StringComparison.Ordinal);
        }

        private (int Child, int Grandchild) ReadPids()
        {
            Assert.IsTrue(File.Exists(_pidFile), "the command started its grandchild");
            var parts = File.ReadAllText(_pidFile).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var child = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var grandchild = int.Parse(parts[1], CultureInfo.InvariantCulture);
            _startedGrandchildren.Add(grandchild);
            return (child, grandchild);
        }

        private async Task<(int Child, int Grandchild)> WaitForPidsAsync(Task running)
        {
            var waited = Stopwatch.StartNew();
            while (!File.Exists(_pidFile) && !running.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Task.Delay(100);
            }

            Assert.IsFalse(running.IsCompleted, "the command is still running when the test stops it");
            return ReadPids();
        }

        private static async Task AssertDeadAsync(int pid, string name)
        {
            var waited = Stopwatch.StartNew();
            while (IsRunning(pid, name) && waited.Elapsed < DeathBudget)
            {
                await Task.Delay(100);
            }

            Assert.IsFalse(IsRunning(pid, name), $"{name} {pid} must die with the tree");
        }

        // The name check guards against a reused PID: only the process this test started counts.
        private static bool IsRunning(int pid, string name)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited && string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase);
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

        private static void KillIfStillOurs(int pid)
        {
            if (!IsRunning(pid, "PING"))
            {
                return;
            }

            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // It exited meanwhile.
            }
        }

        private static void RequireWindows()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("the job-object tests drive Windows PowerShell and ping; CI runs on windows-latest.");
            }
        }

        private static bool IsBuildOutput(string path)
        {
            var separator = Path.DirectorySeparatorChar;
            return path.Contains($"{separator}obj{separator}", StringComparison.OrdinalIgnoreCase)
                || path.Contains($"{separator}bin{separator}", StringComparison.OrdinalIgnoreCase);
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }

            return dir?.FullName ?? throw new InvalidOperationException("Could not locate the repo root from the test base directory.");
        }
    }
}
