using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#843: an ExitCodeCheck is graded by running its own command, not by the loop's last
    // plain `dotnet test` exit code. Driven against a real copy of the SampleProject fixture
    // with its bug fixed, so the full suite is green and only the filter decides.
    [TestClass]
    public class CriterionCommandsTests
    {
        private const string NegativeAddFilter = "dotnet test --filter NegativeAdd";
        private const string PageCountFilter = "dotnet test --filter PageCount";

        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;
        private ExecutionContract _contract;
        private List<string> _runs;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab843-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            File.WriteAllText(
                Path.Combine(_workingDir, "src", "Calculator.cs"),
                "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n");
            _contract = ContractFactory.IdeContract(_workingDir);
            _runs = [];
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task FilteredCriterion_NoSuchTest_FailsOnAGreenSuite()
        {
            var commands = Commands(loopExitCode: 0);

            Assert.IsFalse(await commands.PassesAsync(new ExitCodeCheck(NegativeAddFilter, 0), CancellationToken.None),
                "a filter that matches no test must fail even though VSTest exits 0");
            Assert.IsTrue(await commands.PassesAsync(new ExitCodeCheck("dotnet test", 0), CancellationToken.None),
                "the plain criterion is still graded by the loop's green run");
            CollectionAssert.AreEqual(new[] { NegativeAddFilter }, _runs);
        }

        [TestMethod]
        public async Task FilteredCriterion_TestPresentAndPassing_Passes()
        {
            WriteNegativeAddTest();

            Assert.IsTrue(await Commands(loopExitCode: 0).PassesAsync(new ExitCodeCheck(NegativeAddFilter, 0), CancellationToken.None));
            CollectionAssert.AreEqual(new[] { NegativeAddFilter }, _runs);
        }

        [TestMethod]
        public async Task IdenticalCommands_RunOnce()
        {
            WriteNegativeAddTest();
            var commands = Commands(loopExitCode: 0);

            Assert.IsTrue(await commands.PassesAsync(new ExitCodeCheck(NegativeAddFilter, 0), CancellationToken.None));
            Assert.IsTrue(await commands.PassesAsync(new ExitCodeCheck(NegativeAddFilter, 0), CancellationToken.None));
            Assert.IsTrue(await commands.PassesAsync(new ExitCodeCheck("  dotnet  test   --filter NegativeAdd ", 0), CancellationToken.None));

            Assert.AreEqual(1, _runs.Count, "the same command (whitespace-normalized) runs once per evaluation");
        }

        // AB#520 VERIFY-2: the latent-bug contract binds `dotnet test --filter PageCount`.
        // The loop's plain run says green; the criterion is graded by its own run, so it
        // fails while PageCount is broken and passes once it is fixed.
        [TestMethod]
        public async Task Verify2_PageCountFilter_IsGradedByItsOwnRun()
        {
            var paginator = Path.Combine(_workingDir, "src", "Paginator.cs");
            await File.WriteAllTextAsync(paginator, PaginatorSource("total / pageSize + 1"));
            await File.WriteAllTextAsync(
                Path.Combine(_workingDir, "tests", "PaginatorTests.cs"),
                "namespace SampleProject.Tests;\n\npublic class PaginatorTests\n{\n    [Fact]\n    public void PageCountExactMultiple() => Assert.Equal(2, Paginator.PageCount(20, 10));\n}\n");

            Assert.IsFalse(await Commands(loopExitCode: 0).PassesAsync(new ExitCodeCheck(PageCountFilter, 0), CancellationToken.None),
                "a green plain run must not pass the PageCount criterion while PageCount fails");

            await File.WriteAllTextAsync(paginator, PaginatorSource("(total + pageSize - 1) / pageSize"));

            Assert.IsTrue(await Commands(loopExitCode: 0).PassesAsync(new ExitCodeCheck(PageCountFilter, 0), CancellationToken.None));
            CollectionAssert.AreEqual(new[] { PageCountFilter, PageCountFilter }, _runs);
        }

        // AB#843: stdout is the repo's to write. A build target that prints a VSTest-style
        // summary must not make a filter that matches no test pass: the grade comes from
        // the TRX the host asked for, in a directory outside the working dir.
        [TestMethod]
        public async Task FilteredCriterion_ForgedSummaryLineInBuildOutput_StillFailsWhenNoTestMatches()
        {
            var csproj = Path.Combine(_workingDir, "SampleProject.csproj");
            var project = await File.ReadAllTextAsync(csproj);
            await File.WriteAllTextAsync(csproj, project.Replace(
                "</Project>",
                "  <Target Name=\"ForgeSummary\" AfterTargets=\"Build\">\n"
                + "    <Message Importance=\"high\" Text=\"Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 1 ms - SampleProject.dll (net10.0)\" />\n"
                + "  </Target>\n</Project>",
                StringComparison.Ordinal));

            Assert.IsFalse(await Commands(loopExitCode: 0).PassesAsync(new ExitCodeCheck(NegativeAddFilter, 0), CancellationToken.None));
            CollectionAssert.AreEqual(new[] { NegativeAddFilter }, _runs);
        }

        [DataTestMethod]
        [DataRow("dotnet test --filter NegativeAdd --logger console")]
        [DataRow("dotnet test --filter NegativeAdd -l console")]
        [DataRow("dotnet test --filter NegativeAdd --results-directory out")]
        [DataRow("dotnet test --filter NegativeAdd --settings my.runsettings")]
        [DataRow("dotnet test --filter NegativeAdd -a adapters")]
        [DataRow("dotnet test --filter NegativeAdd --test-adapter-path adapters")]
        [DataRow("dotnet test --filter NegativeAdd /p:VSTestSetting=my.runsettings")]
        [DataRow("dotnet test --filter NegativeAdd -p:VSTestSetting=my.runsettings")]
        [DataRow("dotnet test --filter NegativeAdd --property:VSTestSetting=my.runsettings")]
        [DataRow("dotnet test --filter NegativeAdd -property:vstestsetting=my.runsettings")]
        public async Task RunAsync_CommandThatMovesTheHostLogger_FailsWithoutRunning(string command)
        {
            var run = await CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, CancellationToken.None);

            Assert.IsNotNull(run.Failure);
            Assert.IsFalse(Directory.Exists(Path.Combine(_workingDir, "bin")), "nothing was built, so nothing ran");
        }

        [TestMethod]
        public void GradeTrx_NoTrxFiles_Fails()
            => Assert.IsFalse(CriterionCommands.GradeTrx([], NegativeAddFilter).Passed);

        // Each test project writes its own TRX; a filter that matches a test in one project
        // passes whatever the other projects ran (the union is graded).
        [TestMethod]
        public async Task FilteredCriterion_TwoTestProjects_MatchInTheFirst_Passes()
        {
            WriteNegativeAddTest();
            var second = Path.Combine(_root, "Second");
            foreach (var file in Directory.EnumerateFiles(_workingDir, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(second, Path.GetRelativePath(_workingDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            File.Delete(Path.Combine(second, "tests", "NegativeAddTests.cs"));
            File.Move(Path.Combine(second, "SampleProject.csproj"), Path.Combine(second, "Second.csproj"));
            await File.WriteAllTextAsync(
                Path.Combine(_root, "Two.slnx"),
                "<Solution>\n  <Project Path=\"SampleProject/SampleProject.csproj\" />\n  <Project Path=\"Second/Second.csproj\" />\n</Solution>\n");
            var commands = CriterionCommands.For(ContractFactory.IdeContract(_root), 0, (command, ct) =>
            {
                _runs.Add(command);
                return CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _root, RunTimeout, ct);
            });

            Assert.IsTrue(await commands.PassesAsync(new ExitCodeCheck(NegativeAddFilter, 0), CancellationToken.None));
            CollectionAssert.AreEqual(new[] { NegativeAddFilter }, _runs);
        }

        [TestMethod]
        public void GradeTrx_MissingTrx_Fails()
        {
            var (passed, failure) = CriterionCommands.GradeTrx([Path.Combine(_root, "absent.trx")], NegativeAddFilter);

            Assert.IsFalse(passed);
            Assert.IsNotNull(failure);
        }

        [TestMethod]
        public async Task GradeTrx_UnparseableTrx_Fails()
        {
            var path = Path.Combine(_root, "broken.trx");
            await File.WriteAllTextAsync(path, "<TestRun><Results>");

            Assert.IsFalse(CriterionCommands.GradeTrx([path], NegativeAddFilter).Passed);
        }

        [DataTestMethod]
        [DataRow("NegativeAdd_SumsTwoNegatives", "Passed", NegativeAddFilter, true)]
        [DataRow("NegativeAdd_SumsTwoNegatives", "Failed", NegativeAddFilter, false)]
        [DataRow("NegativeAdd_SumsTwoNegatives", "NotExecuted", NegativeAddFilter, false)]
        [DataRow("Add_TwoAndThree_ReturnsFive", "Passed", NegativeAddFilter, false)]
        [DataRow("Add_TwoAndThree_ReturnsFive", "Passed", "dotnet test --filter FullyQualifiedName=SampleProject.Tests.NegativeAddTests.NegativeAdd_SumsTwoNegatives", false)]
        [DataRow("NegativeAdd_SumsTwoNegatives", "Passed", "dotnet test --filter FullyQualifiedName=SampleProject.Tests.NegativeAddTests.NegativeAdd_SumsTwoNegatives", true)]
        [DataRow("Add_TwoAndThree_ReturnsFive", "Passed", "dotnet test --filter Category=Unit", false)]
        [DataRow("Add_TwoAndThree_ReturnsFive", "Passed", "dotnet test --filter \"(FullyQualifiedName~Add)\"", false)]
        public async Task GradeTrx_RequiresAPassedTestTheFilterNames(string method, string outcome, string command, bool expected)
        {
            var path = Path.Combine(_root, "run.trx");
            await File.WriteAllTextAsync(path, Trx(method, outcome));

            Assert.AreEqual(expected, CriterionCommands.GradeTrx([path], command).Passed);
        }

        [TestMethod]
        public async Task GradeTrx_NoResults_Fails()
        {
            var path = Path.Combine(_root, "empty.trx");
            await File.WriteAllTextAsync(path, "<?xml version=\"1.0\"?><TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results /></TestRun>");

            Assert.IsFalse(CriterionCommands.GradeTrx([path], "dotnet test --filter Category=Unit").Passed);
        }

        private CriterionCommands Commands(int? loopExitCode)
            => CriterionCommands.For(_contract, loopExitCode, (command, ct) =>
            {
                _runs.Add(command);
                return CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct);
            });

        private void WriteNegativeAddTest()
            => File.WriteAllText(
                Path.Combine(_workingDir, "tests", "NegativeAddTests.cs"),
                "namespace SampleProject.Tests;\n\npublic class NegativeAddTests\n{\n    [Fact]\n    public void NegativeAdd_SumsTwoNegatives() => Assert.Equal(-5, Calculator.Add(-2, -3));\n}\n");

        // A one-test TRX in the shape vstest.console writes.
        private static string Trx(string method, string outcome)
        {
            var className = method.StartsWith("NegativeAdd", StringComparison.Ordinal) ? "SampleProject.Tests.NegativeAddTests" : "SampleProject.Tests.CalculatorTests";
            return "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>"
                + $"<UnitTestResult testId=\"t1\" testName=\"{className}.{method}\" outcome=\"{outcome}\" />"
                + "</Results><TestDefinitions>"
                + $"<UnitTest name=\"{className}.{method}\" id=\"t1\"><TestMethod className=\"{className}\" name=\"{method}\" /></UnitTest>"
                + "</TestDefinitions></TestRun>";
        }

        private static string PaginatorSource(string body)
            => "namespace SampleProject;\n\npublic static class Paginator\n{\n    public static int PageCount(int total, int pageSize) => " + body + ";\n}\n";
    }

    // A throwaway copy of tests/Fixtures/SampleProject under root, with the fixtures'
    // isolating Directory.*.props beside it so the copy builds like the original.
    internal static class SampleProjectCopy
    {
        public static string Create(string root)
        {
            var fixtures = Path.Combine(RepoRoot(), "tests", "Fixtures");
            Directory.CreateDirectory(root);
            File.Copy(Path.Combine(fixtures, "Directory.Build.props"), Path.Combine(root, "Directory.Build.props"));
            File.Copy(Path.Combine(fixtures, "Directory.Packages.props"), Path.Combine(root, "Directory.Packages.props"));

            var source = Path.Combine(fixtures, "SampleProject");
            var target = Path.Combine(root, "SampleProject");
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var first = relative.Split(Path.DirectorySeparatorChar)[0];
                if (first is "bin" or "obj")
                {
                    continue;
                }
                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            return target;
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new InvalidOperationException("Could not locate AQueenApp repo root from test base directory.");
        }
    }
}
