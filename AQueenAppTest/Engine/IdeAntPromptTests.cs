using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // The system prompt the IdeAnt sends to the model gateway must surface the
    // contract's allowed-action bounds and forbidden-action rules, so the model
    // knows where it can act without having to discover the boundaries through
    // sandbox rejections. See IdeAnt.BuildContractContext.
    [TestClass]
    public class IdeAntPromptTests
    {
        [TestMethod]
        public void BuildContractContext_IncludesGoal_AllowedActionBounds_AndForbiddenActions()
        {
            var contract = ContractFactory.IdeContract(workingDir: ".");

            var text = IdeAnt.BuildContractContext(contract);

            // Goal renders verbatim.
            StringAssert.Contains(text, contract.Goal);

            // Every allowed action shows up by wire name.
            StringAssert.Contains(text, "list_files");
            StringAssert.Contains(text, "read_file");
            StringAssert.Contains(text, "edit_file");
            StringAssert.Contains(text, "run_tests");

            // Bounds are visible: the v1 IDE contract bounds edit_file to src/**
            // and run_tests to the configured test command.
            StringAssert.Contains(text, "src/**");
            StringAssert.Contains(text, "dotnet test");

            // Forbidden actions render with their human-readable rule string.
            StringAssert.Contains(text, "tests/**");
            StringAssert.Contains(text, "Forbidden:");
        }

        [TestMethod]
        public void BuildContractContext_RendersProducerVisibleCriteria_ButRedactsHoldout()
        {
            // AB#749 leakage guard: the producer prompt must show the non-holdout
            // criterion (id + description) as a target, and must PROVABLY exclude the
            // holdout criterion's id AND description. The Critic still evaluates the
            // full set (covered by CriticHoldoutTests).
            var baseContract = ContractFactory.IdeContract(workingDir: ".");
            var contract = baseContract with
            {
                SuccessCriteria =
                [
                    new AQueen.Types.Contracts.SuccessCriterion(
                        "visible-tests-pass", "dotnet test exits zero",
                        new AQueen.Types.Contracts.ExitCodeCheck("dotnet test", 0)),
                    new AQueen.Types.Contracts.SuccessCriterion(
                        "holdout-secret-guard", "hidden anti reward-hack invariant",
                        new AQueen.Types.Contracts.ExitCodeCheck("dotnet test --filter Hidden", 0),
                        Holdout: true),
                ],
            };

            var text = IdeAnt.BuildContractContext(contract);

            // The visible criterion is present, id and description.
            StringAssert.Contains(text, "visible-tests-pass");
            StringAssert.Contains(text, "dotnet test exits zero");

            // The holdout criterion is provably absent — neither its id nor its
            // description leaks into the producer's prompt.
            Assert.IsFalse(text.Contains("holdout-secret-guard", StringComparison.Ordinal),
                "holdout criterion id leaked into the producer prompt");
            Assert.IsFalse(text.Contains("hidden anti reward-hack invariant", StringComparison.Ordinal),
                "holdout criterion description leaked into the producer prompt");
            Assert.IsFalse(text.Contains("--filter Hidden", StringComparison.Ordinal),
                "holdout check command leaked into the producer prompt");
        }

        [TestMethod]
        public async Task RunAsync_FirstStep_SendsContractContextInSystemPrompt()
        {
            ModelRequest captured = null;
            var gateway = new FakeModelGateway(req =>
            {
                captured ??= req;
                // Stop immediately: returning a text-only response (no tool call) ends the loop.
                return new ModelResponse(
                    CallId: Ulid.New(),
                    ModelId: "fake-model",
                    Content: [new TextBlock("done")],
                    StopReason: StopReason.EndTurn,
                    Usage: new ModelUsage(
                        InputTokens: 0, OutputTokens: 0,
                        CacheReadTokens: 0, CacheCreationTokens: 0,
                        Cost: new Money("USD", "0.000000")),
                    Attempt: 1,
                    DurationMs: 1,
                    TotalDurationMs: 1);
            });

            // The IdeAnt invokes RunTests as its initial observation step. That's a
            // real subprocess (`dotnet test`) — point at the SampleProject fixture so
            // the observe phase has something to run, but the test isn't asserting
            // on the run outcome, only on what the prompt looked like.
            var fixtureDir = LocateFixture();
            var runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
            var runStore = new RunStore(runsRoot);
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new RunTestsHandler(),
            ]);
            var ant = new IdeAnt(gateway, dispatcher, runStore);
            var contract = ContractFactory.IdeContract(fixtureDir);

            try
            {
                await ant.RunAsync(contract, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                try { Directory.Delete(runsRoot, recursive: true); } catch (IOException) { }
            }

            Assert.IsNotNull(captured, "Gateway was not called — the loop never reached the LLM step.");
            Assert.AreEqual(2, captured.SystemPrompt.Count,
                "Expected exactly two system-prompt parts: GeneralRules + per-contract context.");

            var contextPart = captured.SystemPrompt[1].Text;
            StringAssert.Contains(contextPart, "Allowed tools and their bounds");
            StringAssert.Contains(contextPart, "path must match glob: " + Planner.ComputeEditableGlob(fixtureDir));
            StringAssert.Contains(contextPart, "tests/**");
            StringAssert.Contains(contextPart, contract.Goal);
        }

        private static string LocateFixture()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            if (dir is null)
            {
                throw new InvalidOperationException("Could not locate repo root from test base directory.");
            }
            return Path.Combine(dir.FullName, "tests", "Fixtures", "SampleProject");
        }
    }
}
