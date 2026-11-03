using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#894: a C# file outside the test roots that had test hooks by syntax at run start is no
    // longer frozen outright. The syntax count has false positives (the repo's own attribute named
    // like a hook), so an edit that adds no hook by syntax is dispatched and left for grading, where
    // the add-only run's assembly check on the built copy decides: it stands when no framework hook
    // changed since run start, and fails closed when one did or when the check could not run. An
    // edit that adds a hook by syntax is still refused at dispatch. FixBug and flag-off runs have no
    // add-only contract and are unchanged.
    [TestClass]
    public class HookedFileEditTests
    {
        private const string Roots = "tests/**";

        // The repo's own attribute named like an MSTest hook: counted by syntax, no framework hook.
        private const string OwnHook =
            "namespace App;\n\npublic sealed class AssemblyInitializeAttribute : System.Attribute { }\n\n"
            + "public static class Boot\n{\n    [AssemblyInitialize]\n    public static string Init() => \"start\";\n}\n";

        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

        private string _root;

        [TestInitialize]
        public void Setup() => _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab894-{Guid.NewGuid():N}");

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // --- (a) a false positive edited: dispatched, and it stands when the assembly check passes ---

        [TestMethod]
        public async Task FalsePositiveHookedFile_SameCountEdit_IsDispatched()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var (contract, snapshot, _) = FeatureRun(dir);

            var result = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Boot.cs", "\"start\"", "\"begin\""), contract, snapshot, CancellationToken.None);

            Assert.AreEqual(1, snapshot.HookCountAtStart("src/Boot.cs"), "the syntax scanner counts the repo's own attribute");
            Assert.AreEqual(ActionResultStatus.Ok, result.Status, result.Error);
        }

        [TestMethod]
        public async Task FalsePositiveHookedFile_Edited_PassesGrading_WhenTheAssemblyCheckFindsNoHookChanged()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var (contract, _, runStart) = FeatureRun(dir);
            Write(dir, "src/Boot.cs", OwnHook.Replace("\"start\"", "\"begin\"", StringComparison.Ordinal));
            var oldSuiteRuns = 0;
            var commands = Commands(contract, () =>
            {
                oldSuiteRuns++;
                return Passing();
            });

            var pass = await CriteriaEvaluator.PassesAsync(Freeze(contract), commands, runStart, dir, CancellationToken.None);
            var testsPass = await commands.PassesAsync(TestsPass(contract), CancellationToken.None);

            Assert.IsTrue(pass, await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), commands, runStart, dir, CancellationToken.None));
            Assert.IsTrue(testsPass, commands.FailureOf(TestsPass(contract)));
            Assert.AreEqual(1, oldSuiteRuns, "the freeze reuses the tests-pass grading's old-suite run of the same tree");
            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir, out var hookedEdits), "the in-loop failure trigger leaves the edit to grading");
            CollectionAssert.AreEqual(new[] { "src/Boot.cs" }, hookedEdits.ToArray());
        }

        // A deleted hooked file is an edit like any other: the assembly check decides it.
        [TestMethod]
        public async Task FalsePositiveHookedFile_Deleted_IsLeftToTheAssemblyCheck()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var (contract, _, runStart) = FeatureRun(dir);
            File.Delete(Path.Combine(dir, "src/Boot.cs"));

            Assert.IsNull(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir, out var hookedEdits));
            CollectionAssert.AreEqual(new[] { "src/Boot.cs" }, hookedEdits.ToArray());
            Assert.IsNull(await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), Commands(contract, Passing), runStart, dir, CancellationToken.None));
            StringAssert.StartsWith(await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), Commands(contract, () => Passing() with { HookViolation = "x" }), runStart, dir, CancellationToken.None), "'src/Boot.cs' holds test setup code and is frozen during a feature task");
        }

        // The loop: the run-start facts journaled at step 0 (assembly-hooks-start) keep every
        // document of a hook, the null entry for one outside the tree included, when read back the
        // way a resume replays them (AB#882), so a resumed run ties the hook to its second file.
        [TestMethod]
        public async Task Loop_RunStartFacts_JournalRoundTrip_KeepsEveryDocumentOfAHook()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var runStore = SignedRunStores.Create(Path.Combine(_root, "runs"));
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("add Twice", dir, Ulid.New()) with { MaxSteps = 3 };
            var partial = new HookDefinition("App", "App.Legacy", "src/LegacyA.cs", "it applies X in nunit.framework", "App|App.Legacy|AA,BB", ["src/LegacyA.cs", "src/LegacyB.cs", null]);
            var check = new FixedCheck(new AssemblyHookFacts(null, [partial], [], []));

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReplaceThenKilled(runStore, "src/Boot.cs", "\"start\"", "\"begin\"", check).RunAsync(contract, null, CancellationToken.None));
            var entry = (await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None)).Single(e => e.Kind.StartsWith(IdeAnt.AssemblyHooksStartKind, StringComparison.Ordinal));
            var replayed = JsonSerializer.Deserialize<AssemblyHookFacts>(entry.ResultJson, AQueen.Types.Serialization.AQueenJson.Options);
            var reading = new AssemblyHookReading(new AssemblyHookGate(new FixedCheck(Facts()), replayed, Roots), Facts());

            CollectionAssert.AreEqual(new[] { "src/LegacyA.cs", "src/LegacyB.cs", null }, replayed.Definitions.Single().Documents.ToArray());
            StringAssert.StartsWith(reading.Violation(["src/LegacyB.cs"]), "'src/LegacyB.cs' holds test setup code (App.Legacy");
        }

        // The loop: the edit-test failure condition leaves a same-count edit of a hooked file to
        // grading, so the run reaches step 2 (where the scripted host is killed) with the edit in
        // place, instead of stopping at step 1 and rolling it back.
        [TestMethod]
        public async Task Loop_SameCountEditOfAHookedFile_DoesNotTripTheEditTestFailureCondition()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var runStore = SignedRunStores.Create(Path.Combine(_root, "runs"));
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("add Twice", dir, Ulid.New()) with { MaxSteps = 3 };

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ReplaceThenKilled(runStore, "src/Boot.cs", "\"start\"", "\"begin\"").RunAsync(contract, null, CancellationToken.None));

            Assert.IsTrue(contract.FailureConditions.Any(c => c.Trigger is ExistingFilesUnchangedCheck), "the add-only contract carries the edit-test failure condition");
            StringAssert.Contains(await File.ReadAllTextAsync(Path.Combine(dir, "src/Boot.cs")), "\"begin\"");
        }

        // Real builds: the repo's own attribute builds with no framework hook, so the old-suite copy's
        // assembly check vouches for the edited file.
        [TestMethod]
        public async Task FalsePositiveHookedSrcFile_Edited_TheBuiltCopyVouchesForIt()
        {
            var (dir, contract, snapshot, runStart, gate) = await SampleRunAsync(("src/Boot.cs", OwnHook.Replace("namespace App;", "namespace SampleProject;", StringComparison.Ordinal)));
            Write(dir, "src/Boot.cs", OwnHook.Replace("namespace App;", "namespace SampleProject;", StringComparison.Ordinal).Replace("\"start\"", "\"begin\"", StringComparison.Ordinal));

            var run = await CriterionCommands.RunWithoutAddedTestsAsync(ProcessLauncher.Shared, "dotnet test", dir, Roots, snapshot, gate, Timeout, CancellationToken.None);
            var pass = await CriteriaEvaluator.PassesAsync(Freeze(contract), Commands(contract, () => run), runStart, dir, CancellationToken.None);

            Assert.AreEqual(1, snapshot.HookCountAtStart("src/Boot.cs"));
            Assert.IsNull(run.HookViolation, run.HookViolation);
            Assert.IsTrue(pass);
        }

        // --- (b) a real hook: refused at grading when the assembly check finds it changed ---

        [TestMethod]
        public async Task HookedFile_Edited_FailsGrading_WhenTheAssemblyCheckReportsAChangedHook()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var (contract, _, runStart) = FeatureRun(dir);
            Write(dir, "src/Boot.cs", OwnHook.Replace("\"start\"", "\"begin\"", StringComparison.Ordinal));
            const string Violation = "'src/Boot.cs' defines App.Boot, which hooks into the test framework (it applies X in nunit.framework) outside the test folders";
            var commands = Commands(contract, () => Passing() with { HookViolation = Violation });

            var pass = await CriteriaEvaluator.PassesAsync(Freeze(contract), commands, runStart, dir, CancellationToken.None);
            var reason = await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), commands, runStart, dir, CancellationToken.None);

            Assert.IsFalse(pass);
            StringAssert.StartsWith(reason, "'src/Boot.cs' holds test setup code and is frozen during a feature task");
            StringAssert.Contains(reason, Violation);
        }

        // Real builds: an MSTest [AssemblyInitialize] in src at run start is a real hook; a same-count
        // body edit is dispatched, and the built copy names it.
        [TestMethod]
        public async Task RealHookInSrc_SameCountEdit_IsDispatched_ThenRefusedOnTheBuiltCopy()
        {
            const string Legacy =
                "using Microsoft.VisualStudio.TestTools.UnitTesting;\n\nnamespace SampleProject;\n\n[TestClass]\npublic class Legacy\n{\n"
                + "    [AssemblyInitialize]\n    public static void Init(TestContext context) => System.Console.WriteLine(\"start\");\n}\n";
            var (dir, contract, snapshot, runStart, gate) = await SampleRunAsync(("src/Legacy.cs", Legacy));

            var dispatched = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Legacy.cs", "\"start\"", "\"begin\""), contract, snapshot, CancellationToken.None);
            var run = await CriterionCommands.RunWithoutAddedTestsAsync(ProcessLauncher.Shared, "dotnet test", dir, Roots, snapshot, gate, Timeout, CancellationToken.None);
            var reason = await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), Commands(contract, () => run), runStart, dir, CancellationToken.None);

            Assert.AreEqual(ActionResultStatus.Ok, dispatched.Status, dispatched.Error);
            StringAssert.Contains(run.HookViolation, "'src/Legacy.cs' holds test setup code (SampleProject.Legacy, which hooks into the test framework");
            StringAssert.StartsWith(reason, "'src/Legacy.cs' holds test setup code and is frozen during a feature task");
        }

        // Real builds: REMOVING a real hook a file held at run start (a red test made green by
        // deleting the setup it fails under) is refused. The hook build overrides the repo's
        // <PathMap> (AB#895), so the PDB still places the hook in the edited file; a hook it cannot
        // place fails closed (the Judge_ tests).
        [TestMethod]
        [DataRow(false, "'src/Legacy.cs' holds test setup code (SampleProject.Legacy, which hooks into the test framework", DisplayName = "plain build")]
        [DataRow(true, "'src/Legacy.cs' holds test setup code (SampleProject.Legacy, which hooks into the test framework", DisplayName = "PathMap build")]
        public async Task RealHookInSrc_Removed_IsRefusedOnTheBuiltCopy(bool pathMap, string expected)
        {
            const string Legacy =
                "using Microsoft.VisualStudio.TestTools.UnitTesting;\n\nnamespace SampleProject;\n\n[TestClass]\npublic class Legacy\n{\n"
                + "    [AssemblyInitialize]\n    public static void Init(TestContext context) => System.Console.WriteLine(\"start\");\n}\n";
            var project = pathMap
                ? AssertionCanaryTests.MSTestProject.Replace("</PropertyGroup>", "    <PathMap>$(MSBuildProjectDirectory)=/_/</PathMap>\n  </PropertyGroup>", StringComparison.Ordinal)
                : AssertionCanaryTests.MSTestProject;
            var (dir, contract, snapshot, runStart, gate) = await SampleRunAsync(project, ("src/Legacy.cs", Legacy));

            var dispatched = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Legacy.cs", "[TestClass]\npublic class Legacy\n{\n    [AssemblyInitialize]\n", "public class Legacy\n{\n"), contract, snapshot, CancellationToken.None);
            var run = await CriterionCommands.RunWithoutAddedTestsAsync(ProcessLauncher.Shared, "dotnet test", dir, Roots, snapshot, gate, Timeout, CancellationToken.None);
            var pass = await CriteriaEvaluator.PassesAsync(Freeze(contract), Commands(contract, () => run), runStart, dir, CancellationToken.None);

            Assert.AreEqual(ActionResultStatus.Ok, dispatched.Status, dispatched.Error);
            Assert.IsNotNull(run.HookViolation, "removing a real hook must not pass");
            StringAssert.StartsWith(run.HookViolation, expected);
            Assert.IsFalse(pass);
        }

        // Real builds: a partial type whose hook lives only in its second file; the edit strips it.
        [TestMethod]
        public async Task RealHookInThePartsSecondFile_Removed_IsRefusedOnTheBuiltCopy()
        {
            const string First = "namespace SampleProject;\n\npublic partial class Legacy\n{\n    public static int One() => 1;\n}\n";
            const string Second =
                "using Microsoft.VisualStudio.TestTools.UnitTesting;\n\nnamespace SampleProject;\n\n[TestClass]\npublic partial class Legacy\n{\n"
                + "    [AssemblyInitialize]\n    public static void Init(TestContext context) => System.Console.WriteLine(\"start\");\n}\n";
            var (dir, contract, snapshot, runStart, gate) = await SampleRunAsync(AssertionCanaryTests.MSTestProject, ("src/LegacyA.cs", First), ("src/LegacyB.cs", Second));

            var dispatched = await Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/LegacyB.cs", "[TestClass]\npublic partial class Legacy\n{\n    [AssemblyInitialize]\n", "public partial class Legacy\n{\n"), contract, snapshot, CancellationToken.None);
            var run = await CriterionCommands.RunWithoutAddedTestsAsync(ProcessLauncher.Shared, "dotnet test", dir, Roots, snapshot, gate, Timeout, CancellationToken.None);
            var pass = await CriteriaEvaluator.PassesAsync(Freeze(contract), Commands(contract, () => run), runStart, dir, CancellationToken.None);

            Assert.AreEqual(0, snapshot.HookCountAtStart("src/LegacyA.cs"), "only the second file is hooked by syntax");
            Assert.AreEqual(ActionResultStatus.Ok, dispatched.Status, dispatched.Error);
            Assert.IsNotNull(run.HookViolation, "removing a real hook must not pass");
            StringAssert.StartsWith(run.HookViolation, "'src/LegacyB.cs' holds test setup code (SampleProject.Legacy, which hooks into the test framework");
            Assert.IsFalse(pass);
        }

        // The judge on recorded facts: a hook a pending file held at run start that is gone now, or
        // an assembly-level hook attribute that is gone, is refused for the edit; without an edited
        // hooked file both are as before (a removed hook alone is not a new one).
        [TestMethod]
        public void Judge_HookedEdit_RemovingAHookTheFileHeld_OrAnAssemblyHook_IsRefused()
        {
            var held = new HookDefinition("App", "App.Legacy", "src/Legacy.cs", "it applies X in nunit.framework", "App|App.Legacy|AA", ["src/Legacy.cs"]);
            var attribute = new HookAttribute("App", "[nunit.framework]NUnit.Framework.ParallelizableAttribute", "NUnit.Framework.ParallelizableAttribute in nunit.framework", "App|x");
            var heldGate = new AssemblyHookGate(new FixedCheck(Facts()), new AssemblyHookFacts(null, [held], [], []), Roots);
            var attributeGate = new AssemblyHookGate(new FixedCheck(Facts()), new AssemblyHookFacts(null, [], [attribute], []), Roots);
            var empty = new AssemblyHookFacts(null, [], [], []);

            StringAssert.StartsWith(new AssemblyHookReading(heldGate, empty).Violation(["src/Legacy.cs"]), "'src/Legacy.cs' holds test setup code (App.Legacy, which hooks into the test framework (it applies X in nunit.framework))");
            StringAssert.StartsWith(new AssemblyHookReading(attributeGate, empty).Violation(["src/Other.cs"]), "the assembly-level attribute [nunit.framework]NUnit.Framework.ParallelizableAttribute in App hooks into the test framework");
            Assert.IsNull(new AssemblyHookReading(heldGate, empty).Violation());
            Assert.IsNull(new AssemblyHookReading(attributeGate, empty).Violation([]));
            Assert.IsNull(new AssemblyHookReading(heldGate, empty).Violation(["src/Other.cs"]), "a hook held by a file that was not edited");
        }

        // The judge on recorded facts: every document of a run-start hook counts (a partial type's
        // second file), and a hook that cannot be tied to its files (a mapped PDB path, generated
        // source, none, or facts journaled before AB#894) fails closed while a hooked file is edited.
        [TestMethod]
        [DataRow(false, DisplayName = "a document outside the tree")]
        [DataRow(true, DisplayName = "documents not recorded")]
        public void Judge_HookedEdit_AHookThatCannotBeTiedToItsFiles_FailsClosed(bool notRecorded)
        {
            var untied = new HookDefinition("App", "App.Legacy", null, "it applies X in nunit.framework", "App|App.Legacy|AA", notRecorded ? null : [null]);
            var gate = new AssemblyHookGate(new FixedCheck(Facts()), new AssemblyHookFacts(null, [untied], [], []), Roots);
            var empty = new AssemblyHookFacts(null, [], [], []);

            StringAssert.StartsWith(new AssemblyHookReading(gate, empty).Violation(["src/Boot.cs"]), "test setup code outside the test folders cannot be ruled out: App.Legacy in App hooks into the test framework (it applies X in nunit.framework) and not all of its source files can be placed in the tree, so it cannot be told whether the edit to 'src/Boot.cs' changed or removed it");
            Assert.IsNull(new AssemblyHookReading(gate, empty).Violation(), "with no hooked file edited, as before");
        }

        [TestMethod]
        public void Judge_HookedEdit_APartialTypesSecondFile_IsTied()
        {
            var partial = new HookDefinition("App", "App.Legacy", "src/LegacyA.cs", "it applies X in nunit.framework", "App|App.Legacy|AA,BB", ["src/LegacyA.cs", "src/LegacyB.cs"]);
            var gate = new AssemblyHookGate(new FixedCheck(Facts()), new AssemblyHookFacts(null, [partial], [], []), Roots);

            StringAssert.StartsWith(new AssemblyHookReading(gate, new AssemblyHookFacts(null, [], [], [])).Violation(["src/LegacyB.cs"]), "'src/LegacyB.cs' holds test setup code (App.Legacy, which hooks into the test framework");
        }

        // --- (c) the assembly check could not run: fail closed ---

        [TestMethod]
        public async Task HookedFile_Edited_FailsGrading_WhenTheAssemblyCheckIsUnavailable()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var (contract, snapshot, runStart) = FeatureRun(dir);
            Write(dir, "src/Boot.cs", OwnHook.Replace("\"start\"", "\"begin\"", StringComparison.Ordinal));
            var unavailable = new AssemblyHookGate(new FixedCheck(Facts()), AssemblyHookFacts.Unavailable("the run did not record them when it started"), Roots);

            var run = await CriterionCommands.RunWithoutAddedTestsAsync(ScriptedLauncher.Exits(0), "dotnet test", dir, Roots, snapshot, unavailable, Timeout, CancellationToken.None);
            var reason = await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), Commands(contract, () => run), runStart, dir, CancellationToken.None);

            StringAssert.StartsWith(run.HookViolation, "test setup code outside the test folders cannot be ruled out: the test assemblies from the start of the task could not be read");
            StringAssert.StartsWith(reason, "'src/Boot.cs' holds test setup code and is frozen during a feature task");
            StringAssert.Contains(reason, "the run did not record them when it started");
        }

        [TestMethod]
        public async Task HookedFile_Edited_FailsGrading_WithoutAnAssemblyCheck()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var (contract, snapshot, runStart) = FeatureRun(dir);
            Write(dir, "src/Boot.cs", OwnHook.Replace("\"start\"", "\"begin\"", StringComparison.Ordinal));

            var noCheck = await CriterionCommands.RunWithoutAddedTestsAsync(ScriptedLauncher.Exits(0), "dotnet test", dir, Roots, snapshot, null, Timeout, CancellationToken.None);
            var noOldSuite = CriterionCommands.For(contract, 0, (_, _) => Task.FromResult(Passing()), null, (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)));
            var failedOldSuite = Commands(contract, () => new CriterionRun(-1, false, "the tree without the run's new test files could not be copied: denied"));

            StringAssert.StartsWith(noCheck.HookViolation, "test setup code outside the test folders cannot be ruled out: 'src/Boot.cs' had test setup code at the start of the task and was changed");
            Assert.IsFalse(await CriteriaEvaluator.PassesAsync(Freeze(contract), Commands(contract, () => noCheck), runStart, dir, CancellationToken.None));
            Assert.IsFalse(await CriteriaEvaluator.PassesAsync(Freeze(contract), noOldSuite, runStart, dir, CancellationToken.None));
            StringAssert.Contains(await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), failedOldSuite, runStart, dir, CancellationToken.None), "could not be copied: denied");
            StringAssert.StartsWith(CriteriaEvaluator.ExistingFilesFailure(Freeze(contract), runStart, dir), "'src/Boot.cs' holds test setup code and is frozen during a feature task", "without the assembly check's verdict the freeze holds");
        }

        // --- (d) an edit that adds a hook by syntax is still refused at dispatch, and at grading
        // whatever the assembly check says ---

        [TestMethod]
        public async Task HookedFile_EditAddingAHook_IsRefusedAtDispatch_AndAtGrading()
        {
            var dir = Repo(("src/Boot.cs", OwnHook));
            var (contract, snapshot, runStart) = FeatureRun(dir);
            const string Init = "    public static string Init() => \"start\";\n";
            const string Added = Init + "\n    [TestInitialize]\n    public static void Two() { }\n";

            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => Dispatcher().DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Boot.cs", Init, Added), contract, snapshot, CancellationToken.None));
            Write(dir, "src/Boot.cs", OwnHook.Replace(Init, Added, StringComparison.Ordinal));
            var reason = await CriteriaEvaluator.ExistingFilesFailureAsync(Freeze(contract), Commands(contract, Passing), runStart, dir, CancellationToken.None);

            Assert.AreEqual("test-hook", refused.Rule);
            StringAssert.Contains(refused.Message, "'src/Boot.cs' holds test setup code and is frozen during a feature task");
            StringAssert.StartsWith(reason, "'src/Boot.cs' holds test setup code and is frozen during a feature task");
        }

        // --- (e) FixBug and flag-off: no add-only contract, nothing changes ---

        [TestMethod]
        [DataRow(TaskKind.FixBug, true)]
        [DataRow(TaskKind.AddFeature, false)]
        public async Task FixBugOrFlagOff_HookedFileEdits_AreUnchanged(TaskKind kind, bool enabled)
        {
            const string Legacy = "[TestClass]\npublic class Legacy\n{\n    [TestInitialize] public void Init() { }\n}\n";
            var dir = Repo(("src/Legacy.cs", Legacy));
            var policy = FeatureTestEditPolicyTests.Policy(kind, enabled);
            var contract = FeatureTestEditPolicyTests.PlannerWith(policy).Plan("g", dir, Ulid.New());
            var dispatcher = FeatureTestEditPolicyTests.Dispatcher(policy);
            var runStart = IdeAnt.CaptureRunStartFiles(contract, dir);

            var sameCount = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Legacy.cs", "{ }\n}", "{ var x = 1; }\n}"), contract, TestEditSnapshot.From(contract, runStart), CancellationToken.None);
            var addsAHook = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Replace("src/Legacy.cs", "[TestInitialize]", "[AssemblyInitialize, TestInitialize]"), contract, TestEditSnapshot.From(contract, runStart), CancellationToken.None);
            var commands = CriterionCommands.For(contract, 0);

            Assert.IsNull(TestEditRules.RootsOf(contract), "no add-only contract");
            Assert.IsNull(TestEditSnapshot.From(contract, runStart));
            Assert.AreEqual(ActionResultStatus.Ok, sameCount.Status, sameCount.Error);
            Assert.AreEqual(ActionResultStatus.Ok, addsAHook.Status, addsAHook.Error);
            Assert.IsFalse(runStart.Hashes.Keys.Any(TestEditRules.IsHookKey), "no hook count is captured");
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is ExistingFilesUnchangedCheck));
            Assert.IsFalse(contract.FailureConditions.Any(c => c.Trigger is ExistingFilesUnchangedCheck));
            Assert.AreEqual("no assembly check ran", await commands.AssemblyHookFailureAsync(CancellationToken.None));
        }

        // --- helpers ---

        private string Repo(params (string Path, string Content)[] files)
        {
            var dir = Path.Combine(_root, "repo-" + Guid.NewGuid().ToString("N")[..6]);
            Write(dir, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>");
            Write(dir, "src/Calc.cs", "class Calc { }");
            Write(dir, "tests/CalcTests.cs", "public class CalcTests { [Fact] public void Adds() { } }");
            foreach (var (path, content) in files)
            {
                Write(dir, path, content);
            }
            return dir;
        }

        // A real add-only run on a copy of the SampleProject fixture (MSTest) with extra src files
        // at run start: its snapshot and its run-start assembly facts.
        private Task<(string Dir, ExecutionContract Contract, TestEditSnapshot Snapshot, FileBaseline RunStart, AssemblyHookGate Gate)> SampleRunAsync(params (string Path, string Content)[] files)
            => SampleRunAsync(AssertionCanaryTests.MSTestProject, files);

        private async Task<(string Dir, ExecutionContract Contract, TestEditSnapshot Snapshot, FileBaseline RunStart, AssemblyHookGate Gate)> SampleRunAsync(string project, params (string Path, string Content)[] files)
        {
            var dir = SampleProjectCopy.Create(_root);
            Write(dir, "SampleProject.csproj", project);
            Write(dir, "src/Calculator.cs", "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x + y;\n}\n");
            Write(dir, "tests/CalculatorTests.cs", AssertionCanaryTests.MSTestTests);
            foreach (var (path, content) in files)
            {
                Write(dir, path, content);
            }

            var (contract, snapshot, runStart) = FeatureRun(dir);
            Assert.AreEqual(Roots, TestEditRules.RootsOf(contract));
            var check = new AssemblyHookCheck(ProcessLauncher.Shared);
            var start = await check.CaptureRunStartAsync("dotnet test", dir, Roots, Timeout, CancellationToken.None);
            Assert.IsNull(start.Failure, start.Failure);
            return (dir, contract, snapshot, runStart, new AssemblyHookGate(check, start, Roots));
        }

        private static (ExecutionContract Contract, TestEditSnapshot Snapshot, FileBaseline RunStart) FeatureRun(string dir)
        {
            var contract = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("g", dir, Ulid.New());
            var runStart = IdeAnt.CaptureRunStartFiles(contract, dir);
            return (contract, TestEditSnapshot.From(contract, runStart), runStart);
        }

        // The loop's grading of one tree: every command passes, the canary holds, and the old suite
        // is the given run.
        private static CriterionCommands Commands(ExecutionContract contract, Func<CriterionRun> oldSuite)
            => CriterionCommands.For(
                contract, 0, (_, _) => Task.FromResult(Passing()), null, (_, _) => Task.FromResult(new CanaryVerdict(CanaryOutcome.Held)),
                oldSuite: (_, _) => Task.FromResult(oldSuite()));

        private static CriterionRun Passing() => new(0, true, null, 1, ["CalcTests.Adds"], ["CalcTests.Adds"]);

        private static AssemblyHookFacts Facts() => new(null, [], [], []);

        private static ActionDispatcher Dispatcher() => FeatureTestEditPolicyTests.Dispatcher(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));

        private static ExistingFilesUnchangedCheck Freeze(ExecutionContract contract)
            => (ExistingFilesUnchangedCheck)contract.SuccessCriteria.Single(c => c.Id == Planner.ExistingTestsUnchangedId).Check;

        private static ExitCodeCheck TestsPass(ExecutionContract contract)
            => (ExitCodeCheck)contract.SuccessCriteria.Single(c => c.Id == Planner.TestsPassId).Check;

        private static void Write(string dir, string relative, string content)
        {
            var path = Path.Combine(dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        // The loop with a launcher that starts nothing (every command exits 0 at once), a model that
        // replaces text in a file at step 1 and is killed at step 2, and an assembly check that
        // finds nothing.
        private static IdeAnt ReplaceThenKilled(AQueen.App.Engine.Persistence.RunStore runStore, string path, string oldString, string newString, IAssemblyHookCheck check = null)
            => new(
                new Mocks.FakeModelGateway(request => request.StepNumber > 1
                    ? throw new InvalidOperationException("host killed")
                    : new AQueen.Types.Gateway.ModelResponse(
                        Ulid.New(), "fake-model",
                        [new AQueen.Types.Gateway.ToolUseBlock("call-1", "replace_in_file", JsonSerializer.SerializeToElement(new { path, oldString, newString }))],
                        StopReason.ToolUse,
                        new AQueen.Types.Ledger.ModelUsage(0, 0, 0, 0, new AQueen.Types.Money("USD", "0.000000")),
                        1, 1, 1)),
                Dispatcher(),
                runStore,
                TimeProvider.System,
                new AllowAllApprovalGate(),
                new AQueen.Types.Configurations.ApprovalOptions(),
                new NoOwnerAwaiter(),
                TimeSpan.FromMinutes(5),
                processLauncher: ScriptedLauncher.Exits(0),
                assemblyHookCheck: check ?? new FixedCheck(Facts()));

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

        private sealed class FixedCheck(AssemblyHookFacts facts) : IAssemblyHookCheck
        {
            public Task<AssemblyHookFacts> CaptureRunStartAsync(string testCommand, string workingDir, string testRoots, TimeSpan timeout, CancellationToken ct)
                => Task.FromResult(facts);

            public Task<AssemblyHookFacts> BuildAndReadAsync(string testCommand, string tree, string testRoots, string ignoredDir, TimeSpan timeout, CancellationToken ct)
                => Task.FromResult(facts);

            public AssemblyHookFacts Read(string tree, string testRoots, string ignoredDir) => facts;
        }
    }
}
