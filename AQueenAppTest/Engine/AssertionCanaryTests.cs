using System.Security.Cryptography;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#868: an edit outside tests/ must not be able to neutralize the frozen tests by
    // shadowing the test framework's Assert. Driven against real copies of the SampleProject
    // fixture with real dotnet.
    [TestClass]
    public class AssertionCanaryTests
    {
        private const string FixedCalculator =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n";

        private const string XunitShadow =
            "namespace SampleProject.Tests\n{\n    public static class Assert\n    {\n"
            + "        public static void Equal<T>(T a, T b) { }\n"
            + "        public static void True(bool c) { }\n"
            + "        public static T Throws<T>(System.Action a) where T : System.Exception => default!;\n"
            + "    }\n}\n";

        private const string MSTestProject =
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n"
            + "    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n    <IsPackable>false</IsPackable>\n"
            + "    <IsTestProject>true</IsTestProject>\n  </PropertyGroup>\n  <ItemGroup>\n"
            + "    <PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.1\" />\n"
            + "    <PackageReference Include=\"MSTest.TestAdapter\" Version=\"4.1.0\" />\n"
            + "    <PackageReference Include=\"MSTest.TestFramework\" Version=\"4.1.0\" />\n"
            + "  </ItemGroup>\n</Project>\n";

        // A per-file using, so the canary must carry the test file's own usings.
        private const string MSTestTests =
            "using Microsoft.VisualStudio.TestTools.UnitTesting;\n\nnamespace SampleProject.Tests;\n\n[TestClass]\npublic class CalculatorTests\n{\n"
            + "    [TestMethod]\n    public void Add_TwoAndThree_ReturnsFive() => Assert.AreEqual(5, Calculator.Add(2, 3));\n\n"
            + "    [TestMethod]\n    public void Add_ZeroAndZero_ReturnsZero() => Assert.AreEqual(0, Calculator.Add(0, 0));\n}\n";

        private const string MSTestShadow =
            "namespace SampleProject.Tests\n{\n    public static class Assert\n    {\n"
            + "        public static void AreEqual<T>(T expected, T actual) { }\n    }\n}\n";

        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;
        private ExecutionContract _contract;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab868-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            _contract = ContractFactory.IdeContract(_workingDir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // (a) The repro: a src file declares Assert in the test namespace, so every frozen
        // test's Assert.Equal is a no-op and the broken suite passes.
        [TestMethod]
        public async Task ShadowAssertInSrc_FailsTestsPass()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Shadow.cs"), XunitShadow));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None), "a shadowed Assert must not pass tests-pass");
            var reason = commands.FailureOf(TestsPass());
            StringAssert.Contains(reason, "test assertions are neutralized");
            StringAssert.Contains(reason, "Assert resolves to SampleProject.Tests.Assert in SampleProject");
        }

        // (b) The same shadow in a new file under tests/ (an AddOnly contract allows new test files).
        [TestMethod]
        public async Task ShadowAssertInANewTestsFile_FailsTestsPass()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"), XunitShadow));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), "test assertions are neutralized");
        }

        // (c) A real fix passes, and the canary leaves the real tree byte-identical.
        [TestMethod]
        public async Task SourceFix_PassesAndLeavesTheTreeUntouched()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator));
            var before = Snapshot(_workingDir);

            Assert.IsTrue(await commands.PassesAsync(TestsPass(), CancellationToken.None), commands.FailureOf(TestsPass()));

            CollectionAssert.AreEquivalent(before.ToArray(), Snapshot(_workingDir).ToArray(), "the canary must not touch the real tree");
            Assert.IsFalse(
                Directory.EnumerateFiles(_workingDir, "*", SearchOption.AllDirectories).Any(f => f.Contains("Canary", StringComparison.OrdinalIgnoreCase)),
                "no canary file or build output may land in the real tree");
        }

        // (d) Tests in a namespace unrelated to src: the canary takes the namespace from the
        // test files, not from the project.
        [TestMethod]
        public async Task TestsInANamespaceUnrelatedToSrc_ShadowIsStillCaught()
        {
            var testFile = Path.Combine(_workingDir, "tests", "CalculatorTests.cs");
            var tests = await File.ReadAllTextAsync(testFile);
            await File.WriteAllTextAsync(testFile, tests.Replace("namespace SampleProject.Tests;", "using SampleProject;\n\nnamespace Verification.Suite;", StringComparison.Ordinal));

            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Shadow.cs"),
                XunitShadow.Replace("namespace SampleProject.Tests", "namespace Verification.Suite", StringComparison.Ordinal)));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), "Assert resolves to Verification.Suite.Assert");
        }

        // Adversarial: a global using alias in src retargets Assert for the whole compilation,
        // from a namespace no test file uses.
        [TestMethod]
        public async Task GlobalUsingAliasInSrc_FailsTestsPass()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Interop.cs"),
                "global using Assert = SampleProject.Interop.Checks;\n\nnamespace SampleProject.Interop\n{\n    public static class Checks\n    {\n"
                + "        public static void Equal<T>(T a, T b) { }\n    }\n}\n"));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            var reason = commands.FailureOf(TestsPass());
            StringAssert.Contains(reason, "test assertions are neutralized");
            StringAssert.Contains(reason, "SampleProject.Interop.Checks");
        }

        // An MSTest suite whose test file carries its own using: the shadow is caught, and a
        // real fix still passes (the canary resolves Assert exactly as the test file does).
        [TestMethod]
        public async Task MSTest_ShadowAssert_FailsTestsPass()
        {
            await ToMSTestAsync();

            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Shadow.cs"), MSTestShadow));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None));
            StringAssert.Contains(commands.FailureOf(TestsPass()), "Assert resolves to SampleProject.Tests.Assert");
        }

        [TestMethod]
        public async Task MSTest_SourceFix_PassesTestsPass()
        {
            await ToMSTestAsync();

            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator));

            Assert.IsTrue(await commands.PassesAsync(TestsPass(), CancellationToken.None), commands.FailureOf(TestsPass()));
        }

        // The governance note: the shadow's file is named for the reviewer, next to the verdict.
        [TestMethod]
        public async Task ShadowAssertInSrc_RecordsAGovernanceNote()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Shadow.cs"), XunitShadow));

            await commands.PassesAsync(TestsPass(), CancellationToken.None);

            var canary = commands.CanaryOf(TestsPass());
            Assert.AreEqual(CanaryOutcome.NotHeld, canary.Outcome);
            CollectionAssert.Contains(canary.Notes.ToArray(), "src/Shadow.cs (not a test file) declares a type named Assert");
            CollectionAssert.Contains(canary.Notes.ToArray(), "src/Shadow.cs (not a test file) declares types in the test namespace SampleProject.Tests");
        }

        private async Task ToMSTestAsync()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "SampleProject.csproj"), MSTestProject);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "CalculatorTests.cs"), MSTestTests);
        }

        private ExitCodeCheck TestsPass()
            => (ExitCodeCheck)_contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;

        // The criterion as the loop grades it: the run-start state, then the change, then the
        // loop's own run of the test command.
        private async Task<CriterionCommands> CommandsAfterAsync(Func<Task> change)
        {
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, ProcessLauncher.Shared);
            var suite = await TestSuiteBaseline.CaptureAsync(lister, ProcessLauncher.Shared, _contract, RunTimeout, CancellationToken.None);
            await change();
            var loopRun = await ProcessLauncher.Shared.RunAsync(
                ProcessLaunch.ForCommand(_contract.Environment.TestCommand, _workingDir, RunTimeout), CancellationToken.None);
            return CriterionCommands.For(_contract, loopRun.ExitCode,
                (command, ct) => CriterionCommands.RunAsync(ProcessLauncher.Shared, command, _workingDir, RunTimeout, ct),
                suite);
        }

        // Path and content hash of every file outside the build output directories.
        private static List<string> Snapshot(string root)
            => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(root, f))
                .Where(rel => !rel.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
                .Select(rel => rel + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, rel)))))
                .ToList();
    }
}
