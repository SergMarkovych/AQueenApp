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

        [DataTestMethod]
        [DataRow("Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 93 ms - SampleProject.dll (net10.0)", true)]
        [DataRow("Failed!  - Failed:     1, Passed:    12, Skipped:     0, Total:    13, Duration: 1 s - Sample.dll (net10.0)", true)]
        [DataRow("Skipped! - Failed:     0, Passed:     0, Skipped:     2, Total:     2, Duration: 5 ms - Sample.dll (net10.0)", false)]
        [DataRow("No test matches the given testcase filter `NegativeAdd` in C:\\x\\Sample.dll", false)]
        [DataRow("  Passed Add_TwoAndThree_ReturnsFive [1 ms]", false)]
        [DataRow("", false)]
        public void AnyTestPassed_ReadsTheVsTestSummary(string output, bool expected)
            => Assert.AreEqual(expected, CriterionCommands.AnyTestPassed(output));

        [TestMethod]
        public void AnyTestPassed_OneOfSeveralProjectsMatched_Passes()
            => Assert.IsTrue(CriterionCommands.AnyTestPassed(
                "No test matches the given testcase filter `PageCount` in C:\\x\\A.dll\r\n"
                + "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 9 ms - B.dll (net10.0)\r\n"));

        private CriterionCommands Commands(int? loopExitCode)
            => CriterionCommands.For(_contract, loopExitCode, (command, ct) =>
            {
                _runs.Add(command);
                return CriterionCommands.RunAsync(command, _workingDir, ct);
            });

        private void WriteNegativeAddTest()
            => File.WriteAllText(
                Path.Combine(_workingDir, "tests", "NegativeAddTests.cs"),
                "namespace SampleProject.Tests;\n\npublic class NegativeAddTests\n{\n    [Fact]\n    public void NegativeAdd_SumsTwoNegatives() => Assert.Equal(-5, Calculator.Add(-2, -3));\n}\n");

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
