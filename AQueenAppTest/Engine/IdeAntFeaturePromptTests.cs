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
            _contract = ScriptedRun.Contract(_workingDir, Ulid.New());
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

    [TestClass]
    public class AntPromptTemplateResolverTests
    {
        [TestMethod]
        [DataRow(TaskKind.FixBug, false, TaskKind.FixBug)]
        [DataRow(TaskKind.FixBug, true, TaskKind.FixBug)]
        [DataRow(TaskKind.AddFeature, false, TaskKind.FixBug)]
        [DataRow(TaskKind.AddFeature, true, TaskKind.AddFeature)]
        public void ForRun_UsesAddFeature_OnlyForAnAddFeatureRunWithTheFlagOn(TaskKind stored, bool enabled, TaskKind expected)
        {
            var resolver = ScriptedRun.Prompts(stored, enabled);

            var template = resolver.ForRun(Ulid.New());

            Assert.AreEqual(expected, template.Kind);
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
