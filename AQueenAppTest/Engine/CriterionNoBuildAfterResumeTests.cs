using System.Text.RegularExpressions;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#879: a resume deletes bin/ and obj/, so a criterion command with --no-build (which
    // the compiler allows) would find no build to test and fail on a run whose tests pass.
    // Criterion commands run with --no-build / --no-restore dropped, as the assertion
    // canary's already do (AssertionCanary.WithoutBuildSwitches).
    [TestClass]
    public class CriterionNoBuildAfterResumeTests
    {
        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(1);

        private string _dir;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), $"aqueen-nobuild-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_dir, "src"));
            File.WriteAllText(Path.Combine(_dir, "src", "A.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }

        [TestMethod]
        public async Task NoBuildCriterion_OnAResumedTreeWithNoBuildOutput_PassesWhenTheTestsPass()
        {
            // Arrange — no bin/ or obj/, as a resume leaves the tree.
            var launcher = new BuildAwareLauncher(_dir);
            var commands = CriterionCommands.For(
                ContractFactory.IdeContract(_dir),
                testExitCode: 0,
                (command, ct) => CriterionCommands.RunAsync(launcher, command, _dir, RunTimeout, ct));

            // Act
            var passes = await commands.PassesAsync(new ExitCodeCheck("dotnet test --no-build", 0), CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(passes, string.Join(" | ", launcher.Commands));
            Assert.IsFalse(launcher.Commands.Any(c => c.Contains("--no-build", StringComparison.Ordinal)), string.Join(" | ", launcher.Commands));
        }

        [TestMethod]
        [DataRow("dotnet test --no-build", "dotnet test")]
        [DataRow("dotnet test --no-restore --no-build --filter \"FullyQualifiedName~A\"", "dotnet test --filter \"FullyQualifiedName~A\"")]
        [DataRow("dotnet test", "dotnet test")]
        public void WithoutBuildSwitches_DropsOnlyTheBuildSwitches(string command, string expected)
        {
            // Act
            var stripped = AssertionCanary.WithoutBuildSwitches(command);

            // Assert
            Assert.AreEqual(expected, stripped);
        }

        // dotnet test as it behaves here: --no-build with no build output fails before any test
        // runs; otherwise the build and one passing test, with its TRX where the host asked.
        private sealed class BuildAwareLauncher(string workingDir) : IProcessLauncher
        {
            private static readonly Regex TrxPrefix = new("LogFilePrefix=(?<value>[0-9a-f]+)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
            private static readonly Regex ResultsDirectory = new("--results-directory \"(?<value>[^\"]+)\"", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

            public List<string> Commands { get; } = [];

            public async Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                var arguments = launch.Arguments ?? string.Empty;
                Commands.Add(launch.FileName + " " + arguments);
                if (arguments.Contains("--no-build", StringComparison.Ordinal) && !Directory.Exists(Path.Combine(workingDir, "src", "bin")))
                {
                    return new ProcessOutcome(1, "The test source file \"src/bin/Debug/net10.0/A.dll\" provided was not found.", string.Empty);
                }

                var prefix = TrxPrefix.Match(arguments).Groups["value"].Value;
                var directory = ResultsDirectory.Match(arguments).Groups["value"].Value;
                await File.WriteAllTextAsync(Path.Combine(directory, prefix + "_net10.0_1.trx"), ScriptedLauncher.Trx("Completed", ("A.Tests.Passes", "Passed")), ct).ConfigureAwait(false);
                return new ProcessOutcome(0, "Passed!", string.Empty);
            }
        }
    }
}
