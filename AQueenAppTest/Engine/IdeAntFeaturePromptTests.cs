using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.TestBase;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static AQueen.Tests.Engine.IdeAntPromptGoldenTests;

namespace AQueen.Tests.Engine
{
    // ADR-0025 D3: an "Add a feature" run (flag on) tells the agent to build what the goal asks,
    // prove each criterion with new tests and leave existing tests alone, and Gate-1 judges the
    // run against the goal and the visible criteria, so feature work is not "unrequested".
    [TestClass]
    public class IdeAntFeaturePromptTests
    {
        private string _workingDir;
        private string _runsRoot;
        private ExecutionContract _contract;
        private ScriptedRun.Gateway _gateway;
        private ScriptedRun.CapturingDelegate _escalation;

        [TestInitialize]
        public async Task Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-feature-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n").ConfigureAwait(false);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-feature-runs-{Guid.NewGuid():N}");
            _contract = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            _gateway = new ScriptedRun.Gateway();
            _escalation = new ScriptedRun.CapturingDelegate();
            var ant = ScriptedRun.Ant(_gateway, new RunStore(_runsRoot), _escalation, ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true));
            await ant.RunAsync(_contract, null, CancellationToken.None).ConfigureAwait(false);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public void SystemRules_AskForTheGoalItsCriteriaAndNewTests_NotFailingTests()
        {
            var rules = _gateway.Main(1).SystemPrompt[0].Text;

            StringAssert.Contains(rules, "Your goal: build what the contract goal asks for");
            StringAssert.Contains(rules, "satisfy each success criterion");
            StringAssert.Contains(rules, "Add new tests that prove each criterion");
            StringAssert.Contains(rules, "Do not edit or delete existing tests.");
            StringAssert.Contains(rules, "Keep the change small and within the goal");
            StringAssert.Contains(rules, "reply with a short summary");
            StringAssert.Contains(rules, "Use ask_owner ONLY");
            Assert.IsFalse(rules.Contains("failing test", StringComparison.Ordinal), rules);
        }

        [TestMethod]
        public void SystemPrompt_StillCarriesTheGoalAndVisibleCriteria_InTheContractPart()
        {
            var context = _gateway.Main(1).SystemPrompt[1].Text;

            StringAssert.Contains(context, "Contract goal: " + _contract.Goal);
            StringAssert.Contains(context, "discount-applies");
            Assert.IsFalse(context.Contains("hidden-guard", StringComparison.Ordinal));
        }

        [TestMethod]
        public void Nudges_PointAtTheGoal_NotAtMakingTestsPass()
        {
            var observation = ScriptedRun.Text(_gateway.Main(1).Messages[0]);
            var verification = ScriptedRun.Text(_gateway.Main(2).Messages[^1]);
            var ownerAnswer = ScriptedRun.Text(_gateway.Main(3).Messages[^1]);

            Assert.IsTrue(observation.StartsWith("Observation:\n", StringComparison.Ordinal), observation);
            StringAssert.EndsWith(observation, "\nDecide the next action to build what the goal asks for.");
            Assert.AreEqual(
                "Verification: test command exit code is 1. Continue, or stop with a short summary once every criterion is met and the tests pass.",
                verification);
            Assert.AreEqual("Owner answered: " + Answer + "\nContinue building what the goal asks for.", ownerAnswer);
        }

        [TestMethod]
        public void NoToolCallNudge_AsksForAToolCall_WithoutTalkingAboutAFix()
        {
            var nudge = ScriptedRun.Text(_gateway.Main(5).Messages[^1]);

            StringAssert.StartsWith(nudge, "Your previous reply contained no tool call.");
            Assert.IsFalse(nudge.Contains("fix", StringComparison.OrdinalIgnoreCase), nudge);
            Assert.AreNotEqual(GoldenNoToolCallNudge, nudge);
        }

        [TestMethod]
        public void Gate1_SeesTheGoalAndVisibleCriteria_AndTreatsGoalWorkAsRequested()
        {
            var role = _gateway.Gate1.SystemPrompt.Single().Text;

            StringAssert.Contains(role, "Goal: " + _contract.Goal);
            StringAssert.Contains(role, "- discount-applies: a valid code lowers the total by its percentage");
            StringAssert.Contains(role, "is requested work");
            StringAssert.Contains(role, "gate_verdict");
            Assert.IsFalse(role.Contains("hidden-guard", StringComparison.Ordinal), "holdout criterion id leaked to Gate-1");
            Assert.IsFalse(role.Contains("holdout guard text", StringComparison.Ordinal), "holdout criterion text leaked to Gate-1");
        }

        [TestMethod]
        public void EscalationPrompt_CarriesTheGoal_AndTheFeatureInstruction()
        {
            var prompt = _escalation.Prompt;

            StringAssert.Contains(prompt, "Goal: " + _contract.Goal + "\n\n");
            StringAssert.Contains(prompt, "Build what the goal asks for and satisfy each success criterion.");
            StringAssert.Contains(prompt, "Do not edit or delete existing tests.");
            StringAssert.Contains(prompt, _contract.Environment.TestCommand);
            Assert.IsFalse(prompt.Contains("failing test", StringComparison.Ordinal), prompt);
        }
    }

    // A feature run whose contract keeps tests frozen is never told to add tests it cannot add.
    [TestClass]
    public class IdeAntFeaturePromptFrozenTestsTests
    {
        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-frozen-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-frozen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task FrozenTestsContract_NeverGetsTheCreateTestsInstruction()
        {
            // Arrange
            var contract = ScriptedRun.Contract(_workingDir, Ulid.New());
            var gateway = new ScriptedRun.Gateway();
            var escalation = new ScriptedRun.CapturingDelegate();
            var ant = ScriptedRun.Ant(gateway, new RunStore(_runsRoot), escalation, ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true));

            // Act
            await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var rules = gateway.Main(1).SystemPrompt[0].Text;
            StringAssert.Contains(rules, "Your goal: build what the contract goal asks for");
            StringAssert.Contains(rules, "Do not add, edit or delete tests");
            foreach (var text in new[] { rules, escalation.Prompt, gateway.Gate1.SystemPrompt.Single().Text })
            {
                Assert.IsFalse(text.Contains("Add new tests", StringComparison.Ordinal), text);
                Assert.IsFalse(text.Contains("new test files", StringComparison.Ordinal), text);
                Assert.IsFalse(text.Contains("adds new tests", StringComparison.Ordinal), text);
            }
        }

        [TestMethod]
        public void TestAdditions_FollowTheContract()
        {
            var frozen = ScriptedRun.Contract(_workingDir, Ulid.New());
            var addOnly = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());

            Assert.IsFalse(ContractTestAdditions.Allowed(frozen));
            Assert.IsTrue(ContractTestAdditions.Allowed(addOnly));
        }
    }

    // ADR-0025 D2: the kind is sealed into the run's journal at step 0. A resume uses the sealed
    // kind, whatever the run index or the flag say now; a sealed feature run whose flag was turned
    // off stops instead of continuing under bug-fix rules.
    [TestClass]
    public class IdeAntTaskKindSealTests
    {
        private string _workingDir;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-seal-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            File.WriteAllText(Path.Combine(_workingDir, "src", "Calculator.cs"), "public static class Calculator { }\n");
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-seal-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task FirstPass_SealsTheKindAndTemplate_AtStepZero()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var contract = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            var ant = ScriptedRun.Ant(new ScriptedRun.Gateway(), runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true));

            // Act
            await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var seal = (await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false))
                .Single(e => e.Kind == IdeAnt.TaskKindSealKind);
            Assert.AreEqual(0, seal.StepNumber);
            StringAssert.Contains(seal.ResultJson, "\"add-feature\"");
            StringAssert.Contains(seal.ResultJson, AntPromptTemplateResolver.Template(TaskKind.AddFeature, testsCanBeAdded: true).Name);
        }

        [TestMethod]
        public async Task Resume_KeepsTheSealedKind_WhenTheRunIndexNowSaysFixBug()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var contract = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ScriptedRun.Ant(new ScriptedRun.Gateway(killOnStep: 2), runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true))
                    .RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);
            var resumed = new ScriptedRun.Gateway();

            // Act
            await ScriptedRun.Ant(resumed, runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.FixBug, featureTasksEnabled: true))
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(resumed.Main(2).SystemPrompt[0].Text, "Your goal: build what the contract goal asks for");
        }

        [TestMethod]
        public async Task Resume_OnASignedJournal_ReplaysTheSeal_WithoutAppendingItAgain()
        {
            // Arrange — the journal is signed and refuses a duplicate (kind, key) (AB#849).
            var runStore = SignedRunStores.Create(_runsRoot);
            var contract = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ScriptedRun.Ant(new ScriptedRun.Gateway(killOnStep: 2), runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true))
                    .RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);
            var resumed = new ScriptedRun.Gateway();

            // Act
            await ScriptedRun.Ant(resumed, runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true))
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            var seals = (await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false))
                .Where(e => e.Kind == IdeAnt.TaskKindSealKind)
                .ToList();
            Assert.AreEqual(1, seals.Count, "the resume replays the seal; it never appends a second one");
            Assert.AreEqual(0, seals[0].StepNumber);
            Assert.IsTrue(resumed.MainCalls > 0, "the resumed pass ran its remaining steps");
        }

        [TestMethod]
        public async Task UnsealedFeatureRun_WithTheFlagOff_StopsWithThePlainReason_AndSealsNothing()
        {
            // Arrange — started as "Add a feature" with the flag on; the host restarted with it off
            // before step 0.
            var runStore = new RunStore(_runsRoot);
            var contract = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            var gateway = new ScriptedRun.Gateway();

            // Act
            var thrown = await Assert.ThrowsExactlyAsync<AQueen.App.Engine.Exceptions.FeatureTasksTurnedOffException>(
                () => ScriptedRun.Ant(gateway, runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: false))
                    .RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(thrown.Message, "so it was stopped instead of continuing under bug-fix rules");
            Assert.AreEqual(0, gateway.MainCalls, "no step may run under bug-fix rules");
            Assert.IsFalse(
                (await runStore.ReadJournalAsync(contract.RunId, CancellationToken.None).ConfigureAwait(false)).Any(e => e.Kind == IdeAnt.TaskKindSealKind),
                "a refused run is not sealed");
        }

        [TestMethod]
        public async Task Resume_AfterTheFlagWasTurnedOff_StopsWithAPlainReason_AndCallsNoModel()
        {
            // Arrange
            var runStore = new RunStore(_runsRoot);
            var contract = ScriptedRun.AddOnlyTestsContract(_workingDir, Ulid.New());
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ScriptedRun.Ant(new ScriptedRun.Gateway(killOnStep: 2), runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: true))
                    .RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);
            var resumed = new ScriptedRun.Gateway();

            // Act
            var thrown = await Assert.ThrowsExactlyAsync<AQueen.App.Engine.Exceptions.FeatureTasksTurnedOffException>(
                () => ScriptedRun.Ant(resumed, runStore, new ScriptedRun.CapturingDelegate(), ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: false))
                    .RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(
                "This feature task was started with feature tasks on; they are now off, so it was stopped instead of continuing under bug-fix rules.",
                thrown.Message);
            Assert.AreEqual(0, resumed.MainCalls, "no step may run under bug-fix rules");
        }
    }

    [TestClass]
    public class AntPromptTemplateResolverTests
    {
        [TestMethod]
        [DataRow(TaskKind.FixBug, false, TaskKind.FixBug)]
        [DataRow(TaskKind.FixBug, true, TaskKind.FixBug)]
        [DataRow(TaskKind.AddFeature, true, TaskKind.AddFeature)]
        [DataRow(TaskKind.Refactor, true, TaskKind.Refactor)]
        public void KindFor_IsAddFeature_OnlyForAnAddFeatureRunWithTheFlagOn(TaskKind stored, bool enabled, TaskKind expected)
        {
            var resolver = ScriptedRun.Prompts(stored, enabled);

            var kind = resolver.KindFor(Ulid.New());

            Assert.AreEqual(expected, kind);
        }

        [TestMethod]
        public void KindFor_AnAddFeatureRunWithTheFlagOff_IsRefused_NotTurnedIntoAFix()
        {
            var resolver = ScriptedRun.Prompts(TaskKind.AddFeature, featureTasksEnabled: false);

            Assert.ThrowsExactly<AQueen.App.Engine.Exceptions.FeatureTasksTurnedOffException>(() => resolver.KindFor(Ulid.New()));
        }

        // AB#913: "Clean up code" fails closed with the flag off exactly as "Add a feature" does.
        [TestMethod]
        public void CleanUpRun_WithTheFlagOff_IsRefused_SealedOrNot()
        {
            var resolver = ScriptedRun.Prompts(TaskKind.Refactor, featureTasksEnabled: false);

            var unsealed = Assert.ThrowsExactly<AQueen.App.Engine.Exceptions.FeatureTasksTurnedOffException>(() => resolver.KindFor(Ulid.New()));
            var sealedRun = Assert.ThrowsExactly<AQueen.App.Engine.Exceptions.FeatureTasksTurnedOffException>(() => resolver.For(TaskKind.Refactor, testsCanBeAdded: false));

            Assert.AreEqual(new AQueen.App.Engine.Exceptions.FeatureTasksTurnedOffException().Message, unsealed.Message);
            Assert.AreEqual(unsealed.Message, sealedRun.Message);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void CleanUpRun_WithTheFlagOn_GetsTheCleanUpTemplate(bool testsCanBeAdded)
        {
            var template = ScriptedRun.Prompts(TaskKind.Refactor, featureTasksEnabled: true).For(TaskKind.Refactor, testsCanBeAdded);

            Assert.IsInstanceOfType<CleanUpPromptTemplate>(template);
            Assert.AreEqual(TaskKind.Refactor, template.Kind);
            Assert.AreEqual("clean-up-code", template.Name);
            StringAssert.Contains(template.SystemRules, "Do not add, edit or delete any test file or build configuration file");
            StringAssert.Contains(template.SystemRules, "Every existing test must still pass. At least one production file must actually change.");
            StringAssert.Contains(template.SystemRules, "without changing what it does");
        }

        [TestMethod]
        public void RunIndexSource_ReadsTheRegisteredKind_AndFixBugForAnUnknownRun()
        {
            var index = new InMemoryRunIndex(TimeProvider.System);
            var feature = index.Register("add a discount code", ".", kind: TaskKind.AddFeature);
            var source = new RunIndexTaskKindSource(index);

            Assert.AreEqual(TaskKind.AddFeature, source.KindFor(Ulid.Parse(feature.RunId)));
            Assert.AreEqual(TaskKind.FixBug, source.KindFor(Ulid.New()));
        }
    }
}
