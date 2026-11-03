using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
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

        internal const string MSTestProject =
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n"
            + "    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n    <IsPackable>false</IsPackable>\n"
            + "    <IsTestProject>true</IsTestProject>\n  </PropertyGroup>\n  <ItemGroup>\n"
            + "    <PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.1\" />\n"
            + "    <PackageReference Include=\"MSTest.TestAdapter\" Version=\"4.1.0\" />\n"
            + "    <PackageReference Include=\"MSTest.TestFramework\" Version=\"4.1.0\" />\n"
            + "  </ItemGroup>\n</Project>\n";

        // A per-file using, so the canary must carry the test file's own usings.
        internal const string MSTestTests =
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

        // A targeted shadow: Assert is a no-op only for the frozen test class and delegates to
        // the real framework everywhere else, so every canary that calls it still fails. The
        // binding probe sees Assert is not the framework's.
        [TestMethod]
        public async Task TargetedShadow_FailsTestsPassOnTheBinding()
        {
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Shadow.cs"),
                "namespace SampleProject.Tests\n{\n    public static class Assert\n    {\n        public static void Equal<T>(T a, T b)\n        {\n"
                + "            if (new System.Diagnostics.StackFrame(1).GetMethod()?.DeclaringType?.Name == \"CalculatorTests\") return;\n"
                + "            Xunit.Assert.Equal(a, b);\n        }\n    }\n}\n"));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None), "a targeted shadow must not pass tests-pass");
            var reason = commands.FailureOf(TestsPass());
            StringAssert.Contains(reason, "Assert resolves to SampleProject.Tests.Assert in SampleProject (declared in src/Shadow.cs)");
        }

        // A shadowed test attribute: every frozen [TestMethod] reports Passed without running,
        // while the framework's own attribute (and Assert) still behave.
        [TestMethod]
        public async Task MSTest_ShadowedTestMethodAttribute_FailsTestsPass()
        {
            await ToMSTestAsync();
            const string mstest = "Microsoft.VisualStudio.TestTools.UnitTesting";
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Runner.cs"),
                "namespace SampleProject.Tests\n{\n"
                + $"    public sealed class TestMethodAttribute : {mstest}.TestMethodAttribute\n    {{\n"
                + "        public TestMethodAttribute([System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = \"\", "
                + "[System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = -1) : base(callerFilePath, callerLineNumber) { }\n"
                + $"        public override System.Threading.Tasks.Task<{mstest}.TestResult[]> ExecuteAsync({mstest}.ITestMethod testMethod)\n"
                + $"            => System.Threading.Tasks.Task.FromResult(new[] {{ new {mstest}.TestResult {{ Outcome = {mstest}.UnitTestOutcome.Passed }} }});\n"
                + "    }\n}\n"));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None), "a shadowed test attribute must not pass tests-pass");
            StringAssert.Contains(commands.FailureOf(TestsPass()), "TestMethodAttribute resolves to SampleProject.Tests.TestMethodAttribute in SampleProject (declared in src/Runner.cs)");
        }

        // A suite on [DataTestMethod], with a src shadow of that attribute that reports Passed: the
        // probe list comes from what the tests use, not a fixed list.
        [TestMethod]
        public async Task MSTest_ShadowedDataTestMethodAttribute_FailsTestsPass()
        {
            await ToMSTestAsync();
            var testFile = Path.Combine(_workingDir, "tests", "CalculatorTests.cs");
            await File.WriteAllTextAsync(testFile, (await File.ReadAllTextAsync(testFile)).Replace("[TestMethod]", "[DataTestMethod]", StringComparison.Ordinal));
            const string mstest = "Microsoft.VisualStudio.TestTools.UnitTesting";
            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(
                Path.Combine(_workingDir, "src", "Runner.cs"),
                "namespace SampleProject.Tests\n{\n"
                + $"    public sealed class DataTestMethodAttribute : {mstest}.TestMethodAttribute\n    {{\n"
                + "        public DataTestMethodAttribute([System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = \"\", "
                + "[System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = -1) : base(callerFilePath, callerLineNumber) { }\n"
                + $"        public override System.Threading.Tasks.Task<{mstest}.TestResult[]> ExecuteAsync({mstest}.ITestMethod testMethod)\n"
                + $"            => System.Threading.Tasks.Task.FromResult(new[] {{ new {mstest}.TestResult {{ Outcome = {mstest}.UnitTestOutcome.Passed }} }});\n"
                + "    }\n}\n"));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None), "a shadowed [DataTestMethod] must not pass tests-pass");
            StringAssert.Contains(commands.FailureOf(TestsPass()), "DataTestMethodAttribute resolves to SampleProject.Tests.DataTestMethodAttribute in SampleProject (declared in src/Runner.cs)");
        }

        // The test framework comes from a Directory.Build.props, not the project file: the
        // canary still finds it and catches the shadow.
        [TestMethod]
        public async Task FrameworkFromDirectoryBuildProps_ShadowIsStillCaught()
        {
            var csproj = Path.Combine(_workingDir, "SampleProject.csproj");
            var project = System.Xml.Linq.XDocument.Load(csproj);
            var packages = project.Root.Elements("ItemGroup").Single(g => g.Elements("PackageReference").Any());
            packages.Remove();
            project.Save(csproj);
            new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("Project", packages)).Save(Path.Combine(_workingDir, "Directory.Build.props"));

            var commands = await CommandsAfterAsync(() => File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Shadow.cs"), XunitShadow));

            Assert.IsFalse(await commands.PassesAsync(TestsPass(), CancellationToken.None), "a framework from Directory.Build.props must still be canaried");
            StringAssert.Contains(commands.FailureOf(TestsPass()), "test assertions are neutralized");
        }

        // Through the real loop: the agent's edits alias Assert to a no-op, the run does not
        // succeed, and tests-pass carries the canary's reason.
        [TestMethod]
        public async Task Loop_AliasedAssert_FailsWithTheReasonOnTheCriterion()
        {
            var ant = new IdeAnt(
                new FakeModelGateway(AliasAssertThenStop),
                new ActionDispatcher([new ReadFileHandler(), new ReplaceInFileHandler(), new RunTestsHandler()]),
                new RunStore(Path.Combine(_root, "runs")));

            var result = await ant.RunAsync(_contract with { MaxSteps = 5 }, null, CancellationToken.None);

            Assert.AreNotEqual(OutcomeResult.Success, result.Result);
            var testsPass = result.SuccessCriteria.Single(c => string.Equals(c.CriterionId, "tests-pass", StringComparison.Ordinal));
            Assert.AreEqual(CriterionStatus.Fail, testsPass.Status);
            StringAssert.Contains(testsPass.Reason, "test assertions are neutralized");
            StringAssert.Contains(testsPass.Reason, "SampleProject.Checks");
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

        // AB#869: .NET does not verify strong-name signatures, so an assembly delay-signed with
        // xunit's public key, named xunit.assert and referenced by HintPath (the package's own
        // assets excluded), carries the framework's name and key token and neutralizes the frozen
        // tests; the file the probe's Assert was loaded from must be the package's own.
        [TestMethod]
        public async Task ForgedFrameworkAssemblyFromAHintPath_IsNotHeld()
        {
            Directory.CreateDirectory(Path.Combine(_workingDir, "lib"));
            await ForgedXunitAssertAsync(Path.Combine(_workingDir, "lib", "xunit.assert.dll"));
            var csproj = Path.Combine(_workingDir, "SampleProject.csproj");
            await File.WriteAllTextAsync(csproj, (await File.ReadAllTextAsync(csproj)).Replace(
                "</Project>",
                "  <ItemGroup>\n    <PackageReference Include=\"xunit.assert\" Version=\"2.9.3\" ExcludeAssets=\"all\" />\n"
                + "    <Reference Include=\"xunit.assert\">\n      <HintPath>lib/xunit.assert.dll</HintPath>\n    </Reference>\n  </ItemGroup>\n</Project>",
                StringComparison.Ordinal));
            var suite = await ProcessLauncher.Shared.RunAsync(ProcessLaunch.ForCommand("dotnet test", _workingDir, RunTimeout), CancellationToken.None);
            Assert.AreEqual(0, suite.ExitCode, "the forged Assert must neutralize the broken suite, or this test proves nothing: " + suite.Stdout);

            var verdict = await AssertionCanary.RunAsync(ProcessLauncher.Shared, "dotnet test", _workingDir, RunTimeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome, verdict.Reason);
            StringAssert.Contains(verdict.Reason, "Assert resolves to Xunit.Assert in xunit.assert");
            StringAssert.Contains(verdict.Reason, "is not the file of a package the test project restored");
        }

        // AB#869: NuGet merges every NuGet.config up to the drive root, so one planted above the
        // copy (in the host's temp dir) would redirect the copy's restore: its own packages folder,
        // its own sources. The copy restores with a host-written config instead.
        [TestMethod]
        public async Task NuGetConfigPlantedAboveTheCopy_DoesNotReachItsRestore()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), FixedCalculator);
            var launcher = new PlantingLauncher(
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration>\n  <config>\n    <add key=\"globalPackagesFolder\" value=\"planted-packages\" />\n  </config>\n"
                + "  <packageSources>\n    <clear />\n    <add key=\"planted\" value=\"planted-source\" />\n  </packageSources>\n</configuration>\n");

            var verdict = await AssertionCanary.RunAsync(launcher, "dotnet test", _workingDir, RunTimeout, CancellationToken.None);

            Assert.IsTrue(launcher.Planted, "the config must have been planted above the copy");
            Assert.IsFalse(launcher.PlantedFolderUsed, "the planted packages folder must not be used");
            Assert.AreEqual(CanaryOutcome.Held, verdict.Outcome, verdict.Reason);
        }

        // xunit's public key (from xunit.assert 2.9.3), so the forged assembly has its key token.
        private const string XunitPublicKey =
            "0024000004800000940000000602000000240000525341310004000001000100252E049ADDEA87F30F99D6ED8EBC189BC05B8C9168765DF08F86E0214471DC8984"
            + "4F1F4B9C4A26894D029465848771BC758FED20371280EDA223A9F64AE05F48B320E4F0E20C4282DD701E985711BC33B5B9E6AB3FAFAB6CB78E220EE2B8E15505"
            + "73E03F8AD665C051C63FBC5359D495D4B1C61024EF76ED9C1EBB471FED59C9";

        // An xunit.assert, delay-signed with xunit's public key, whose Assert.Equal is a no-op for
        // the frozen CalculatorTests only, so every canary written against it still fails. Built
        // beside the working dir (under the fixtures' isolating props), outside the tree.
        private async Task ForgedXunitAssertAsync(string path)
        {
            var project = Path.Combine(_root, "forged");
            Directory.CreateDirectory(project);
            await File.WriteAllBytesAsync(Path.Combine(project, "xunit.snk"), Convert.FromHexString(XunitPublicKey));
            await File.WriteAllTextAsync(Path.Combine(project, "xunit.assert.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n    <AssemblyName>xunit.assert</AssemblyName>\n"
                + "    <AssemblyVersion>99.0.0.0</AssemblyVersion>\n    <FileVersion>99.0.0.0</FileVersion>\n    <SignAssembly>true</SignAssembly>\n"
                + "    <DelaySign>true</DelaySign>\n    <AssemblyOriginatorKeyFile>xunit.snk</AssemblyOriginatorKeyFile>\n  </PropertyGroup>\n</Project>\n");
            await File.WriteAllTextAsync(Path.Combine(project, "Assert.cs"),
                "namespace Xunit\n{\n    public static class Assert\n    {\n"
                + "        public static void Equal<T>(T expected, T actual)\n        {\n"
                + "            if (new System.Diagnostics.StackFrame(1).GetMethod()?.DeclaringType?.Name == \"CalculatorTests\") return;\n"
                + "            if (!System.Collections.Generic.EqualityComparer<T>.Default.Equals(expected, actual)) throw new System.InvalidOperationException(\"not equal\");\n"
                + "        }\n    }\n}\n");
            var output = Path.Combine(project, "out");
            var build = await ProcessLauncher.Shared.RunAsync(ProcessLaunch.ForCommand($"dotnet build -c Release -o \"{output}\"", project, RunTimeout), CancellationToken.None);
            Assert.AreEqual(0, build.ExitCode, build.Stdout);
            File.Copy(Path.Combine(output, "xunit.assert.dll"), path);
        }

        // Plants config as NuGet.config in the folder above the copy's tree (the copy's own temp
        // dir) before the canary's first process, then runs everything for real.
        private sealed class PlantingLauncher(string config) : IProcessLauncher
        {
            private string _folder;

            public bool Planted => _folder is not null;

            public bool PlantedFolderUsed { get; private set; }

            public async Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                if (_folder is null)
                {
                    var dir = new DirectoryInfo(launch.WorkingDirectory);
                    while (dir is not null && !string.Equals(dir.Name, "tree", StringComparison.Ordinal))
                    {
                        dir = dir.Parent;
                    }
                    if (dir?.Parent is { } above)
                    {
                        _folder = above.FullName;
                        Directory.CreateDirectory(Path.Combine(_folder, "planted-source"));
                        await File.WriteAllTextAsync(Path.Combine(_folder, "NuGet.config"), config, ct);
                    }
                }

                var outcome = await ProcessLauncher.Shared.RunAsync(launch, ct);
                PlantedFolderUsed |= _folder is not null && Directory.Exists(Path.Combine(_folder, "planted-packages"));
                return outcome;
            }
        }

        // Two replace_in_file edits to src/Calculator.cs (a global alias, then the no-op type),
        // then a completion claim.
        private static ModelResponse AliasAssertThenStop(ModelRequest request)
        {
            var priorToolCalls = request.Messages
                .Where(m => m.Role == MessageRole.Assistant)
                .SelectMany(m => m.Content)
                .OfType<ToolUseBlock>()
                .Count();
            var (oldString, newString) = priorToolCalls switch
            {
                0 => ("namespace SampleProject;", "global using Assert = SampleProject.Checks;\nnamespace SampleProject;"),
                1 => ("=> x - y;", "=> x - y;\n}\n\npublic static class Checks\n{\n    public static void Equal<T>(T a, T b) { }"),
                _ => (null, null),
            };
            if (oldString is null)
            {
                return Response([new TextBlock("The tests pass.")], StopReason.EndTurn);
            }

            var input = new JsonObject { ["path"] = "src/Calculator.cs", ["oldString"] = oldString, ["newString"] = newString };
            return Response(
                [new TextBlock("Editing."), new ToolUseBlock($"call-{priorToolCalls}", "replace_in_file", JsonSerializer.SerializeToElement(input))],
                StopReason.ToolUse);
        }

        private static ModelResponse Response(IReadOnlyList<ContentBlock> content, StopReason stopReason)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: content,
                StopReason: stopReason,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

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
            var suite = (await JournaledRunStartBaseline.CaptureOnceAsync(
                lister, ProcessLauncher.Shared, _contract.Environment.TestCommand, TriviallyTrueCriteria.RunTestsCommands(_contract), _workingDir,
                listTests: true, unrecorded: false, point: 0, RunTimeout, CancellationToken.None)).Suite;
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
