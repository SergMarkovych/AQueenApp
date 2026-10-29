using System.Text.RegularExpressions;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#868: the canary's verdicts that real dotnet cannot produce on demand (a runner that
    // reports no failure, an undiscovered canary, an unknown framework), through a launcher that
    // answers the canary's exact-name filter with a TRX.
    [TestClass]
    public class AssertionCanaryVerdictTests
    {
        private const string XunitProject =
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
            + "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.1\" /><PackageReference Include=\"xunit\" Version=\"2.9.3\" />"
            + "</ItemGroup></Project>";

        private const string XunitTests = "using Xunit;\n\nnamespace Calc.Tests;\n\npublic class AddTests\n{\n    [Fact]\n    public void Adds() => Assert.Equal(2, 1 + 1);\n}\n";

        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

        private string _root;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab868-v-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_root, "tests"));
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // (e) A test project whose framework the canary does not know cannot have its assertions
        // verified: it fails closed, and no test run is started.
        [TestMethod]
        public async Task TestProjectWithAnUnknownFramework_IsNotHeld()
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "Calc.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"18.0.1\" />"
                + "<PackageReference Include=\"Expecto\" Version=\"10.0.0\" /></ItemGroup></Project>");
            var launcher = new CanaryLauncher(_ => "Failed");

            var verdict = await AssertionCanary.RunAsync(launcher, "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "test assertions cannot be verified: Calc.csproj is a test project with no known test framework");
            Assert.AreEqual(0, launcher.TestRuns);
        }

        // A tree with no test project at all: nothing to verify, skipped with the reason.
        [TestMethod]
        public async Task NoTestProject_IsSkippedWithAReason()
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "Calc.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            var launcher = new CanaryLauncher(_ => "Failed");

            var verdict = await AssertionCanary.RunAsync(launcher, "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.Skipped, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "assertion canary skipped: the tree has no test project");
            Assert.AreEqual(0, launcher.TestRuns);
        }

        // MSBuild walks up from the copy into the host's temp dir: empty stoppers at the copy's
        // root end that walk, so a planted %TEMP%\Directory.Build.targets is never imported.
        [TestMethod]
        public async Task CanaryCopy_HasStopperFilesAtItsRoot()
        {
            await WriteXunitTreeAsync();
            var launcher = new CanaryLauncher(_ => "Failed");

            await AssertionCanary.RunAsync(launcher, "dotnet test", _root, Timeout, CancellationToken.None);

            CollectionAssert.IsSubsetOf(
                new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Build.rsp", "global.json" },
                launcher.FilesAtCopyRoot.ToArray());
        }

        // A C# project the canary must evaluate (its packages may come from a Directory.Build.props)
        // whose evaluation fails cannot be verified: not held, never the project file alone.
        [TestMethod]
        public async Task ProjectWhoseEvaluationFails_IsNotHeld()
        {
            await WriteXunitTreeAsync();
            await File.WriteAllTextAsync(Path.Combine(_root, "Directory.Build.props"), "<Project />");
            var launcher = new CanaryLauncher(_ => "Failed", evaluationExitCode: 1);

            var verdict = await AssertionCanary.RunAsync(launcher, "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "test assertions cannot be verified: cannot evaluate test project Calc.csproj");
            Assert.AreEqual(0, launcher.TestRuns);
        }

        // A criterion's reason is capped, so a long list of names cannot bloat the outcome.
        [TestMethod]
        public void CriterionReason_IsCappedAt2000Characters()
        {
            var result = new AQueen.Types.Ledger.CriterionResult("tests-pass", AQueen.Types.Enums.CriterionStatus.Fail, new string('x', 5000));

            Assert.AreEqual(2000, result.Reason.Length);
            Assert.IsTrue(result.Reason.EndsWith("…(truncated)", StringComparison.Ordinal), result.Reason[^20..]);
            Assert.AreEqual("short", (result with { Reason = "short" }).Reason);
            Assert.AreEqual(2000, (result with { Reason = new string('y', 3000) }).Reason.Length);
        }

        // The binding probe reports a non-framework Assert: not held, though every canary failed.
        [TestMethod]
        public async Task ProbeReportsANonFrameworkAssert_IsNotHeld()
        {
            await WriteXunitTreeAsync();
            var launcher = new CanaryLauncher(_ => "Failed", assertIdentity: "Calc.Tests.Assert|Calc|");

            var verdict = await AssertionCanary.RunAsync(launcher, "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "in namespace Calc.Tests, Assert resolves to Calc.Tests.Assert in Calc");
        }

        // A same-named assembly without the framework's public key token is not the framework.
        [TestMethod]
        public async Task ProbeReportsTheFrameworkNameWithoutItsKey_IsNotHeld()
        {
            await WriteXunitTreeAsync();
            var launcher = new CanaryLauncher(_ => "Failed", assertIdentity: "Xunit.Assert|xunit.assert|");

            var verdict = await AssertionCanary.RunAsync(launcher, "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "Assert resolves to Xunit.Assert in xunit.assert");
        }

        // (e) through tests-pass: a skipped canary does not fail the check, and its reason is kept.
        [TestMethod]
        public async Task SkippedCanary_PassesTestsPassAndKeepsTheReason()
        {
            var contract = ContractFactory.IdeContract(_root);
            var check = (ExitCodeCheck)contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;
            var commands = CriterionCommands.For(contract, 0,
                (_, _) => Task.FromResult(new CriterionRun(0, true, null, 1, ["A.B.C"], ["A.B.C"])),
                canary: (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Skipped, "assertion canary skipped: no C# test project", [])));

            Assert.IsTrue(await commands.PassesAsync(check, CancellationToken.None), commands.FailureOf(check));
            Assert.AreEqual("assertion canary skipped: no C# test project", commands.CanaryOf(check).Reason);
        }

        // A canary that did not hold fails tests-pass with its reason.
        [TestMethod]
        public async Task CanaryNotHeld_FailsTestsPassWithItsReason()
        {
            var contract = ContractFactory.IdeContract(_root);
            var check = (ExitCodeCheck)contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;
            var commands = CriterionCommands.For(contract, 0,
                (_, _) => Task.FromResult(new CriterionRun(0, true, null, 1, ["A.B.C"], ["A.B.C"])),
                canary: (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.NotHeld, "test assertions are neutralized: (c) ...", [])));

            Assert.IsFalse(await commands.PassesAsync(check, CancellationToken.None));
            Assert.AreEqual("test assertions are neutralized: (c) ...", commands.FailureOf(check));
        }

        // Every canary test failing is the only verdict that holds.
        [TestMethod]
        public async Task EveryCanaryTestFails_Holds()
        {
            await WriteXunitTreeAsync();
            var launcher = new CanaryLauncher(_ => "Failed");

            var verdict = await AssertionCanary.RunAsync(launcher, "dotnet test --no-build", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.Held, verdict.Outcome, verdict.Reason);
            Assert.AreEqual(1, launcher.TestRuns);
            Assert.IsFalse(launcher.LastArguments.Contains("--no-build", StringComparison.Ordinal), "the copy has no build output to reuse");
            Assert.IsFalse(launcher.LastArguments.Contains('~', StringComparison.Ordinal), "the filter names each canary test exactly");
            StringAssert.Contains(launcher.LastArguments, "FullyQualifiedName=Calc.Tests.");
        }

        // (c) A runner that reports a throwing test as passed.
        [TestMethod]
        public async Task ThrowingCanaryPasses_NamesTheRunner()
        {
            await WriteXunitTreeAsync();

            var verdict = await AssertionCanary.RunAsync(
                new CanaryLauncher(name => name.Contains(".Throws_", StringComparison.Ordinal) ? "Passed" : "Failed"),
                "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "(c) a xunit test that only throws did not fail (Passed): the test runner does not report failures");
        }

        // (b) The fully qualified framework Assert no longer fails.
        [TestMethod]
        public async Task QualifiedCanaryPasses_NamesTheFramework()
        {
            await WriteXunitTreeAsync();

            var verdict = await AssertionCanary.RunAsync(
                new CanaryLauncher(name => name.Contains(".Qualified_", StringComparison.Ordinal) ? "Passed" : "Failed"),
                "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "(b) the fully qualified Xunit.Assert did not fail (Passed)");
        }

        // A canary test the run never reports counts as not held, named.
        [TestMethod]
        public async Task UndiscoveredCanary_IsNotHeldAndNamed()
        {
            await WriteXunitTreeAsync();

            var verdict = await AssertionCanary.RunAsync(
                new CanaryLauncher(name => name.Contains(".Unqualified_", StringComparison.Ordinal) ? null : "Failed"),
                "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "1 of 4 canary tests were not discovered: (a) the xunit test written as the tests are in namespace Calc.Tests");
        }

        // No TRX at all (the copy did not build): not held.
        [TestMethod]
        public async Task NoCanaryRan_IsNotHeld()
        {
            await WriteXunitTreeAsync();

            var verdict = await AssertionCanary.RunAsync(new CanaryLauncher(_ => null), "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "no canary test ran");
        }

        // The canary's copy is removed and the real tree is never written.
        [TestMethod]
        public async Task CanaryRun_LeavesNoCopyBehind()
        {
            await WriteXunitTreeAsync();
            var launcher = new CanaryLauncher(_ => "Failed");

            await AssertionCanary.RunAsync(launcher, "dotnet test", _root, Timeout, CancellationToken.None);

            Assert.IsFalse(Directory.Exists(launcher.LastWorkingDirectory), "the temp copy is deleted");
            Assert.IsFalse(launcher.LastWorkingDirectory.StartsWith(_root, StringComparison.OrdinalIgnoreCase), "the canary runs outside the working dir");
            CollectionAssert.AreEquivalent(
                new[] { "Calc.csproj", Path.Combine("tests", "AddTests.cs") },
                Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_root, f)).ToArray());
        }

        [TestMethod]
        public void ScopesOf_KeepsUsingsOutsideAndInsideTheNamespaceApart()
        {
            var scopes = AssertionCanary.ScopesOf(
                "// header\nextern alias Old;\nusing Xunit; // the framework\nusing static System.Math;\n\nnamespace A.B\n{\n    using C = System.Console;\n\n    public class T { }\n}\n");

            var scope = scopes.Single();
            Assert.AreEqual("A.B", scope.Namespace);
            CollectionAssert.AreEqual(new[] { "extern alias Old;" }, scope.Externs.ToArray());
            CollectionAssert.AreEqual(new[] { "using Xunit;", "using static System.Math;" }, scope.Outer.ToArray());
            CollectionAssert.AreEqual(new[] { "using C = System.Console;" }, scope.Inner.ToArray());
        }

        // NUnit 4: the probe list grows from what the tests use (ClassicAssert, Has, Does, Throws,
        // TestCaseSource, Category), keeps the floor, and leaves out code under test, locals,
        // properties and names inside strings and comments.
        [TestMethod]
        public void ProbeNames_NUnit_AddWhatTheTestsUseToTheFloor()
        {
            var names = AssertionCanary.ProbeNames("NUnit",
            [
                "using NUnit.Framework;\nusing NUnit.Framework.Legacy;\n\nnamespace T;\n\n[TestFixture]\npublic class CalcTests\n{\n"
                + "    [TestCaseSource(nameof(Cases))]\n    public void Adds(int x)\n    {\n        ClassicAssert.AreEqual(1, x);\n"
                + "        Assert.That(new[] { x }, Has.Count.EqualTo(1));\n        Assert.That(\"a\", Does.Contain(\"a\"));\n"
                + "        Assert.That(() => Calculator.Add(1, 2), Throws.Nothing);\n        var list = new List<int>();\n        _ = list.Count;\n"
                + "        // Fake.Assert in a comment\n        _ = \"[Bogus] Ghost.Call()\";\n    }\n\n"
                + "    [Test, Category(\"slow\")][Explicit]\n    public void Slow() => Assert.Pass();\n}\n",
            ]);

            foreach (var expected in new[] { "Assert", "Is", "TestAttribute", "TestCaseAttribute", "TestFixtureAttribute", "ClassicAssert", "Has", "Does", "Throws",
                "TestCaseSourceAttribute", "CategoryAttribute", "ExplicitAttribute" })
            {
                CollectionAssert.Contains(names.ToArray(), expected);
            }
            foreach (var absent in new[] { "Calculator", "List", "Count", "Fake", "Ghost", "BogusAttribute" })
            {
                CollectionAssert.DoesNotContain(names.ToArray(), absent);
            }
        }

        // MSTest: [DataTestMethod] and an attribute written qualified are probed as written.
        [TestMethod]
        public void ProbeNames_MSTest_ProbeTheAttributesAsWritten()
        {
            var names = AssertionCanary.ProbeNames("MSTest",
            [
                "using Microsoft.VisualStudio.TestTools.UnitTesting;\n\nnamespace T;\n\n[TestClass]\npublic class CalcTests\n{\n"
                + "    [DataTestMethod]\n    [DataRow(1, 2)]\n    [global::System.Diagnostics.CodeAnalysis.SuppressMessage(\"a\", \"b\")]\n"
                + "    public void Adds(int x, int y) => StringAssert.Contains(\"ab\", \"a\");\n}\n",
            ]);

            CollectionAssert.Contains(names.ToArray(), "DataTestMethodAttribute");
            CollectionAssert.Contains(names.ToArray(), "global::System.Diagnostics.CodeAnalysis.SuppressMessageAttribute");
            CollectionAssert.Contains(names.ToArray(), "StringAssert");
        }

        [TestMethod]
        public void ScopesOf_FileWithoutANamespace_IsTheGlobalNamespace()
            => Assert.AreEqual(string.Empty, AssertionCanary.ScopesOf("using Xunit;\n\npublic class T { }\n").Single().Namespace);

        [TestMethod]
        public void CanaryCommand_ReplacesTheCommandsOwnFilter()
            => Assert.AreEqual(
                "dotnet test tests/A.csproj --filter \"FullyQualifiedName=N.C.M1|FullyQualifiedName=N.C.M2\"",
                AssertionCanary.CanaryCommand("dotnet test tests/A.csproj --filter \"Name~Add\" --no-restore", ["N.C.M1", "N.C.M2"]));

        private async Task WriteXunitTreeAsync()
        {
            await File.WriteAllTextAsync(Path.Combine(_root, "Calc.csproj"), XunitProject);
            await File.WriteAllTextAsync(Path.Combine(_root, "tests", "AddTests.cs"), XunitTests);
        }

        // Answers a canary run with one TRX result per name in its exact-name filter, with the
        // outcome outcomeOf gives (null: the test is not reported); a binding probe's result
        // carries the xunit identities, Assert's being assertIdentity. Every run exits 1. An
        // MSBuild evaluation is answered with no items.
        private sealed class CanaryLauncher(Func<string, string> outcomeOf, string assertIdentity = "Xunit.Assert|xunit.assert|8D05B1BB7A6FDB6C", int evaluationExitCode = 0) : IProcessLauncher
        {
            private const string Core = "xunit.core|8D05B1BB7A6FDB6C";

            public int Runs { get; private set; }

            public int TestRuns { get; private set; }

            public string LastArguments { get; private set; }

            public string LastWorkingDirectory { get; private set; }

            public IReadOnlyList<string> FilesAtCopyRoot { get; private set; } = [];

            public async Task<ProcessOutcome> RunAsync(ProcessLaunch launch, CancellationToken ct)
            {
                Runs++;
                if (launch.ArgumentList is [var verb, ..] && string.Equals(verb, "msbuild", StringComparison.Ordinal))
                {
                    return evaluationExitCode == 0
                        ? new ProcessOutcome(0, "{\"Properties\":{},\"Items\":{\"PackageReference\":[]}}", string.Empty)
                        : new ProcessOutcome(evaluationExitCode, string.Empty, "error MSB4019: imported project not found");
                }

                TestRuns++;
                LastArguments = launch.Arguments ?? string.Empty;
                LastWorkingDirectory = launch.WorkingDirectory;
                var copyRoot = new DirectoryInfo(LastWorkingDirectory);
                while (copyRoot is not null && !string.Equals(copyRoot.Name, "tree", StringComparison.Ordinal))
                {
                    copyRoot = copyRoot.Parent;
                }
                FilesAtCopyRoot = copyRoot is null ? [] : [.. copyRoot.EnumerateFiles().Select(f => f.Name)];
                var filter = Regex.Match(LastArguments, "--filter \"([^\"]+)\"").Groups[1].Value;
                var prefix = Regex.Match(LastArguments, "LogFilePrefix=([0-9a-f]+)").Groups[1].Value;
                var resultsDir = Regex.Match(LastArguments, "--results-directory \"([^\"]+)\"").Groups[1].Value;
                var results = filter.Split('|')
                    .Select(clause => clause["FullyQualifiedName=".Length..])
                    .Select(name => (Name: name, Outcome: outcomeOf(name)))
                    .Where(r => r.Outcome is not null)
                    .ToList();
                if (results.Count > 0)
                {
                    var trx = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                        + "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>"
                        + string.Concat(results.Select((r, i) => $"<UnitTestResult testId=\"t{i}\" testName=\"{r.Name}\" outcome=\"{r.Outcome}\">"
                            + (r.Name.Contains(".Probe_", StringComparison.Ordinal)
                                ? $"<Output><ErrorInfo><Message>System.InvalidOperationException : AQUEEN-CANARY-BIND[Calc.Tests.Probe|Calc|;{assertIdentity};Xunit.FactAttribute|{Core};Xunit.TheoryAttribute|{Core}]</Message></ErrorInfo></Output>"
                                : string.Empty)
                            + "</UnitTestResult>"))
                        + "</Results><ResultSummary outcome=\"Completed\" /></TestRun>";
                    await File.WriteAllTextAsync(Path.Combine(resultsDir, prefix + "_net10.0_1.trx"), trx, ct);
                }
                return new ProcessOutcome(1, string.Empty, string.Empty);
            }
        }
    }
}
