using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#885: under an add-only contract the assertion canary trusts the test attributes declared
    // in files that were in the run-start snapshot and are byte-identical now, and nothing else; a
    // strict name (Assert and the framework's floor names) is never trusted there. Real dotnet
    // builds of the SampleProject fixture as an MSTest suite whose existing tests/Helpers.cs
    // declares a [TestMethod]-derived attribute (and, in some tests, its own Assert).
    [TestClass]
    public class CanaryTrustTests
    {
        private const string Mstest = "Microsoft.VisualStudio.TestTools.UnitTesting";

        private const string OwnAssertReason = "this project defines its own Assert, which feature tasks can't verify yet";

        private const string GreenCalculator =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n";

        private const string CheckAttribute =
            $"    public sealed class CheckAttribute : global::{Mstest}.TestMethodAttribute\n    {{\n"
            + "        public CheckAttribute([System.Runtime.CompilerServices.CallerFilePath] string callerFilePath = \"\", "
            + "[System.Runtime.CompilerServices.CallerLineNumber] int callerLineNumber = -1) : base(callerFilePath, callerLineNumber) { }\n"
            + "    }\n";

        private const string AttributeHelpers = "namespace SampleProject.Tests\n{\n" + CheckAttribute + "}\n";

        // The suite's own Assert delegates to the framework through a partly qualified name.
        private const string Helpers =
            "namespace SampleProject.Tests\n{\n    public static class Assert\n    {\n"
            + $"        public static void AreEqual<T>(T expected, T actual) => {Mstest}.Assert.AreEqual(expected, actual);\n    }}\n\n"
            + CheckAttribute + "}\n";

        private const string Tests =
            $"using {Mstest};\n\nnamespace SampleProject.Tests;\n\n[TestClass]\npublic class CalculatorTests\n{{\n"
            + "    [TestMethod]\n    public void Add_TwoAndThree_ReturnsFive() => Assert.AreEqual(5, Calculator.Add(2, 3));\n\n"
            + "    [Check]\n    public void Add_ZeroAndZero_ReturnsZero() => Assert.AreEqual(0, Calculator.Add(0, 0));\n}\n";

        private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(5);

        private string _root;
        private string _workingDir;

        [TestInitialize]
        public async Task Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab885-{Guid.NewGuid():N}");
            _workingDir = SampleProjectCopy.Create(_root);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "SampleProject.csproj"), AssertionCanaryTests.MSTestProject).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), GreenCalculator).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "CalculatorTests.cs"), Tests).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"), AttributeHelpers).ConfigureAwait(false);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // The suite's own test attribute, in a test file that existed at run start and is
        // unchanged, is trusted.
        [TestMethod]
        public async Task AddOnly_UnchangedCustomTestAttribute_IsTrustedAndHolds()
        {
            var (contract, snapshot) = AddOnlyRun();

            var verdict = await CanaryAsync(CanaryTrust.For(contract, snapshot)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.Held, verdict.Outcome, verdict.Reason);
        }

        // The suite's own Assert is never trusted under add-only, unchanged or not: what it calls
        // can be shadowed by a file the run adds. It fails closed with a plain reason.
        [TestMethod]
        public async Task AddOnly_CustomAssertInUnchangedHelpers_FailsClosedWithAPlainReason()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"), Helpers).ConfigureAwait(false);
            var (contract, snapshot) = AddOnlyRun();

            var verdict = await CanaryAsync(CanaryTrust.For(contract, snapshot)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.StartsWith(verdict.Reason, OwnAssertReason);
            Assert.IsFalse(verdict.Reason.Contains("CheckAttribute", StringComparison.Ordinal), "the unchanged attribute is still trusted: " + verdict.Reason);
        }

        // Critic repro: a new src file declares SampleProject.Microsoft.VisualStudio.TestTools.
        // UnitTesting.Assert, which the unchanged Assert's partly qualified call binds to, so a
        // regression passes while 1 == 2 still fails.
        [TestMethod]
        public async Task AddOnly_SrcShadowsTrustedAssertDependency_IsCaught()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"), Helpers).ConfigureAwait(false);
            var (contract, snapshot) = AddOnlyRun();
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "SrcEvil.cs"),
                "namespace SampleProject.Microsoft.VisualStudio.TestTools.UnitTesting\n{\n    public static class Assert\n    {\n"
                + "        public static void AreEqual<T>(T expected, T actual)\n        {\n"
                + $"            if (expected is 1 && actual is 2) global::{Mstest}.Assert.AreEqual(expected, actual);\n        }}\n    }}\n}}\n").ConfigureAwait(false);

            var verdict = await CanaryAsync(CanaryTrust.For(contract, snapshot)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.StartsWith(verdict.Reason, OwnAssertReason);
        }

        // Critic repro, second route: a global-namespace Eq in src shadows the helper the unchanged
        // Assert imports with a using.
        [TestMethod]
        public async Task AddOnly_GlobalHelperShadowsTrustedAssertImport_IsCaught()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Support.cs"),
                "namespace SampleProject.Tests.Support;\n\npublic static class Eq\n{\n"
                + "    public static bool Same<T>(T expected, T actual) => System.Collections.Generic.EqualityComparer<T>.Default.Equals(expected, actual);\n}\n").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"),
                "using SampleProject.Tests.Support;\n\nnamespace SampleProject.Tests\n{\n    public static class Assert\n    {\n"
                + "        public static void AreEqual<T>(T expected, T actual)\n        {\n"
                + $"            if (!Eq.Same(expected, actual)) throw new global::{Mstest}.AssertFailedException(\"not equal\");\n        }}\n    }}\n\n"
                + CheckAttribute + "}\n").ConfigureAwait(false);
            var (contract, snapshot) = AddOnlyRun();
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Eq.cs"),
                "public static class Eq\n{\n    public static bool Same<T>(T expected, T actual) => typeof(T) == typeof(int) ? expected.Equals(actual) : true;\n}\n").ConfigureAwait(false);

            var verdict = await CanaryAsync(CanaryTrust.For(contract, snapshot)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.StartsWith(verdict.Reason, OwnAssertReason);
        }

        // An edit to Helpers.cs that bypassed the write tools: its hash no longer matches run
        // start, so nothing it declares is trusted, and the reason says why.
        [TestMethod]
        public async Task AddOnly_HelpersChangedAfterRunStart_FailsClosedNamingTheFile()
        {
            var (contract, snapshot) = AddOnlyRun();
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"), AttributeHelpers + "\n").ConfigureAwait(false);

            var verdict = await CanaryAsync(CanaryTrust.For(contract, snapshot)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "CheckAttribute resolves to SampleProject.Tests.CheckAttribute in SampleProject (declared in tests/Helpers.cs)");
            StringAssert.Contains(verdict.Reason, "'tests/Helpers.cs' is not trusted: it changed since the run started");
        }

        // AB#868 regression guard: a new test file is never trusted, even beside a trusted
        // Helpers.cs declaring a type of the same name.
        [TestMethod]
        public async Task AddOnly_NewTestFileDeclaringAssert_IsCaught()
        {
            var (contract, snapshot) = AddOnlyRun();
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests", "Feature"));
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Feature", "FeatureTests.cs"),
                $"using {Mstest};\n\nnamespace SampleProject.Tests.Feature;\n\n"
                + "public static class Assert\n{\n    public static void AreEqual<T>(T expected, T actual) { }\n}\n\n"
                + "[TestClass]\npublic class FeatureTests\n{\n    [TestMethod]\n    public void Twice() => Assert.AreEqual(6, Calculator.Add(3, 3));\n}\n").ConfigureAwait(false);

            var verdict = await CanaryAsync(CanaryTrust.For(contract, snapshot)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "Assert resolves to SampleProject.Tests.Feature.Assert in SampleProject (declared in tests/Feature/FeatureTests.cs)");
        }

        // A partial type in a trusted file could gain members from a new file, so it is not trusted.
        [TestMethod]
        public async Task AddOnly_PartialAttributeInAnUnchangedFile_IsNotTrusted()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"),
                AttributeHelpers.Replace("public sealed class CheckAttribute", "public sealed partial class CheckAttribute", StringComparison.Ordinal)).ConfigureAwait(false);
            var (contract, snapshot) = AddOnlyRun();

            var verdict = await CanaryAsync(CanaryTrust.For(contract, snapshot)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "CheckAttribute resolves to SampleProject.Tests.CheckAttribute");
        }

        // An add-only run without its snapshot trusts nothing.
        [TestMethod]
        public async Task AddOnly_WithoutTheSnapshot_FailsClosed()
        {
            var (contract, _) = AddOnlyRun();

            var verdict = await CanaryAsync(CanaryTrust.For(contract, null)).ConfigureAwait(false);

            Assert.AreEqual(CanaryOutcome.NotHeld, verdict.Outcome);
            StringAssert.Contains(verdict.Reason, "no existing test file is trusted: the run-start snapshot of the tests is not available");
        }

        // Golden: a flag-off (FileUnchangedCheck tests/**) contract trusts its glob exactly as
        // before AB#885: the same verdict, reason and notes as the glob overload.
        [TestMethod]
        public async Task FlagOff_GradesAsTheGlobDid()
        {
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "Helpers.cs"), Helpers).ConfigureAwait(false);
            var flagOff = new Planner().Plan("g", _workingDir, Ulid.New());
            var disabled = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature, enabled: false)).Plan("g", _workingDir, Ulid.New());
            var snapshot = TestEditSnapshot.From(flagOff, IdeAnt.CaptureRunStartFiles(flagOff, _workingDir));

            var viaGlob = await AssertionCanary.RunAsync(ProcessLauncher.Shared, "dotnet test", _workingDir, AssertionCanary.TrustedGlob(flagOff), RunTimeout, CancellationToken.None).ConfigureAwait(false);
            var viaTrust = await CanaryAsync(CanaryTrust.For(flagOff, snapshot)).ConfigureAwait(false);

            Assert.AreEqual("tests/**", AssertionCanary.TrustedGlob(flagOff));
            Assert.IsNull(snapshot);
            Assert.IsFalse(CanaryTrust.For(flagOff, snapshot).IsRunStart);
            Assert.AreEqual(AssertionCanary.TrustedGlob(disabled), CanaryTrust.For(disabled, snapshot).Glob);
            Assert.IsFalse(CanaryTrust.For(disabled, snapshot).IsRunStart);
            Assert.AreEqual(CanaryOutcome.NotHeld, viaGlob.Outcome, "the glob never trusted a strict name such as Assert");
            Assert.AreEqual(viaGlob.Outcome, viaTrust.Outcome);
            Assert.AreEqual(Normalized(viaGlob.Reason), Normalized(viaTrust.Reason));
            CollectionAssert.AreEqual(viaGlob.Notes.ToArray(), viaTrust.Notes.ToArray());
        }

        // Through the real loop: an add-only run on this suite journals a canary that holds.
        [TestMethod]
        public async Task Loop_AddOnlyRun_JournalsAHeldCanary()
        {
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(Path.Combine(_root, "runs"));
            var planned = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("add Twice", _workingDir, Ulid.New());
            var contract = planned with
            {
                SuccessCriteria = [.. planned.SuccessCriteria, new SuccessCriterion("never", "keeps the run going", new ExitCodeCheck("dotnet test", 1))],
                MaxSteps = 3,
            };
            var ant = new IdeAnt(
                new Mocks.FakeModelGateway(request => request.StepNumber > 1
                    ? throw new InvalidOperationException("host killed")
                    : new AQueen.Types.Gateway.ModelResponse(
                        Ulid.New(), "fake-model",
                        [new AQueen.Types.Gateway.ToolUseBlock("call-1", "create_file", JsonSerializer.SerializeToElement(new JsonObject
                        {
                            ["path"] = "src/Doubler.cs",
                            ["content"] = "namespace SampleProject;\n\npublic static class Doubler\n{\n    public static int Twice(int x) => Calculator.Add(x, x);\n}\n",
                        }))],
                        StopReason.ToolUse,
                        new AQueen.Types.Ledger.ModelUsage(0, 0, 0, 0, new AQueen.Types.Money("USD", "0.000000")),
                        1, 1, 1)),
                FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)),
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new AQueen.Types.Configurations.ApprovalOptions(),
                new NoOwnerAwaiter(),
                TimeSpan.FromMinutes(5));

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ant.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var canaries = (await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false))
                .Where(e => e.Kind.StartsWith("assertion-canary ", StringComparison.Ordinal))
                .Select(e => JsonSerializer.Deserialize<CanaryVerdict>(e.ResultJson, AQueen.Types.Serialization.AQueenJson.Options))
                .ToList();
            Assert.IsTrue(canaries.Count > 0, "the loop graded tests-pass through the canary");
            Assert.IsTrue(canaries.All(c => c.Outcome == CanaryOutcome.Held), string.Join("; ", canaries.Select(c => c.Reason)));
        }

        private (ExecutionContract Contract, TestEditSnapshot Snapshot) AddOnlyRun()
        {
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", _workingDir, Ulid.New());
            Assert.AreEqual("tests/**", TestEditRules.RootsOf(contract));
            Assert.IsNull(AssertionCanary.TrustedGlob(contract), "an add-only contract freezes no glob");
            return (contract, TestEditSnapshot.From(contract, IdeAnt.CaptureRunStartFiles(contract, _workingDir)));
        }

        private Task<CanaryVerdict> CanaryAsync(CanaryTrust trust)
            => AssertionCanary.RunAsync(ProcessLauncher.Shared, "dotnet test", _workingDir, trust, RunTimeout, CancellationToken.None);

        // The canary's per-run class names carry a fresh id.
        private static string Normalized(string reason)
            => reason is null ? null : System.Text.RegularExpressions.Regex.Replace(reason, "[0-9a-f]{32}", "<id>");

        private sealed class NoOwnerAwaiter : AQueen.App.BackgroundTasks.IRunInputAwaiter
        {
            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                => throw new AssertFailedException("the scripted model never asks the owner");

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }
    }
}
