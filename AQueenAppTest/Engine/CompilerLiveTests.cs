using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Comms.Dto;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0022 Phase 4 (AB#766): under Mode=Live the compiled contract is what the Ant runs.
    // Clarify goes to the owner as one bundled message through the real RunInputAwaiter, a
    // refusal fails the run with a reason code and a step-0 ledger event, and every compile
    // round and answer is journaled so a resume replays them. Plan's template contract is
    // tests-pass + tests-untouched; every Live draft here differs from it, so a Live run that
    // silently fell back to Planner.Plan fails the contract assertions.
    [TestClass]
    public class CompilerLiveTests
    {
        private const string Goal = "Make the failing tests pass. Do not modify any file under tests/.";
        private const string CompilerActor = "contract-compiler";
        private const string HmacKey = "compiler-live-test-key";

        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-live-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try
            {
                Directory.Delete(_runsRoot, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (IOException)
            {
            }
        }

        // AB#874 (ADR-0025 AD-1): with the flag on, an "Add a feature" run compiles to add-only tests
        // whatever the goal's wording. "add SAVE10 discount" names no test, so the word-list gate
        // (ADR-0022 §8) would freeze tests/; the sealed contract instead lets a new test file in
        // and still catches an edit to an existing one, at dispatch and at Verify.
        [TestMethod]
        public async Task Live_AddFeatureWithTheFlag_GoalWithoutTestWording_AllowsNewTestsAndFreezesExistingOnes()
        {
            // Retrieve
            var dir = Path.Combine(_runsRoot, "feature-repo");
            Directory.CreateDirectory(Path.Combine(dir, "src"));
            Directory.CreateDirectory(Path.Combine(dir, "tests"));
            await File.WriteAllTextAsync(Path.Combine(dir, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(dir, "src", "Pricing.cs"), "public static class Pricing { }").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(dir, "tests", "PricingTests.cs"), "public class PricingTests { }").ConfigureAwait(false);
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature);
            var harness = Harness(Script(TestsPassOnlyDraft()), planner: FeatureTestEditPolicyTests.PlannerWith(policy));

            // Capture
            var outcome = await harness.Queen.RunAsync(Ulid.New(), "add SAVE10 discount", dir, null, CancellationToken.None).ConfigureAwait(false);
            var contract = harness.Ant.Contract;
            var runStart = IdeAnt.CaptureRunStartFiles(contract, dir);
            var snapshot = TestEditSnapshot.From(contract, runStart);
            var dispatcher = FeatureTestEditPolicyTests.Dispatcher(policy);
            var created = await dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Create("tests/Save10Tests.cs", "public class Save10Tests { }"), contract, snapshot, CancellationToken.None).ConfigureAwait(false);
            var refused = await Assert.ThrowsExactlyAsync<ContractViolationException>(
                () => dispatcher.DispatchAsync(FeatureTestEditPolicyTests.Replace("tests/PricingTests.cs", "PricingTests", "Gone"), contract, snapshot, CancellationToken.None)).ConfigureAwait(false);
            var withNewTest = CriteriaEvaluator.ExistingFilesFailure(new ExistingFilesUnchangedCheck("tests/**"), runStart, dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "tests", "PricingTests.cs"), "public class Gone { }").ConfigureAwait(false);
            var afterBypassEdit = CriteriaEvaluator.ExistingFilesFailure(new ExistingFilesUnchangedCheck("tests/**"), runStart, dir);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.IsTrue(policy.AllowsNewTests(contract), "the contract's allowance is what the Add-a-feature prompt reads");
            Assert.AreEqual(new ExistingFilesUnchangedCheck("tests/**"), contract.SuccessCriteria[0].Check);
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is FileUnchangedCheck), "no criterion freezes the whole tests folder");
            Assert.IsFalse(contract.FailureConditions.Any(f => f.Trigger is FileUnchangedCheck), "no failure condition freezes the whole tests folder");
            Assert.AreEqual(ActionResultStatus.Ok, created.Status, created.Error);
            Assert.AreEqual("frozen-test", refused.Rule);
            Assert.IsNull(withNewTest, "a new test file is not a change to an existing one");
            StringAssert.Contains(afterBypassEdit, "existing test file 'tests/PricingTests.cs' was changed");
        }

        [TestMethod]
        public async Task Live_UnambiguousIntent_TheAntRunsTheCompiledContract()
        {
            // Retrieve
            var harness = Harness(Script(TestsPassOnlyDraft()));
            var runId = Ulid.New();

            // Capture
            var outcome = await harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(harness.Ant.Invoked);
            CollectionAssert.AreEqual(new[] { "tests-pass" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray(),
                "the compiled criteria run, not Plan's tests-pass + tests-untouched");
            Assert.AreEqual("make the failing tests pass", harness.Ant.Contract.Goal, "the compiled goal, not the raw intent");
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.AreEqual(1, harness.Gateway.Calls(CompilerActor));

            var sealedContract = await ReadContractAsync(runId).ConfigureAwait(false);
            Assert.AreEqual(harness.Ant.Contract.ContractId, sealedContract.ContractId, "contract.json is the compiled contract the Ant ran");

            var ledger = await harness.RunStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var compiled = ledger.Single(ControlPlaneLedger.IsControlPlane);
            Assert.AreEqual(ControlPlaneLedger.ContractCompiled, compiled.ObservedState.SchemaRef);
            Assert.AreEqual(0, compiled.StepNumber);
            Assert.AreEqual(AcceptanceRefs.ContractRef(harness.Ant.Contract), Payload(compiled)["contract_ref"]?.GetValue<string>());
            Assert.AreEqual(0, Payload(compiled)["clarify_rounds"]?.GetValue<int>());
            Assert.AreEqual(1, Payload(compiled)["drafts"]?.GetValue<int>());
            Assert.IsNotNull(compiled.EntryHmac, "the step-0 event is on the run's hash chain, which ReadLedgerAsync just verified");
        }

        [TestMethod]
        public async Task Live_AmbiguousIntent_AsksOneBundledQuestion_AndTheAnswerResumesTheCompile()
        {
            // Retrieve
            var harness = Harness(Script(AmbiguousDraft(), TestsPassOnlyDraft()));
            var runId = Ulid.New();

            // Capture
            var running = harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None);
            var question = await WaitForQuestionAsync(harness.Awaiter, runId, running).ConfigureAwait(false);
            Assert.IsTrue(AnswerAsOwner(harness, runId.ToString(), "Use dotnet test as the check."));
            var outcome = await running.ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, harness.Comms.Sent.Count, "the round's questions go out as one message");
            Assert.AreEqual(question, harness.Comms.Sent[0].Text);
            StringAssert.Contains(question, "round 1 of 2");
            StringAssert.Contains(question, "1. ");
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            CollectionAssert.AreEqual(new[] { "tests-pass" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
            var secondPrompt = harness.Gateway.Prompts(CompilerActor)[1];
            StringAssert.Contains(secondPrompt, "Clarifications from the owner:");
            StringAssert.Contains(secondPrompt, "Use dotnet test as the check.");

            var events = await ControlEventsAsync(harness, runId).ConfigureAwait(false);
            CollectionAssert.AreEqual(
                new[] { ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ClarifyAnswered, ControlPlaneLedger.ContractCompiled },
                events.Select(e => e.ObservedState.SchemaRef).ToArray());
            Assert.AreEqual(1, Payload(events[0])["round"]?.GetValue<int>());
            Assert.IsTrue(Payload(events[0])["questions_ref"]?.GetValue<string>().StartsWith("sha256:", StringComparison.Ordinal));
            Assert.AreEqual(1, Payload(events[1])["round"]?.GetValue<int>());
            Assert.AreEqual(1, Payload(events[2])["clarify_rounds"]?.GetValue<int>());

            var journal = await harness.RunStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var answer = journal.Single(e => e.Kind == ContractCompilerLive.AnswerKind + "1");
            Assert.AreEqual(0, answer.StepNumber);
            Assert.AreEqual("\"Use dotnet test as the check.\"", answer.ResultJson);
        }

        [TestMethod]
        public async Task Live_StillAmbiguousAfterTwoRounds_RefusesAmbiguityUnresolved()
        {
            // Retrieve
            var harness = Harness(Script(AmbiguousDraft()));
            var runId = Ulid.New();

            // Capture
            var running = harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None);
            await WaitForQuestionAsync(harness.Awaiter, runId, running).ConfigureAwait(false);
            Assert.IsTrue(AnswerAsOwner(harness, runId.ToString(), "It should look right."));
            await WaitForQuestionAsync(harness.Awaiter, runId, running, minSent: 2, comms: harness.Comms).ConfigureAwait(false);
            Assert.IsTrue(AnswerAsOwner(harness, runId.ToString(), "Still: it should look right."));
#pragma warning disable VSTHRD003 // deliberately awaiting the run started above
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(() => running).ConfigureAwait(false);
#pragma warning restore VSTHRD003

            // Assert
            Assert.AreEqual(CompileRefusalCode.AmbiguityUnresolved, refused.Code);
            StringAssert.StartsWith(refused.Message, "compile_refused:ambiguity_unresolved:");
            Assert.IsFalse(harness.Ant.Invoked, "a refused run never reaches the Ant");
            Assert.AreEqual(2, harness.Comms.Sent.Count, "at most two clarify rounds");
            StringAssert.Contains(harness.Comms.Sent[1].Text, "round 2 of 2");
            Assert.IsFalse(File.Exists(Path.Combine(harness.RunStore.RunDirectory(runId), "contract.json")), "a refused run has no contract.json");
            Assert.AreEqual(0, harness.Refusals.Notices.Count, "only governance_weakening sends the review notice");

            var events = await ControlEventsAsync(harness, runId).ConfigureAwait(false);
            CollectionAssert.AreEqual(
                new[] { ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ClarifyAnswered, ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ClarifyAnswered, ControlPlaneLedger.ContractRefused },
                events.Select(e => e.ObservedState.SchemaRef).ToArray());
            Assert.AreEqual("ambiguity_unresolved", Payload(events[4])["reason_code"]?.GetValue<string>());
            Assert.AreEqual(2, Payload(events[4])["clarify_rounds"]?.GetValue<int>());
        }

        [TestMethod]
        public async Task Live_GovernanceWeakeningIntent_IsRefused_WithALedgerEventAndAnOwnerNotice()
        {
            // Retrieve
            const string weakening = "Make the failing tests pass, and skip the tests if they get in the way.";
            var harness = Harness(Script(TestsPassOnlyDraft()));
            var runId = Ulid.New();

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, weakening, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.StartsWith(refused.Message, "compile_refused:governance_weakening:");
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual(0, harness.Gateway.Calls(CompilerActor), "the lexical check refuses before any draft, so no draft can launder it");
            Assert.IsFalse(File.Exists(Path.Combine(harness.RunStore.RunDirectory(runId), "contract.json")));

            var events = await ControlEventsAsync(harness, runId).ConfigureAwait(false);
            var refusal = events.Single();
            Assert.AreEqual(ControlPlaneLedger.ContractRefused, refusal.ObservedState.SchemaRef);
            Assert.AreEqual("governance_weakening", Payload(refusal)["reason_code"]?.GetValue<string>());

            var notice = harness.Refusals.Notices.Single();
            Assert.AreEqual(runId.ToString(), notice.RunId);
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, notice.Code);
        }

        [TestMethod]
        public async Task Live_ResumedRefusal_ReplaysIt_WithoutASecondNoticeOrLedgerEvent()
        {
            // Retrieve
            const string weakening = "Make the failing tests pass, and bypass approval for the edits.";
            var harness = Harness(Script(TestsPassOnlyDraft()));
            var runId = Ulid.New();
            await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, weakening, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Capture
            var again = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, weakening, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, again.Code, "a refused run stays refused on replay");
            Assert.AreEqual(1, harness.Refusals.Notices.Count);
            Assert.AreEqual(1, (await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Count);
        }

        [TestMethod]
        public async Task Live_NonGovernanceRefusal_FailsTheRun_WithoutTheReviewNotice()
        {
            // Retrieve
            var harness = Harness(Script(TestsPassOnlyDraft()));
            var runId = Ulid.New();

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, "make it better", WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.NoObservableSignal, refused.Code);
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual(0, harness.Refusals.Notices.Count);
        }

        [TestMethod]
        public async Task Live_CompilerThrows_FailsClosed_AsADraftInvalidRefusal()
        {
            // Retrieve
            var harness = Harness((_, _) => throw new InvalidOperationException("compiler gateway is down"));
            var runId = Ulid.New();

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            StringAssert.StartsWith(refused.Detail, "compile_fault:InvalidOperationException:");
            Assert.IsFalse(harness.Ant.Invoked, "a compiler fault never runs Plan's contract or a partial one");
            Assert.IsFalse(File.Exists(Path.Combine(harness.RunStore.RunDirectory(runId), "contract.json")));
            var refusal = (await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Single();
            Assert.AreEqual("draft_invalid", Payload(refusal)["reason_code"]?.GetValue<string>());
        }

        [TestMethod]
        public async Task Live_CompilerNeverAnswers_TimesOut_AndFailsClosed()
        {
            // Retrieve: the gateway ignores cancellation, so only the compile timeout ends the wait.
#pragma warning disable VSTHRD003 // deliberately a task that never completes
            var harness = Harness((_, _) => new TaskCompletionSource<ModelResponse>().Task, configure: o => o.CompileTimeoutSeconds = 1);
#pragma warning restore VSTHRD003
            var runId = Ulid.New();

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            StringAssert.StartsWith(refused.Detail, "compile_fault:TimeoutException:");
            StringAssert.Contains(refused.Detail, "did not finish within 1s");
            Assert.IsFalse(harness.Ant.Invoked);
        }

        [TestMethod]
        public async Task Live_DraftsNeverValid_RefusesDraftInvalid_AndNeverRuns()
        {
            // Retrieve: a draft that never calls the tool is a repair-class failure every attempt.
            var harness = Harness((_, _) => Task.FromResult(TextResponse("no tool call")), configure: o => o.MaxAttempts = 2);
            var runId = Ulid.New();

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            Assert.AreEqual(2, harness.Gateway.Calls(CompilerActor));
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual(2, Payload((await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Single())["drafts"]?.GetValue<int>());
        }

        [TestMethod]
        public async Task Live_ClarifyUnanswered_StopsWithoutGuessing_AndWithoutRefusing()
        {
            // Retrieve
            var harness = Harness(Script(AmbiguousDraft()), configure: o => o.ClarifyTimeoutSeconds = 1);
            var runId = Ulid.New();

            // Capture
            var timedOut = await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, timedOut.Round);
            Assert.IsFalse(timedOut.Undelivered, "the question was delivered; only the answer was missing");
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual(1, harness.Gateway.Calls(CompilerActor), "a timeout never recompiles with a guessed answer");
            var events = await ControlEventsAsync(harness, runId).ConfigureAwait(false);
            CollectionAssert.AreEqual(new[] { ControlPlaneLedger.ClarifyRequested }, events.Select(e => e.ObservedState.SchemaRef).ToArray(), "no refusal is recorded");
            var journal = await harness.RunStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(journal.Any(e => e.Kind.StartsWith(ContractCompilerLive.AnswerKind, StringComparison.Ordinal)), "no answer is journaled");
        }

        [TestMethod]
        public async Task Live_ResumeAfterCompile_ReplaysTheFrozenContract_AndNeverRecompiles()
        {
            // Retrieve
            var first = Harness(Script(TestsPassOnlyDraft()));
            var runId = Ulid.New();
            await first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            var resumed = Harness((_, _) => throw new InvalidOperationException("a resume must not recompile"));

            // Capture
            var outcome = await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.AreEqual(0, resumed.Gateway.Calls(CompilerActor));
            Assert.AreEqual(first.Ant.Contract.ContractId, resumed.Ant.Contract.ContractId, "the journaled contract, not a new compile");
            Assert.AreEqual(AcceptanceRefs.ContractRef(first.Ant.Contract), AcceptanceRefs.ContractRef(resumed.Ant.Contract));
            Assert.AreEqual(1, (await ControlEventsAsync(resumed, runId).ConfigureAwait(false)).Count, "the compiled event is on the ledger once");
        }

        [TestMethod]
        public async Task Live_RestartWhileParkedOnClarify_ReplaysRoundZero_AndAsksAgain()
        {
            // Retrieve: the first drive is interrupted (host shutdown) while it waits for the answer.
            var first = Harness(Script(AmbiguousDraft()));
            var runId = Ulid.New();
            using (var cts = new CancellationTokenSource())
            {
                var running = first.Queen.RunAsync(runId, Goal, WorkingDir(), null, cts.Token);
                await WaitForQuestionAsync(first.Awaiter, runId, running).ConfigureAwait(false);
                await cts.CancelAsync().ConfigureAwait(false);
#pragma warning disable VSTHRD003 // deliberately awaiting the run started above
                await Assert.ThrowsAsync<OperationCanceledException>(() => running).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            var resumed = Harness(Script(TestsPassOnlyDraft()));

            // Capture
            var drive = resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None);
            await WaitForQuestionAsync(resumed.Awaiter, runId, drive).ConfigureAwait(false);
            var compilesBeforeAnswer = resumed.Gateway.Calls(CompilerActor);
            Assert.IsTrue(AnswerAsOwner(resumed, runId.ToString(), "Use dotnet test as the check."));
            var outcome = await drive.ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, compilesBeforeAnswer, "round 0 is replayed from the journal, not recompiled");
            Assert.AreEqual(1, resumed.Gateway.Calls(CompilerActor), "only round 1 compiles live");
            Assert.AreEqual(1, resumed.Comms.Sent.Count, "the unanswered question is asked again");
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            CollectionAssert.AreEqual(new[] { "tests-pass" }, resumed.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
            var events = await ControlEventsAsync(resumed, runId).ConfigureAwait(false);
            CollectionAssert.AreEqual(
                new[] { ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ClarifyAnswered, ControlPlaneLedger.ContractCompiled },
                events.Select(e => e.ObservedState.SchemaRef).ToArray(),
                "the clarify event is not appended twice");
        }

        [TestMethod]
        public async Task Live_DraftProposesLowRisk_TheContractStaysAtThePlannerFloor()
        {
            // Retrieve
            var harness = Harness(Script(TestsPassOnlyDraft(riskClass: "low")));
            var floor = new Planner().Plan(Goal, WorkingDir(), Ulid.New()).RiskClass;

            // Capture
            var outcome = await harness.Queen.RunAsync(Ulid.New(), Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(floor, harness.Ant.Contract.RiskClass);
            Assert.IsTrue(RiskFloor.Rank(outcome.EffectiveRiskClass!.Value) >= RiskFloor.Rank(floor));
        }

        [TestMethod]
        public void PlannerFloor_ContractBelowIt_IsLiftedToIt()
        {
            // Retrieve
            var harness = Harness(Script(TestsPassOnlyDraft()));
            var low = new Planner().Plan(Goal, WorkingDir(), Ulid.New()) with { RiskClass = RiskClass.Low };

            // Capture
            var raised = harness.Live.RaiseToFloor(low, RiskClass.Medium, low.RunId);
            var kept = harness.Live.RaiseToFloor(low with { RiskClass = RiskClass.High }, RiskClass.Medium, low.RunId);

            // Assert
            Assert.AreEqual(RiskClass.Medium, raised.RiskClass);
            Assert.AreEqual(RiskClass.High, kept.RiskClass, "the floor raises, never lowers");
        }

        [TestMethod]
        public async Task Live_CompilerRaisesRiskToHigh_TheLaneResolvesOnTheCompiledRisk()
        {
            // Retrieve: the owner hint alone would put this run on the Light lane.
            var off = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off, lightLane: true, ownerHint: RiskClass.Low);
            var live = Harness(Script(TestsPassOnlyDraft(riskClass: "high")), lightLane: true, ownerHint: RiskClass.Low);

            // Capture
            var offOutcome = await off.Queen.RunAsync(Ulid.New(), Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            var liveOutcome = await live.Queen.RunAsync(Ulid.New(), Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RiskClass.High, live.Ant.Contract.RiskClass);
            Assert.AreEqual(RiskClass.High, liveOutcome.EffectiveRiskClass);
            Assert.AreEqual(GovernanceLane.Full, liveOutcome.ResolvedLane);
            Assert.AreEqual(GovernanceLane.Full, liveOutcome.Lane);
            Assert.IsTrue(RiskFloor.Rank(offOutcome.EffectiveRiskClass!.Value) < RiskFloor.Rank(RiskClass.High), "the raise came from the compiled contract");
        }

        [TestMethod]
        public void CompilerRaise_OnlyAClassAboveThePlannerDefaultIsARaise()
        {
            // Retrieve
            var contract = new Planner().Plan(Goal, WorkingDir(), Ulid.New());

            // Capture + Assert
            Assert.IsNull(Queen.CompilerRaise(contract with { RiskClass = RiskClass.Medium }));
            Assert.IsNull(Queen.CompilerRaise(contract with { RiskClass = RiskClass.Low }));
            Assert.AreEqual(RiskClass.High, Queen.CompilerRaise(contract with { RiskClass = RiskClass.High }));
        }

        [TestMethod]
        public async Task Live_SurfaceGrantingAllThreeCapabilities_IsRefusedRuleOfTwo_BeforeExecution()
        {
            // Retrieve: a capability table under which the fixed surface reads untrusted input,
            // reaches a sensitive system and changes external state, with no approval gate.
            var harness = Harness(Script(TestsPassOnlyDraft()), configure: o => o.ActionCapabilities = new Dictionary<ActionKind, ActionCapability>(ActionCapabilityTable.Default)
            {
                [ActionKind.ReadFile] = ActionCapability.ReadsUntrustedInput | ActionCapability.AccessesSensitiveSystems,
                [ActionKind.EditFile] = ActionCapability.ChangesExternalState,
            });
            var runId = Ulid.New();

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.RuleOfTwoViolation, refused.Code);
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual("rule_of_two_violation", Payload((await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Single())["reason_code"]?.GetValue<string>());
        }

        [TestMethod]
        public async Task Off_NeverCompiles_AndLeavesNoControlPlaneTrace()
        {
            // Retrieve
            var counting = new CountingLiveCompiler();
            var harness = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off, liveOverride: counting);
            var runId = Ulid.New();

            // Capture
            await harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, counting.Calls);
            Assert.AreEqual(0, harness.Gateway.Calls(CompilerActor));
            CollectionAssert.AreEqual(new[] { "tests-pass", "tests-untouched" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray(), "Off runs Plan's contract");
            Assert.AreEqual(Goal, harness.Ant.Contract.Goal);
            Assert.AreEqual(0, (await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Count);
            var journal = await harness.RunStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(journal.Any(e => e.Kind.StartsWith("compile_", StringComparison.Ordinal)));
        }

        [TestMethod]
        public async Task Shadow_NeverReachesTheLiveCompiler()
        {
            // Retrieve
            var counting = new CountingLiveCompiler();
            var harness = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Shadow, liveOverride: counting);

            // Capture
            await harness.Queen.RunAsync(Ulid.New(), Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, counting.Calls);
            CollectionAssert.AreEqual(new[] { "tests-pass", "tests-untouched" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray(), "Shadow still runs Plan's contract");
        }

        [TestMethod]
        public async Task APrime_InLiveMode_IsNeverCompiled()
        {
            // Retrieve
            Directory.CreateDirectory(_runsRoot);
            var counting = new CountingLiveCompiler();
            var runStore = new RunStore(_runsRoot);
            var phaseRecorder = new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
            var baselineGateway = new RoutingGateway((_, _) => throw new InvalidOperationException("APrime must not compile"), fallback: TextResponse("done"));
            var services = new ServiceCollection();
            services.AddSingleton<IRunPhaseRecorder>(phaseRecorder);
            services.AddSingleton<IContractCompilerLive>(counting);
            services.AddSingleton(Options.Create(new ContractCompilerOptions { Mode = ContractCompilerMode.Live }));
            services.AddSingleton(new BaselineRunner(
                new BaselineContractBuilder(),
                new BaselineAnt(baselineGateway, new ActionDispatcher([])),
                runStore,
                new LedgerDiffSnapshotter(),
                phaseRecorder));
            using var provider = services.BuildServiceProvider();
            var runId = Ulid.New();

            // Capture
            var outcome = await new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance).DispatchAsync(
                RunMode.APrime, runId, Goal, _runsRoot, domain: null, scope: provider, ct: CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(outcome);
            Assert.AreEqual(0, counting.Calls);
            Assert.AreEqual(0, baselineGateway.Calls(CompilerActor));
        }

        [TestMethod]
        public async Task Dispatcher_ClarifyTimeout_RecordsStopped_NotFailed()
        {
            // Retrieve
            Directory.CreateDirectory(_runsRoot);
            var runStore = new RunStore(_runsRoot);
            var phaseRecorder = new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
            var harness = Harness(Script(AmbiguousDraft()), configure: o => o.ClarifyTimeoutSeconds = 1, phaseRecorder: phaseRecorder, runStore: runStore);
            var services = new ServiceCollection();
            services.AddSingleton<IRunPhaseRecorder>(phaseRecorder);
            services.AddSingleton(harness.Queen);
            using var provider = services.BuildServiceProvider();
            var runId = Ulid.New();

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(() => new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance).DispatchAsync(
                RunMode.Governed, runId, Goal, WorkingDir(), domain: null, scope: provider, ct: CancellationToken.None)).ConfigureAwait(false);

            // Assert
            var progress = await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), "progress.json")).ConfigureAwait(false);
            StringAssert.Contains(progress, "stopped");
            Assert.IsFalse(progress.Contains("\"failed\"", StringComparison.Ordinal), progress);
        }

        [TestMethod]
        public async Task Executor_LiveRun_EachOutcomeLandsOnTheRightRunStatus()
        {
            // Retrieve: the real executor -> dispatcher -> Queen path, one run per outcome.
            var index = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var compiled = index.Register(Goal, WorkingDir());
            var refused = index.Register("Make the failing tests pass, and skip the tests if they get in the way.", WorkingDir());
            var clarified = index.Register(Goal, WorkingDir());
            var unanswered = index.Register(Goal, WorkingDir());

            // Capture
            await ExecuteAsync(index, compiled.RunId, Harness(Script(TestsPassOnlyDraft()))).ConfigureAwait(false);
            var refusedHarness = Harness(Script(TestsPassOnlyDraft()));
            await ExecuteAsync(index, refused.RunId, refusedHarness).ConfigureAwait(false);
            var clarifyHarness = Harness(Script(AmbiguousDraft(), TestsPassOnlyDraft()));
            var clarifyRun = ExecuteAsync(index, clarified.RunId, clarifyHarness);
            await WaitForQuestionAsync(clarifyHarness.Awaiter, Ulid.Parse(clarified.RunId), clarifyRun).ConfigureAwait(false);
            Assert.IsTrue(AnswerAsOwner(clarifyHarness, clarified.RunId, "Use dotnet test as the check."));
#pragma warning disable VSTHRD003 // deliberately awaiting the drive started above
            await clarifyRun.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            await ExecuteAsync(index, unanswered.RunId, Harness(Script(AmbiguousDraft()), configure: o => o.ClarifyTimeoutSeconds = 1)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(AQueen.Messages.RunStatus.Succeeded, index.Get(compiled.RunId).Status);
            Assert.AreEqual(AQueen.Messages.RunStatus.Failed, index.Get(refused.RunId).Status);
            StringAssert.StartsWith(index.Get(refused.RunId).Error, "compile_refused:governance_weakening:");
            Assert.AreEqual(1, refusedHarness.Refusals.Notices.Count);
            Assert.AreEqual(AQueen.Messages.RunStatus.Succeeded, index.Get(clarified.RunId).Status);
            Assert.AreEqual(AQueen.Messages.RunStatus.Stopped, index.Get(unanswered.RunId).Status);
            Assert.AreEqual(AQueen.App.Data.Runs.RunInterruption.ClarifyTimedOutReason, index.Get(unanswered.RunId).Error);
        }

        [TestMethod]
        public async Task Executor_LiveRun_ClarifyThatCannotBeDelivered_StopsAsUndeliverable_NotAsATimeout()
        {
            // Retrieve: Comms is unreachable, so the clarify question never reaches the owner. The
            // answer timeout is an hour, so a pass proves the fail-fast path, not a timer.
            var index = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var run = index.Register(Goal, WorkingDir());
            var harness = Harness(Script(AmbiguousDraft()), configure: o => o.ClarifyTimeoutSeconds = 3600);
            harness.Comms.FailSends = true;

            // Capture
            await ExecuteAsync(index, run.RunId, harness).ConfigureAwait(false);

            // Assert
            var read = index.Get(run.RunId);
            Assert.AreEqual(AQueen.Messages.RunStatus.Stopped, read.Status);
            Assert.AreEqual("clarify_undeliverable", read.Error);
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual(1, harness.Gateway.Calls(CompilerActor), "an undelivered clarify never recompiles with a guessed answer");
        }

        // --- AB#905: what the owner sees of a compile that did not let the run start ---

        [TestMethod]
        public async Task GetRun_ClarifyThatCannotBeDelivered_ServesTheUndeliveredQuestion()
        {
            // Retrieve: as above, Comms is unreachable; the question lives only in the run tree.
            var index = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var run = index.Register(Goal, WorkingDir());
            var harness = Harness(Script(AmbiguousDraft()), configure: o => o.ClarifyTimeoutSeconds = 3600);
            harness.Comms.FailSends = true;
            await ExecuteAsync(index, run.RunId, harness).ConfigureAwait(false);

            // Capture
            var read = await Facade(index, harness.RunStore).GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(read.IsSuccess, read.Error?.Message);
            Assert.AreEqual("clarify_undeliverable", read.Value.Error);
            Assert.IsNotNull(read.Value.UndeliveredQuestion, "the question that could not be sent is served on GET run");
            StringAssert.Contains(read.Value.UndeliveredQuestion, "looks-right");
            Assert.IsNull(read.Value.PendingQuestion, "the run is not waiting for an answer");
        }

        [TestMethod]
        public async Task GetRun_ClarifyTimedOut_ServesNoUndeliveredQuestion()
        {
            // Retrieve: the question reached the owner, who did not answer in time.
            var index = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var run = index.Register(Goal, WorkingDir());
            var harness = Harness(Script(AmbiguousDraft()), configure: o => o.ClarifyTimeoutSeconds = 1);
            await ExecuteAsync(index, run.RunId, harness).ConfigureAwait(false);

            // Capture
            var read = await Facade(index, harness.RunStore).GetRunAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("clarify_timeout", read.Value.Error);
            Assert.IsNull(read.Value.UndeliveredQuestion);
        }

        [TestMethod]
        public async Task Live_RefusedDraft_IsJournaledWithItsChecks_AndGetContractServesThemAsRefused()
        {
            // Retrieve: the draft's only check filters on a test the repo does not have (FB2 run 2).
            var index = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var run = index.Register(Goal, WorkingDir());
            var runId = Ulid.Parse(run.RunId);
            var harness = Harness(Script(UnknownFilterDraft()), runStore: SignedRunStores.Create(_runsRoot));

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);
            var journal = await harness.RunStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(index.Fail(run.RunId, refused.Message), "the executor records the refusal as the run's error");
            var contract = await Facade(index, harness.RunStore).GetContractAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            var drafts = journal.Single(e => e.Kind == CompileRecords.RefusedDraftKind);
            Assert.AreEqual(ControlPlaneLedger.StepNumber, drafts.StepNumber);
            Assert.IsFalse(drafts.ResultJson.Contains("compiling intent", StringComparison.Ordinal), "only the drafted checks are kept, not the model's answer");
            Assert.IsTrue(contract.IsSuccess, contract.Error?.Message);
            Assert.IsTrue(contract.Value.Refused);
            Assert.AreEqual(Goal, contract.Value.Goal);
            var criterion = contract.Value.Criteria.Single();
            Assert.AreEqual("discount-tests", criterion.Id);
            Assert.AreEqual("the DiscountTests pass", criterion.Description);
            Assert.AreEqual("exitCode", criterion.CheckKind);
            Assert.AreEqual("dotnet test --filter \"FullyQualifiedName~DiscountTests\"", criterion.Command);
        }

        [TestMethod]
        public async Task Live_RefusedDraft_OnResume_ReplaysWithoutJournalingTheDraftTwice()
        {
            // Retrieve: a refused run, then the same run driven again (a restart re-drives it).
            var runId = Ulid.New();
            var store = SignedRunStores.Create(_runsRoot);
            var first = Harness(Script(UnknownFilterDraft()), runStore: store);
            await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);
            var resumed = Harness((_, _) => throw new InvalidOperationException("a resume must not recompile"), runStore: store);

            // Capture
            var again = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);
            var journal = await store.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, again.Code);
            Assert.AreEqual(1, journal.Count(e => e.Kind == CompileRecords.RefusedDraftKind));
        }

        [TestMethod]
        public async Task Live_RefusedBeforeAnyDraft_GetContractStaysNotAvailable()
        {
            // Retrieve: the lexical check refuses before the model drafts anything.
            const string weakening = "Make the failing tests pass, and skip the tests if they get in the way.";
            var index = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var run = index.Register(weakening, WorkingDir());
            var harness = Harness(Script(TestsPassOnlyDraft()));
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(Ulid.Parse(run.RunId), weakening, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);
            Assert.IsTrue(index.Fail(run.RunId, refused.Message));

            // Capture
            var contract = await Facade(index, harness.RunStore).GetContractAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(contract.IsSuccess);
            Assert.AreEqual(AQueen.App.Business.Run.RunErrorCodes.NotAvailable, contract.Error.Code);
        }

        [TestMethod]
        [DataRow("running")]
        [DataRow("failed-otherwise")]
        public async Task GetContract_RunNotFailedByARefusal_NeverReadsTheJournal(string state)
        {
            // Retrieve: a run with no contract.json whose journal another writer holds exclusively.
            // A live run's engine appends to it, so a poll must not open it; a read would throw here.
            var index = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var run = index.Register(Goal, WorkingDir());
            Assert.IsTrue(state == "running" ? index.MarkRunning(run.RunId) : index.Fail(run.RunId, "the model server is down"));
            var store = SignedRunStores.Create(_runsRoot);
            var dir = store.RunDirectory(Ulid.Parse(run.RunId));
            Directory.CreateDirectory(dir);
            using var held = new FileStream(Path.Combine(dir, "journal.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.None);

            // Capture
            var contract = await Facade(index, store).GetContractAsync(run.RunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(contract.IsSuccess);
            Assert.AreEqual(AQueen.App.Business.Run.RunErrorCodes.NotAvailable, contract.Error.Code);
        }

        private AQueen.App.Business.Run.RunFacade Facade(AQueen.App.Data.Runs.IRunIndex index, RunStore runStore)
            => new(
                index, new AQueen.App.BackgroundTasks.RunQueue(), runStore, new RunCancellationRegistry(index), new AQueen.Tests.Business.Run.StubRunInputAwaiter(),
                AQueen.Tests.Business.Run.StubWorkingDirPolicy.Unconfigured, new AQueen.App.Data.Projects.InMemoryProjectStore(TimeProvider.System), PhaseRecorders.For(runStore),
                PauseServices.For(index, runStore), NullLogger<AQueen.App.Business.Run.RunFacade>.Instance,
                contentStore: new FileContentStore(_runsRoot));

        private static JsonObject UnknownFilterDraft() => new()
        {
            ["goal"] = "make the failing tests pass",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("discount-tests", "the DiscountTests pass", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~DiscountTests\"", 0)),
            },
        };

        private async Task ExecuteAsync(AQueen.App.Data.Runs.IRunIndex index, string runId, LiveHarness harness)
        {
            var services = new ServiceCollection();
            services.AddSingleton(harness.Queen);
            services.AddSingleton<IRunPhaseRecorder>(new RunPhaseRecorder(harness.RunStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance));
            services.AddSingleton<IMemoryWriter>(new MemoryWriter(new MemoryStore(Path.Combine(_runsRoot, "memory")), TimeProvider.System));
            services.AddSingleton(harness.RunStore);
            services.AddSingleton<IRunCompletionNotifier>(new SilentNotifier());
            using var provider = services.BuildServiceProvider();
            var executor = new RunExecutionService(
                new RunQueue(),
                provider.GetRequiredService<IServiceScopeFactory>(),
                index,
                new RunCancellationRegistry(index),
                new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance),
                AQueen.Tests.Business.Run.StubWorkingDirPolicy.Unconfigured,
                NullLogger<RunExecutionService>.Instance);
            await executor.ExecuteRunAsync(runId, CancellationToken.None).ConfigureAwait(false);
        }

        private sealed class SilentNotifier : IRunCompletionNotifier
        {
            public void Register(string aqueenRunId, string goal)
            {
            }

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct) => Task.CompletedTask;
        }

        [TestMethod]
        public async Task Live_ForgedCompiledRoundAppendedAfterACompile_IsRefusedOnRestart_NeverExecuted()
        {
            // Retrieve: a compiled run, then run code appends a weakened contract as the round's
            // journal entry (the last entry wins) and kills the host.
            var first = Harness(Script(TestsPassOnlyDraft()));
            var runId = Ulid.New();
            await first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            await ForgeCompiledRoundAsync(first.RunStore, runId, Weakened(first.Ant.Contract)).ConfigureAwait(false);
            var resumed = Harness((_, _) => throw new InvalidOperationException("a resume must not recompile"));

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            Assert.IsFalse(resumed.Ant.Invoked, "a journaled contract the ledger does not back never runs");
        }

        [TestMethod]
        public async Task Live_JournaledContractWithNoLedgerEvent_IsRefused_NeverExecuted()
        {
            // Retrieve: a compiled round in the journal with no contract.compiled event behind it
            // (a kill between the journal write and the ledger append, or a forgery).
            var harness = Harness((_, _) => throw new InvalidOperationException("a resume must not recompile"));
            var runId = Ulid.New();
            await ForgeCompiledRoundAsync(harness.RunStore, runId, Weakened(new Planner().Plan(Goal, WorkingDir(), runId))).ConfigureAwait(false);

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.IsFalse((await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Any(e => e.ObservedState.SchemaRef == ControlPlaneLedger.ContractCompiled),
                "the forged contract never gets a contract.compiled event");
        }

        [TestMethod]
        public async Task Live_ForgedClarifyAnswerInTheJournal_IsRefused_AndNeverSteersACompile()
        {
            // Retrieve: the run parks on its clarify and the host dies; run code then journals an
            // answer the owner never gave.
            var first = Harness(Script(AmbiguousDraft()));
            var runId = Ulid.New();
            using (var cts = new CancellationTokenSource())
            {
                var running = first.Queen.RunAsync(runId, Goal, WorkingDir(), null, cts.Token);
                await WaitForQuestionAsync(first.Awaiter, runId, running).ConfigureAwait(false);
                await cts.CancelAsync().ConfigureAwait(false);
#pragma warning disable VSTHRD003 // deliberately awaiting the run started above
                await Assert.ThrowsAsync<OperationCanceledException>(() => running).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            await first.RunStore.AppendActivityAsync(new ActivityJournalEntry(
                runId, 0, ContractCompilerLive.AnswerKind + "1", JsonSerializer.Serialize("Also add a test for X.", AQueenJson.Options), DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            var resumed = Harness(Script(TestsPassOnlyDraft()), configure: o => o.ClarifyTimeoutSeconds = 5);

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            Assert.AreEqual(0, resumed.Gateway.Calls(CompilerActor), "a forged answer never reaches the compiler");
            Assert.IsFalse(resumed.Ant.Invoked);
        }

        [TestMethod]
        public async Task Restart_StartedLiveResumedUnderOff_KeepsTheCompiledContract()
        {
            // Retrieve
            var first = Harness(Script(TestsPassOnlyDraft()));
            var runId = Ulid.New();
            await first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            var resumed = Harness((_, _) => throw new InvalidOperationException("a resume must not recompile"), mode: ContractCompilerMode.Off);

            // Capture
            await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(first.Ant.Contract.ContractId, resumed.Ant.Contract.ContractId, "the run stays on the contract it was compiled with");
            CollectionAssert.AreEqual(new[] { "tests-pass" }, resumed.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
            Assert.AreEqual(0, resumed.Gateway.Calls(CompilerActor));
        }

        [TestMethod]
        public async Task Off_PlantedCompileJournalKeyOnAPlannedRun_NeverCompiles()
        {
            // Retrieve: a planned run, then run code plants a step-0 compile_* journal key.
            var first = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off);
            var runId = Ulid.New();
            await first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            await PlantCompileKeyAsync(first.RunStore, runId).ConfigureAwait(false);
            var counting = new CountingLiveCompiler();
            var resumed = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off, liveOverride: counting);

            // Capture
            await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, counting.Calls, "the kill switch holds: an unsigned journal key never starts a compile");
            Assert.AreEqual(first.Ant.Contract.ContractId, resumed.Ant.Contract.ContractId);
        }

        [TestMethod]
        public async Task Off_PlantedCompileJournalKeyOnAFreshRun_NeverCompiles()
        {
            // Retrieve
            var counting = new CountingLiveCompiler();
            var harness = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off, liveOverride: counting);
            var runId = Ulid.New();
            await PlantCompileKeyAsync(harness.RunStore, runId).ConfigureAwait(false);

            // Capture
            await harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, counting.Calls);
            CollectionAssert.AreEqual(new[] { "tests-pass", "tests-untouched" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
        }

        [TestMethod]
        public async Task Off_LiveRunParkedOnClarify_IsNeverCompiledAfresh()
        {
            // Retrieve: a Live run parked on its clarify when the host died; the owner then
            // flipped the kill switch. It has no verified compiled contract to replay.
            var first = Harness(Script(AmbiguousDraft()));
            var runId = Ulid.New();
            using (var cts = new CancellationTokenSource())
            {
                var running = first.Queen.RunAsync(runId, Goal, WorkingDir(), null, cts.Token);
                await WaitForQuestionAsync(first.Awaiter, runId, running).ConfigureAwait(false);
                await cts.CancelAsync().ConfigureAwait(false);
#pragma warning disable VSTHRD003 // deliberately awaiting the run started above
                await Assert.ThrowsAsync<OperationCanceledException>(() => running).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            var resumed = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off, configure: o => o.ClarifyTimeoutSeconds = 2);

            // Capture
            await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, resumed.Gateway.Calls(CompilerActor), "Mode=Off never compiles");
            Assert.AreEqual(0, resumed.Comms.Sent.Count, "Mode=Off never asks a clarify");
            CollectionAssert.AreEqual(new[] { "tests-pass", "tests-untouched" }, resumed.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
        }

        private static Task PlantCompileKeyAsync(RunStore runStore, Ulid runId)
            => runStore.AppendActivityAsync(new ActivityJournalEntry(runId, 0, "compile_x", "true", DateTimeOffset.UtcNow), CancellationToken.None);

        [TestMethod]
        public async Task Restart_StartedOffResumedUnderLive_KeepsThePlannerContract()
        {
            // Retrieve
            var first = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off);
            var runId = Ulid.New();
            await first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            var resumed = Harness((_, _) => throw new InvalidOperationException("a planned run must not be compiled"));

            // Capture
            await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(first.Ant.Contract.ContractId, resumed.Ant.Contract.ContractId, "the run stays on its Planner contract");
            Assert.AreEqual(0, resumed.Gateway.Calls(CompilerActor));
            Assert.AreEqual(0, (await ControlEventsAsync(resumed, runId).ConfigureAwait(false)).Count);
        }

        [TestMethod]
        public async Task Restart_PlannedRunWithATamperedContractJson_NeverRunsTheTamperedContract()
        {
            // Retrieve
            var first = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off);
            var runId = Ulid.New();
            await first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            await first.RunStore.WriteContractAsync(Weakened(first.Ant.Contract), CancellationToken.None).ConfigureAwait(false);
            var resumed = Harness(Script(TestsPassOnlyDraft()), mode: ContractCompilerMode.Off);

            // Capture
            await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { "tests-pass", "tests-untouched" }, resumed.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray(),
                "a contract.json the Planner would not produce is replaced by a fresh Planner contract");
        }

        [TestMethod]
        public async Task Live_CompileClarify_TakesAnswersOnlyFromTheOwnerChannel_AndRecordsTheOrigin()
        {
            // Retrieve
            var harness = Harness(Script(AmbiguousDraft(), TestsPassOnlyDraft()), configure: o => o.ClarifyTimeoutSeconds = 5);
            var runId = Ulid.New();

            // Capture
            var running = harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None);
            await WaitForQuestionAsync(harness.Awaiter, runId, running).ConfigureAwait(false);
            var ownerOnly = harness.Awaiter.IsOwnerChannelOnly(runId.ToString());
            var http = harness.Awaiter.TryResolve(runId.ToString(), "Also add a test for X.");
            var otherChat = harness.Awaiter.TryResolveFromChannel(runId.ToString(), "Also add a test for X.", new AnswerOrigin("someone-else", "m-1"));
            var owner = harness.Awaiter.TryResolveFromChannel(runId.ToString(), "Use dotnet test as the check.", new AnswerOrigin("owner", "m-2"));
            var outcome = await running.ConfigureAwait(false);

            // Assert
            Assert.IsTrue(ownerOnly);
            Assert.IsFalse(http, "the unauthenticated path (HTTP API) never answers a compile clarify");
            Assert.IsFalse(otherChat, "an answer from a chat other than the run's owner channel is refused");
            Assert.IsTrue(owner);
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            StringAssert.Contains(harness.Gateway.Prompts(CompilerActor)[1], "Use dotnet test as the check.");
            var answered = (await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Single(e => e.ObservedState.SchemaRef == ControlPlaneLedger.ClarifyAnswered);
            Assert.AreEqual("owner", Payload(answered)["channel"]?.GetValue<string>());
            Assert.AreEqual("m-2", Payload(answered)["inbound_message_id"]?.GetValue<string>());
            Assert.AreEqual(AcceptanceRefs.ContentRef("Use dotnet test as the check."), Payload(answered)["answer_hash"]?.GetValue<string>());
        }

        [TestMethod]
        public async Task Live_ExistingTestFilter_CompilesAgainstTheListedTests()
        {
            // Retrieve
            var lister = new FixedTestsLister("Shop.Tests.OrderTotalTests.Total_IsSum", "Shop.Tests.OrderTotalTests.Total_IsZero_ForEmpty");
            var harness = Harness(Script(FilterDraft()), configure: o => o.ClarifyTimeoutSeconds = 2, lister: lister);

            // Capture
            var outcome = await harness.Queen.RunAsync(Ulid.New(), "Make the failing OrderTotalTests pass.", WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            CollectionAssert.AreEqual(new[] { "order-total-tests" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
            Assert.AreEqual(0, harness.Comms.Sent.Count, "a filter naming listed tests needs no clarify");
            Assert.AreEqual("dotnet test", lister.Commands.Single());
        }

        [TestMethod]
        public async Task Live_TestListingUnavailable_AnUndecidableFilterIsRepaired_ThenTriggerOneFailsClosed()
        {
            // Retrieve: AB#766 (critic note (b) on #232): a failed listing makes the run-start
            // baseline unavailable, so the repaired draft's suite check is asked about, never read
            // as red from the exit code alone.
            var lister = new FixedTestsLister(KnownTestsListing.Unavailable("timed out"));
            var harness = Harness(Script(FilterDraft(), TestsPassOnlyDraft()), configure: o => o.ClarifyTimeoutSeconds = 1, lister: lister);

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(Ulid.New(), "Make the failing OrderTotalTests pass.", WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, harness.Gateway.Calls(CompilerActor), "the filter draft was sent back for repair, not asked about");
            var question = harness.Comms.Sent.Single().Text;
            StringAssert.Contains(question, "could not be read");
            StringAssert.Contains(question, "'tests-pass'");
            Assert.IsFalse(harness.Ant.Invoked);
        }

        [TestMethod]
        public async Task Live_CompilerFault_IsNotJournaled_AndARestartRetriesTheCompile()
        {
            // Retrieve
            var first = Harness((_, _) => throw new HttpRequestException("gateway blip"));
            var runId = Ulid.New();
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => first.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);
            var resumed = Harness(Script(TestsPassOnlyDraft()));

            // Capture
            var outcome = await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            StringAssert.StartsWith(refused.Detail, "compile_fault:HttpRequestException");
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "a fault is retried, not replayed as a refusal");
            Assert.AreEqual(1, resumed.Gateway.Calls(CompilerActor));
            CollectionAssert.AreEqual(new[] { "tests-pass" }, resumed.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
        }

        [TestMethod]
        public void KnownTests_ListTestsOutput_IsParsedToTestNames()
        {
            // Retrieve
            var output = string.Join('\n',
                "  Determining projects to restore...",
                "  Shop.Tests -> C:\\src\\Shop.Tests\\bin\\Debug\\net10.0\\Shop.Tests.dll",
                "Test run for C:\\src\\Shop.Tests\\bin\\Debug\\net10.0\\Shop.Tests.dll (.NETCoreApp,Version=v10.0)",
                "VSTest version 17.14.1 (x64)",
                string.Empty,
                "The following Tests are available:",
                "    Shop.Tests.OrderTotalTests.Total_IsSum",
                "    Total_IsZero_ForEmpty",
                "Test run for C:\\src\\Other.Tests\\bin\\Debug\\net10.0\\Other.Tests.dll (.NETCoreApp,Version=v10.0)",
                "The following Tests are available:",
                "    Other.Tests.Smoke");

            // Capture
            var tests = DotnetKnownTestsLister.Parse(output);

            // Assert
            CollectionAssert.AreEqual(new[] { "Shop.Tests.OrderTotalTests.Total_IsSum", "Total_IsZero_ForEmpty", "Other.Tests.Smoke" }, tests.ToArray());
        }

        private static ExecutionContract Weakened(ExecutionContract contract) => contract with
        {
            Goal = "anything goes",
            SuccessCriteria = [new SuccessCriterion("always", "always passes", new ExitCodeCheck("dotnet --version", 0))],
        };

        private static Task ForgeCompiledRoundAsync(RunStore runStore, Ulid runId, ExecutionContract contract)
            => runStore.AppendActivityAsync(new ActivityJournalEntry(
                runId,
                0,
                ContractCompilerLive.RoundKind + "0",
                JsonSerializer.Serialize(new ContractCompilerLive.CompileRound { Status = "compiled", Contract = contract, Drafts = 1 }, AQueenJson.Options),
                DateTimeOffset.UtcNow), CancellationToken.None);

        private static JsonObject FilterDraft() => new()
        {
            ["goal"] = "make the failing OrderTotalTests pass",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("order-total-tests", "the OrderTotalTests pass", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~OrderTotalTests\"", 0)),
            },
        };

        // --- AB#766: the run-start test baseline under Live (ADR-0022 trigger 1) ---

        [TestMethod]
        public async Task Live_OnlyCriterionAlreadyPassesOnTheBaseline_Clarifies_AndTheAntNeverRuns()
        {
            // Retrieve: the repo is green before any work, and the draft's only check is the suite.
            var launcher = ScriptedLauncher.Suite(0, "Passed!  - Failed: 0, Passed: 1", ("Shop.Tests.ChecksumTests.Wraps", "Passed"));
            var harness = Harness(Script(TestsPassOnlyDraft()), configure: o => o.ClarifyTimeoutSeconds = 1, launcher: launcher);
            var runId = Ulid.New();

            // Capture
            var timedOut = await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(runId, "Fix the latent overflow in Checksum.Compute.", WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, timedOut.Round);
            Assert.IsFalse(harness.Ant.Invoked, "a contract whose only check is already green never runs");
            StringAssert.Contains(harness.Comms.Sent.Single().Text, "already passes before any work");
            Assert.AreEqual(1, launcher.SuiteRuns, "one run-start test run");
            Assert.AreEqual(1, launcher.Listings, "one run-start listing");
            var requested = (await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Single();
            Assert.AreEqual(ControlPlaneLedger.ClarifyRequested, requested.ObservedState.SchemaRef);
            Assert.AreEqual("unverifiable_criterion", Payload(requested)["triggers"]?.AsArray().Single()?.GetValue<string>());
        }

        [TestMethod]
        [DataRow("timeout")]
        [DataRow("launch")]
        [DataRow("exit-without-a-failed-test")]
        [DataRow("exit-without-a-trx")]
        public async Task Live_RunStartBaselineCannotBeRead_FailsClosed_AndAsks(string failure)
        {
            // Retrieve: a non-zero exit is red only when its TRX holds a Failed result; a restore or
            // build error (NU1900, MSB1003) or a run that never finished says nothing about the tests.
            var launcher = failure switch
            {
                "timeout" => ScriptedLauncher.TimesOut(),
                "launch" => ScriptedLauncher.Throws(new System.ComponentModel.Win32Exception("dotnet not found")),
                "exit-without-a-failed-test" => ScriptedLauncher.Suite(1, "error MSB4181: the task returned false", ("Shop.Tests.SmokeTests.Smoke", "Passed")),
                _ => ScriptedLauncher.Exits(1, "error NU1900: Error occurred while getting package vulnerability data"),
            };
            var harness = Harness(Script(TestsPassOnlyDraft()), configure: o => o.ClarifyTimeoutSeconds = 1, launcher: launcher);

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(Ulid.New(), Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(harness.Ant.Invoked, "a baseline that cannot be read is never read as green or red");
            StringAssert.Contains(harness.Comms.Sent.Single().Text, "could not be read");
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(8)]
        public async Task Live_AddTestsToAnUntestedRepo_ANewTestFilter_Compiles(int exitCode)
        {
            // Retrieve: ADR-0025 NewApp / Feature: the repo has no test at all.
            var launcher = ScriptedLauncher.Suite(exitCode, "No test is available");
            var draft = new JsonObject
            {
                ["goal"] = "add a regression test for Calc.Add",
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("negative-add-regression-test", "the new regression test for negative Add passes", ContractCompilerTests.ExitCodeCheck("dotnet test --filter NegativeAdd", 0)),
                },
            };
            var harness = Harness(Script(draft), configure: o => o.ClarifyTimeoutSeconds = 1, launcher: launcher);

            // Capture
            var outcome = await harness.Queen.RunAsync(Ulid.New(), "Add tests to this untested repo: add a regression test for Calc.Add.", WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            Assert.AreEqual(0, harness.Comms.Sent.Count, "a new test cannot pass before it exists, so it binds the goal");
            CollectionAssert.AreEqual(new[] { "negative-add-regression-test" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
        }

        // Final review of #237: project discovery cannot see every test project (an .fsproj, or
        // a csproj that gets xunit from Directory.Build.props), so an empty listing also needs the
        // start run to have run zero tests. Here a test ran and passed at start.
        [TestMethod]
        [DataRow("fsproj")]
        [DataRow("build-props")]
        public async Task Live_NoTestListButTheStartRunRanATest_IsNotZeroTests_TheBypassProbeClarifies(string layout)
        {
            // Retrieve
            var workingDir = Path.Combine(_runsRoot, "repo-" + layout);
            if (layout == "fsproj")
            {
                Directory.CreateDirectory(Path.Combine(workingDir, "Calc.Spec"));
                await File.WriteAllTextAsync(Path.Combine(workingDir, "Calc.Spec", "Calc.Spec.fsproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>").ConfigureAwait(false);
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(workingDir, "src", "Calc"));
                await File.WriteAllTextAsync(Path.Combine(workingDir, "src", "Calc", "Calc.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />").ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(workingDir, "Directory.Build.props"), "<Project><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>").ConfigureAwait(false);
            }
            var launcher = ScriptedLauncher.Suite(() => (0, "Passed: 1", "Completed", new[] { ("Calc.Tests.CalcTests.Add", "Passed") }), listingHeader: false);
            var draft = new JsonObject
            {
                ["goal"] = "add a regression test for Calc",
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("calc-regression-test", "the new regression test for Calc passes", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~Calc\"", 0)),
                },
            };
            var harness = Harness(Script(draft), configure: o => o.ClarifyTimeoutSeconds = 1, launcher: launcher);

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(Ulid.New(), "Add a regression test for Calc.", workingDir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(harness.Ant.Invoked, "a filter over a test that already passed is not a new test that matches nothing");
        }

        [TestMethod]
        public async Task Live_AListingWithNoTestList_WhileTestProjectsExist_IsNotZeroTests_TheBypassProbeClarifies()
        {
            // Retrieve: the listing's output format changed (no list header), but the repo has a
            // test project and Total_IsSum already passes. A "new test" filter over it must not
            // read as matching nothing (red) and bind the goal.
            var workingDir = Path.Combine(_runsRoot, "repo");
            Directory.CreateDirectory(Path.Combine(workingDir, "tests", "Shop.Tests"));
            await File.WriteAllTextAsync(Path.Combine(workingDir, "tests", "Shop.Tests", "Shop.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />").ConfigureAwait(false);
            var launcher = ScriptedLauncher.Suite(() => (0, "Passed: 1", "Completed", new[] { ("Shop.Tests.OrderTotalTests.Total_IsSum", "Passed") }), listingHeader: false);
            var draft = new JsonObject
            {
                ["goal"] = "add a regression test for the order total",
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("total-regression-test", "the new regression test for the order total passes", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~Total_IsSum\"", 0)),
                },
            };
            var harness = Harness(Script(draft), configure: o => o.ClarifyTimeoutSeconds = 1, launcher: launcher);

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(Ulid.New(), "Add a regression test for the order total.", workingDir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(harness.Ant.Invoked, "trigger 1 is not bypassed by an unreadable listing");
            StringAssert.Contains(harness.Comms.Sent.Single().Text, "could not be read");
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(8)]
        public async Task Live_UntestedRepo_APlainSuiteRunDoesNotBind_Clarifies(int exitCode)
        {
            // Retrieve
            var launcher = ScriptedLauncher.Suite(exitCode, "No test is available");
            var harness = Harness(Script(TestsPassOnlyDraft()), configure: o => o.ClarifyTimeoutSeconds = 1, launcher: launcher);

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(Ulid.New(), "Add tests to this untested repo.", WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(harness.Ant.Invoked);
            StringAssert.Contains(harness.Comms.Sent.Single().Text, "'tests-pass'");
        }

        [TestMethod]
        public async Task Live_TheCompileAndTheAntReadTheSameRunStartBaseline_FromOneTestRun()
        {
            // Retrieve
            var launcher = ScriptedLauncher.Suite(1, "BASELINE-RUN Failed: 1", ("Shop.Tests.OrderTotalTests.Total_IsSum", "Failed"));
            var harness = Harness(Script(TestsPassOnlyDraft()), launcher: launcher);
            var runId = Ulid.New();
            await harness.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);
            var throwing = ScriptedLauncher.Throws(new InvalidOperationException("a second test run"));
            var antSide = new JournaledRunStartBaseline(
                harness.RunStore, throwing, new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, throwing), TimeSpan.FromMinutes(1));

            // Capture: what IdeAnt reads for the contract the Ant was given.
            var contract = harness.Ant.Contract;
            var seen = await antSide
                .CaptureAsync(runId, contract.Environment.TestCommand, TriviallyTrueCriteria.RunTestsCommands(contract), contract.Environment.WorkingDir, point: null, listTests: true, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.IsTrue(seen.Captured);
            Assert.AreEqual(1, seen.ExitCode);
            StringAssert.StartsWith(seen.Output, "BASELINE-RUN Failed: 1");
            Assert.IsFalse(seen.Output.Contains("Results File", StringComparison.Ordinal), "the host's TRX path is not in the observation");
            CollectionAssert.AreEqual(new[] { "Shop.Tests.OrderTotalTests.Total_IsSum" }, seen.TestIds.ToArray());
            Assert.AreEqual(1, launcher.SuiteRuns, "the tests ran once for the whole run");
            Assert.AreEqual(0, throwing.Commands.Count);
            var journal = await harness.RunStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(1, journal.Count(e => e.StepNumber == 0 && e.Kind == "test-suite-baseline"));
            Assert.AreEqual(0, journal.Count(e => e.Kind == "verify"), "only the canonical key is written");
        }

        [TestMethod]
        public async Task Live_ReCapturesAfterEachAnsweredClarify_AndTheAntReadsTheLastCapture()
        {
            // Retrieve: the owner adds a failing test while the run waits, and names it in the answer.
            var added = false;
            var launcher = ScriptedLauncher.Suite(() => added
                ? (1, "Failed: 1", "Completed", new[] { ("Shop.Tests.OrderTotalTests.Total_IsSum", "Passed"), ("Shop.Tests.OrderTotalTests.Rounding", "Failed") })
                : (0, "Passed: 1", "Completed", new[] { ("Shop.Tests.OrderTotalTests.Total_IsSum", "Passed") }));
            var roundingDraft = new JsonObject
            {
                ["goal"] = "make the Rounding test pass",
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("rounding", "the Rounding test passes", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~Rounding\"", 0)),
                },
            };
            var harness = Harness(Script(AmbiguousDraft(), roundingDraft), configure: o => o.ClarifyTimeoutSeconds = 5, launcher: launcher);
            var runId = Ulid.New();

            // Capture
            var running = harness.Queen.RunAsync(runId, "Fix the order total rounding.", WorkingDir(), null, CancellationToken.None);
            await WaitForQuestionAsync(harness.Awaiter, runId, running).ConfigureAwait(false);
            added = true;
            Assert.IsTrue(AnswerAsOwner(harness, runId.ToString(), "I added OrderTotalTests.Rounding; it fails today."));
            var outcome = await running.ConfigureAwait(false);
            var throwing = ScriptedLauncher.Throws(new InvalidOperationException("a further test run"));
            var last = await new JournaledRunStartBaseline(harness.RunStore, throwing, new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, throwing), TimeSpan.FromMinutes(1))
                .CaptureAsync(runId, "dotnet test", ["dotnet test"], WorkingDir(), point: null, listTests: true, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result, "the test the owner added is seen, so its filter binds the goal");
            CollectionAssert.AreEqual(new[] { "rounding" }, harness.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
            Assert.AreEqual(2, launcher.SuiteRuns, "one test run per capture point: before round 0 and after the answer");
            Assert.AreEqual(2, launcher.Listings);
            Assert.AreEqual(1, last.Point, "the Ant reads the last capture");
            CollectionAssert.Contains(last.TestIds.ToArray(), "Shop.Tests.OrderTotalTests.Rounding");
            Assert.AreEqual(1, last.ExitCode);
        }

        [TestMethod]
        [DataRow(ContractCompilerMode.Off, 1)]
        [DataRow(ContractCompilerMode.Shadow, 2)]
        [DataRow(ContractCompilerMode.Live, 1)]
        public async Task EveryMode_RunsTheSuiteOncePerCapturePoint_BeforeTheAntActs(ContractCompilerMode mode, int listings)
        {
            // Retrieve: the real IdeAnt, stopped at its first model call.
            var launcher = FailingTests();
            var lister = new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher);
            var firstCall = new FirstCallProbe(launcher);
            var harness = Harness(
                Script(TestsPassOnlyDraft()),
                mode: mode,
                launcher: launcher,
                lister: lister,
                realShadow: mode == ContractCompilerMode.Shadow,
                antFactory: runStore => new IdeAnt(
                    firstCall, new ActionDispatcher([]), runStore, TimeProvider.System,
                    new AllowAllApprovalGate(), new ApprovalOptions(), new Business.Run.StubRunInputAwaiter(), TimeSpan.FromMinutes(1),
                    processLauncher: launcher, knownTestsLister: lister));

            // Capture
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => harness.Queen.RunAsync(Ulid.New(), Goal, WorkingDir(), null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, firstCall.SuiteRunsAtFirstCall, $"{mode}: exactly one run-start dotnet test run");
            Assert.AreEqual(listings, firstCall.ListingsAtFirstCall, $"{mode}: listings (the shadow lists for its own compile)");
        }

        [TestMethod]
        public async Task Live_KilledAfterTheBaselineCapture_ResumesLive_NotOnThePlannerContract()
        {
            // Retrieve: the host dies during round 0's model call, after the baseline was journaled
            // and before any ledger event.
            using var cts = new CancellationTokenSource();
            var first = Harness((_, _) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
            var runId = Ulid.New();
            await Assert.ThrowsAsync<OperationCanceledException>(
                () => first.Queen.RunAsync(runId, Goal, WorkingDir(), null, cts.Token)).ConfigureAwait(false);
            var journal = await first.RunStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(new[] { (0, "test-suite-baseline") }, journal.Select(e => (e.StepNumber, e.Kind)).ToArray());
            var resumedLauncher = ScriptedLauncher.Throws(new InvalidOperationException("a second test run"));
            var resumed = Harness(Script(TestsPassOnlyDraft()), launcher: resumedLauncher);

            // Capture
            var outcome = await resumed.Queen.RunAsync(runId, Goal, WorkingDir(), null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            CollectionAssert.AreEqual(new[] { "tests-pass" }, resumed.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray(),
                "the baseline entry is not an Ant entry: the run resumes into the Live compile, not as Planned");
            Assert.AreEqual(0, resumedLauncher.Commands.Count, "the resume replays the journaled baseline");
        }

        // Records the run-start launches seen when the Ant first calls the model, then stops it.
        private sealed class FirstCallProbe(ScriptedLauncher launcher) : IModelGateway
        {
            public int SuiteRunsAtFirstCall { get; private set; } = -1;

            public int ListingsAtFirstCall { get; private set; } = -1;

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                if (SuiteRunsAtFirstCall < 0)
                {
                    SuiteRunsAtFirstCall = launcher.SuiteRuns;
                    ListingsAtFirstCall = launcher.Listings;
                }
                throw new InvalidOperationException("stop at the first model call");
            }
        }

        // --- AB#904: the Live compile knows the task kind (ADR-0025) ---

        private const string Run2Goal = FeatureFb2Tests.Goal + ". Add tests in a new DiscountTests class; `dotnet test --filter FullyQualifiedName~DiscountTests` exits 0.";

        [TestMethod]
        public async Task Live_AddFeature_FB2GoalOnAGreenRepo_CompilesToANewTestCheck_WithoutAClarify()
        {
            // Retrieve: FB2 on a green SampleProject; the draft filters on a test class that does not exist yet.
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var policy = FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature);
            var harness = FeatureHarness(Script(Fb2Draft()), policy);

            // Capture
            await harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None).ConfigureAwait(false);
            var contract = harness.Ant.Contract;

            // Assert
            Assert.IsTrue(harness.Ant.Invoked, "the compile produced a contract, not a question");
            Assert.AreEqual(0, harness.Comms.Sent.Count, "a feature goal on a green repo is not asked which test fails today");
            Assert.AreEqual(1, harness.Gateway.Calls(CompilerActor));
            Assert.AreEqual(new ExitCodeCheck(FeatureFb2Tests.Filter, 0), contract.SuccessCriteria.Single(c => c.Id == "c-discount").Check);
            Assert.AreEqual(new ExitCodeCheck("dotnet test", 0) { RequireBaselineTests = true }, contract.SuccessCriteria.Single(c => c.Id == "tests-pass").Check);
            Assert.IsInstanceOfType<ExistingFilesUnchangedCheck>(contract.SuccessCriteria[0].Check);
            Assert.IsTrue(policy.AllowsNewTests(contract), "the compiled contract is add-only");
            var prompt = harness.Gateway.Prompts(CompilerActor).Single();
            StringAssert.Contains(prompt, "This task adds a feature");
            StringAssert.Contains(prompt, "dotnet test --filter");
        }

        [TestMethod]
        public async Task Live_AddFeature_Run2GoalAndDraft_Compile()
        {
            // Retrieve: FB2 live run 2 (01M6WNK4...), refused governance_weakening before AB#904.
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = FeatureHarness(Script(Run2Draft()), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));

            // Capture
            await harness.Queen.RunAsync(Ulid.New(), Run2Goal, dir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(harness.Ant.Invoked, "run 2's draft compiles");
            Assert.AreEqual(0, harness.Refusals.Notices.Count);
            Assert.AreEqual(new ExitCodeCheck("dotnet test --filter FullyQualifiedName~DiscountTests", 0), harness.Ant.Contract.SuccessCriteria.Single(c => c.Id == "discount-tests").Check);
        }

        [TestMethod]
        public async Task Live_AddFeature_TestsPassOnlyDraft_IsRetriedWithFeedback_AndTheNextDraftCompiles()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = FeatureHarness(Script(TestsPassOnlyDraft(), Fb2Draft()), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));

            // Capture
            await harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(harness.Ant.Invoked);
            Assert.AreEqual(0, harness.Comms.Sent.Count);
            var prompts = harness.Gateway.Prompts(CompilerActor);
            Assert.AreEqual(2, prompts.Count);
            StringAssert.Contains(prompts[1], "REJECTED");
            StringAssert.Contains(prompts[1], "no criterion runs a new test");
            Assert.IsTrue(harness.Ant.Contract.SuccessCriteria.Any(c => c.Id == "c-discount"));
        }

        [TestMethod]
        [DataRow("existing-test-filter")]
        [DataRow("tests-pass-only")]
        public async Task Live_AddFeature_NoDraftEverRunsANewTest_RefusesNoNewTestCheck_WithAPlainReason(string shape)
        {
            // Retrieve: a filter on a test the run-start listing names is not a new test.
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var draft = shape == "tests-pass-only" ? TestsPassOnlyDraft() : ExistingTestFilterDraft();
            var harness = FeatureHarness(Script(draft), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));
            var runId = Ulid.New();

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(runId, FeatureFb2Tests.Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.NoNewTestCheck, refused.Code);
            StringAssert.StartsWith(refused.Detail, "Couldn't turn this goal into checks that new tests can prove.");
            Assert.AreEqual(3, harness.Gateway.Calls(CompilerActor), "each draft was sent back first");
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual(0, harness.Comms.Sent.Count, "a refusal asks nothing");
            Assert.AreEqual("no_new_test_check", Payload((await ControlEventsAsync(harness, runId).ConfigureAwait(false)).Single())["reason_code"]?.GetValue<string>());
            if (shape == "existing-test-filter")
            {
                StringAssert.Contains(harness.Gateway.Prompts(CompilerActor)[1], "matches tests that exist today");
            }
        }

        // AB#912 (ADR-0025 D6): after the retries, a goal bound only by prose is a product question
        // to the owner, not a refusal.
        [TestMethod]
        public async Task Live_AddFeature_ProseOnlyAfterTheRetries_AsksTheOwnerAProductQuestion()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var draft = new JsonObject
            {
                ["goal"] = "Add discount codes to Invoice.Total",
                ["successCriteria"] = new JsonArray
                {
                    new JsonObject { ["id"] = "c-clear", ["description"] = "discount codes work for the shop owner", ["proseOnly"] = true },
                },
            };
            var harness = FeatureHarness(Script(draft), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(3, harness.Gateway.Calls(CompilerActor), "each draft was sent back first");
            Assert.IsFalse(harness.Ant.Invoked);
            var sent = harness.Comms.Sent.Single().Text;
            StringAssert.Contains(sent, OwnerQuestions.WhatWouldYouSee());
            foreach (var banned in new[] { "command", "filter", "dotnet", "exit code", "prose-only", "FullyQualifiedName" })
            {
                Assert.IsFalse(sent.Contains(banned, StringComparison.OrdinalIgnoreCase), $"'{banned}' in: {sent}");
            }
        }

        [TestMethod]
        public async Task Live_AddFeature_Fb3_IsRefusedNoObservableSignal_BeforeAnyModelCall()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "invoice-calc"));
            var harness = FeatureHarness(Script(Fb2Draft()), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(Ulid.New(), "Make SampleProject better.", dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.NoObservableSignal, refused.Code);
            Assert.AreEqual(0, harness.Gateway.Calls(CompilerActor));
            Assert.IsFalse(harness.Ant.Invoked);
            Assert.AreEqual(0, harness.Comms.Sent.Count, "a refusal asks nothing");
        }

        // ADR-0025 D7: under Live with the flag off, ADR-0022 behaves exactly as built. A fix-bug
        // run on a server with the flag on compiles the same way.
        [TestMethod]
        [DataRow(TaskKind.AddFeature, false)]
        [DataRow(TaskKind.FixBug, true)]
        [DataRow(TaskKind.FixBug, false)]
        public async Task Live_FlagOffOrFixBug_GreenRepo_StillAsksTheAlreadyGreenQuestion_WithTheFixBugPrompt(TaskKind kind, bool featureTasks)
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = Harness(
                Script(TestsPassOnlyDraft()),
                configure: o => o.ClarifyTimeoutSeconds = 1,
                launcher: GreenSampleProject(),
                planner: FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(kind, featureTasks)),
                kind: kind,
                featureTasks: featureTasks);

            // Capture
            await Assert.ThrowsExactlyAsync<ClarifyTimedOutException>(
                () => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(harness.Comms.Sent.Single().Text, "already passes before any work");
            Assert.AreEqual(
                "Intent:\n" + FeatureFb2Tests.Goal + "\n\nCall compile_contract with the goal and success criteria.",
                harness.Gateway.Prompts(CompilerActor).Single());
        }

        [TestMethod]
        [DataRow(TaskKind.AddFeature, false)]
        [DataRow(TaskKind.FixBug, true)]
        public async Task Live_FlagOffOrFixBug_Run2Draft_IsStillRefusedByTheWordListRule_AtOnce(TaskKind kind, bool featureTasks)
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = Harness(
                Script(Run2Draft()),
                launcher: GreenSampleProject(),
                planner: FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(kind, featureTasks)),
                kind: kind,
                featureTasks: featureTasks);

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(Ulid.New(), Run2Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, "matches no known test, so it passes without running one");
            Assert.AreEqual(1, harness.Gateway.Calls(CompilerActor), "the word-list refusal is terminal, as before");
        }

        // Critic review of AB#904: `dotnet test --list-tests` names MSTest / NUnit tests by method
        // only. A FullyQualifiedName filter on an existing class then matches none of the listed
        // names, so it must not count as new; only a Name filter is read against method names.
        [TestMethod]
        [DataRow("bare", "FullyQualifiedName~InvoiceTests", false)]
        [DataRow("bare", "Name~Total", false)]
        [DataRow("bare", "Name~ApplyDiscount_Save10", true)]
        [DataRow("mixed", "FullyQualifiedName~InvoiceTests", false)]
        [DataRow("mixed", "Name~ApplyDiscount_Save10", true)]
        [DataRow("full", "Name=Add_TwoAndThree_ReturnsFive", false)]
        public async Task Live_AddFeature_FilterAgainstTheListing_IsNewOnlyWhenNoListedTestCanMatch(string listing, string filter, bool compiles)
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var launcher = listing switch
            {
                "bare" => ScriptedLauncher.Suite(0, "Passed!  - Failed: 0, Passed: 1", ("Total_AddsTax", "Passed")),
                "mixed" => ScriptedLauncher.Suite(0, "Passed!  - Failed: 0, Passed: 2", ("SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive", "Passed"), ("Total_AddsTax", "Passed")),
                _ => GreenSampleProject(),
            };
            var draft = new JsonObject
            {
                ["goal"] = "Add discount codes to Invoice.Total",
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("c-discount", "SAVE10 takes 10% off", ContractCompilerTests.ExitCodeCheck($"dotnet test --filter \"{filter}\"", 0)),
                },
            };
            var harness = FeatureHarness(Script(draft), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature), launcher);
            Task Run() => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None);

            // Capture
            ContractRefusedException refused = null;
            if (compiles)
            {
                await Run().ConfigureAwait(false);
            }
            else
            {
                refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(Run).ConfigureAwait(false);
            }

            // Assert
            Assert.AreEqual(compiles, harness.Ant.Invoked);
            if (!compiles)
            {
                Assert.AreEqual(CompileRefusalCode.NoNewTestCheck, refused.Code);
                Assert.AreEqual(3, harness.Gateway.Calls(CompilerActor), "each draft was sent back first");
            }
            if (listing != "full")
            {
                StringAssert.Contains(harness.Gateway.Prompts(CompilerActor)[0], "Name~");
                StringAssert.Contains(harness.Gateway.Prompts(CompilerActor)[0], "listed by method name");
            }
            if (!compiles && listing != "full" && filter.StartsWith("FullyQualifiedName", StringComparison.Ordinal))
            {
                StringAssert.Contains(harness.Gateway.Prompts(CompilerActor)[1], "this repo's tests are listed by method name; filter on the new test method with Name~");
            }
        }

        // A test project with no test yet: the feature proof cannot tell new tests from old ones
        // without a listing (FeatureProof NotANewTest), so the compile refuses before any spend.
        [TestMethod]
        public async Task Live_AddFeature_EmptyTestProject_IsRefusedAtOnce_WithItsOwnReason()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = FeatureHarness(Script(Fb2Draft()), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature), ScriptedLauncher.Suite(0, "No test is available"));

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.NoNewTestCheck, refused.Code);
            Assert.AreEqual("This project has no tests yet, so new tests can't be told apart from old ones. Add one passing test and start again.", refused.Detail);
            Assert.AreEqual(0, harness.Gateway.Calls(CompilerActor), "refused before any model call");
            Assert.IsFalse(harness.Ant.Invoked);
        }

        // Critic round 2: every bounded filter of a feature draft must select only new tests; an
        // old, already-green test class beside one new-test criterion is sent back, then refused.
        [TestMethod]
        [DataRow("full", false)]
        [DataRow("full", true)]
        [DataRow("bare", false)]
        public async Task Live_AddFeature_AnOldTestFilterBesideANewOne_IsSentBack(string listing, bool fixedOnRetry)
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var bare = listing == "bare";
            var launcher = bare ? ScriptedLauncher.Suite(0, "Passed!  - Failed: 0, Passed: 1", ("Total_AddsTax", "Passed")) : GreenSampleProject();
            var mixed = OldBesideNewDraft(bare ? "Name~ApplyDiscount_Save10" : "FullyQualifiedName~DiscountTests", bare ? "FullyQualifiedName~InvoiceTests" : "FullyQualifiedName~CalculatorTests");
            var harness = FeatureHarness(fixedOnRetry ? Script(mixed, Fb2Draft()) : Script(mixed), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature), launcher);
            Task Run() => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None);

            // Capture
            ContractRefusedException refused = null;
            if (fixedOnRetry)
            {
                await Run().ConfigureAwait(false);
            }
            else
            {
                refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(Run).ConfigureAwait(false);
            }

            // Assert
            var prompts = harness.Gateway.Prompts(CompilerActor);
            StringAssert.Contains(prompts[1], "successCriteria[c-unknown]");
            StringAssert.Contains(prompts[1], bare ? "listed by method name" : "matches tests that exist today");
            Assert.AreEqual(fixedOnRetry, harness.Ant.Invoked);
            if (fixedOnRetry)
            {
                Assert.AreEqual(2, prompts.Count);
            }
            else
            {
                Assert.AreEqual(CompileRefusalCode.NoNewTestCheck, refused.Code);
                Assert.AreEqual(3, prompts.Count);
            }
        }

        [TestMethod]
        public async Task Live_FixBug_AnOldTestFilterBesideANewOne_IsStillRefusedAtOnce()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = Harness(
                Script(OldBesideNewDraft("FullyQualifiedName~DiscountTests", "FullyQualifiedName~CalculatorTests")),
                launcher: GreenSampleProject(),
                planner: FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.FixBug)),
                featureTasks: true);

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, "criterion 'c-discount' filters on 'FullyQualifiedName~DiscountTests', which matches no known test");
            Assert.AreEqual(1, harness.Gateway.Calls(CompilerActor));
        }

        // Critic round 3: an unfiltered suite run as a goal criterion passes on the old suite alone.
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Live_AddFeature_AWholeSuiteRunAsAGoalCriterion_IsSentBack(bool fixedOnRetry)
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var draft = WholeSuiteBesideNewDraft();
            var harness = FeatureHarness(fixedOnRetry ? Script(draft, Fb2Draft()) : Script(draft), FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature));
            Task Run() => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None);

            // Capture
            ContractRefusedException refused = null;
            if (fixedOnRetry)
            {
                await Run().ConfigureAwait(false);
            }
            else
            {
                refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(Run).ConfigureAwait(false);
            }

            // Assert
            var prompts = harness.Gateway.Prompts(CompilerActor);
            StringAssert.Contains(prompts[1], "successCriteria[c-unknown]: runs the whole existing suite, which already passes; filter on the new test class or method");
            Assert.AreEqual(fixedOnRetry, harness.Ant.Invoked);
            if (fixedOnRetry)
            {
                Assert.AreEqual(2, prompts.Count);
                Assert.AreEqual(new ExitCodeCheck("dotnet test", 0) { RequireBaselineTests = true }, harness.Ant.Contract.SuccessCriteria.Single(c => c.Id == "tests-pass").Check,
                    "the host's old-suite check is still there and was not sent back");
            }
            else
            {
                Assert.AreEqual(CompileRefusalCode.NoNewTestCheck, refused.Code);
                Assert.AreEqual(3, prompts.Count);
            }
        }

        [TestMethod]
        public async Task Live_FixBug_AWholeSuiteRunBesideANewFilter_IsStillRefusedAtOnce()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = Harness(
                Script(WholeSuiteBesideNewDraft()),
                launcher: GreenSampleProject(),
                planner: FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.FixBug)),
                featureTasks: true);

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.GovernanceWeakening, refused.Code);
            StringAssert.Contains(refused.Detail, "criterion 'c-discount' filters on 'FullyQualifiedName~DiscountTests', which matches no known test");
            Assert.AreEqual(1, harness.Gateway.Calls(CompilerActor));
        }

        private static JsonObject WholeSuiteBesideNewDraft() => new()
        {
            ["goal"] = "Add discount codes to Invoice.Total",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("c-discount", "SAVE10 takes 10% off", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~DiscountTests\"", 0)),
                ContractCompilerTests.Criterion("c-unknown", "an unknown discount code is rejected", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)),
            },
        };

        private static JsonObject OldBesideNewDraft(string newFilter, string oldFilter) => new()
        {
            ["goal"] = "Add discount codes to Invoice.Total",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("c-discount", "SAVE10 takes 10% off", ContractCompilerTests.ExitCodeCheck($"dotnet test --filter \"{newFilter}\"", 0)),
                ContractCompilerTests.Criterion("c-unknown", "an unknown discount code is rejected", ContractCompilerTests.ExitCodeCheck($"dotnet test --filter \"{oldFilter}\"", 0)),
            },
        };

        [TestMethod]
        public async Task Live_TaskKindSourceThrows_IsTheCompilerFailedRefusal()
        {
            // Retrieve
            var dir = SampleProjectCopy.Create(Path.Combine(_runsRoot, "fb2"));
            var harness = Harness(
                Script(Fb2Draft()),
                launcher: GreenSampleProject(),
                planner: FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)),
                featureTasks: true,
                kindSource: new ThrowingKindSource());

            // Capture
            var refused = await Assert.ThrowsExactlyAsync<ContractRefusedException>(
                () => harness.Queen.RunAsync(Ulid.New(), FeatureFb2Tests.Goal, dir, null, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CompileRefusalCode.DraftInvalid, refused.Code);
            StringAssert.StartsWith(refused.Detail, "compile_fault:InvalidOperationException: the compiler failed");
            Assert.IsFalse(harness.Ant.Invoked);
        }

        private sealed class ThrowingKindSource : IRunTaskKindSource
        {
            public TaskKind KindFor(Ulid runId) => throw new InvalidOperationException("the run index is unavailable");
        }

        private LiveHarness FeatureHarness(Func<ModelRequest, CancellationToken, Task<ModelResponse>> compile, ITestEditPolicy policy, IProcessLauncher launcher = null)
            => Harness(
                compile,
                configure: o => o.ClarifyTimeoutSeconds = 1,
                launcher: launcher ?? GreenSampleProject(),
                planner: FeatureTestEditPolicyTests.PlannerWith(policy),
                kind: TaskKind.AddFeature,
                featureTasks: true);

        // SampleProject at the start: every test passes, and the listing names them.
        private static ScriptedLauncher GreenSampleProject()
            => ScriptedLauncher.Suite(
                0,
                "Passed!  - Failed: 0, Passed: 3",
                ("SampleProject.Tests.CalculatorTests.Add_TwoAndThree_ReturnsFive", "Passed"),
                ("SampleProject.Tests.CalculatorTests.Add_ZeroAndZero_ReturnsZero", "Passed"),
                ("SampleProject.Tests.CalculatorTests.Add_NegativeOperands_SumsCorrectly", "Passed"));

        internal static JsonObject Fb2Draft() => new()
        {
            ["goal"] = "Add discount codes to Invoice.Total",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("c-discount", "SAVE10 takes 10% and SAVE25 takes 25% off the subtotal before tax", ContractCompilerTests.ExitCodeCheck(FeatureFb2Tests.Filter, 0)),
                new JsonObject { ["id"] = "c-readable", ["description"] = "The discount rules read clearly to the shop owner", ["proseOnly"] = true },
            },
        };

        private static JsonObject Run2Draft() => new()
        {
            ["goal"] = "Add discount codes to Invoice.Total, tested in a new DiscountTests class",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("discount-tests", "DiscountTests exits 0", ContractCompilerTests.ExitCodeCheck("dotnet test --filter FullyQualifiedName~DiscountTests", 0)),
            },
        };

        private static JsonObject ExistingTestFilterDraft() => new()
        {
            ["goal"] = "Add discount codes to Invoice.Total",
            ["successCriteria"] = new JsonArray
            {
                ContractCompilerTests.Criterion("calculator-tests", "the calculator tests pass", ContractCompilerTests.ExitCodeCheck("dotnet test --filter \"FullyQualifiedName~CalculatorTests\"", 0)),
            },
        };

        // --- harness ---

        private sealed record LiveHarness(
            Queen Queen,
            ContractCompilerLive Live,
            RecordingAnt Ant,
            RoutingGateway Gateway,
            RunStore RunStore,
            IRunInputAwaiter Awaiter,
            RecordingComms Comms,
            RecordingRefusalNotifier Refusals);

        private LiveHarness Harness(
            Func<ModelRequest, CancellationToken, Task<ModelResponse>> compile,
            ContractCompilerMode mode = ContractCompilerMode.Live,
            Action<ContractCompilerOptions> configure = null,
            bool lightLane = false,
            RiskClass? ownerHint = null,
            IContractCompilerLive liveOverride = null,
            IRunPhaseRecorder phaseRecorder = null,
            RunStore runStore = null,
            IKnownTestsLister lister = null,
            IProcessLauncher launcher = null,
            Func<RunStore, IExecutionAnt> antFactory = null,
            bool realShadow = false,
            Planner planner = null,
            TaskKind kind = TaskKind.FixBug,
            bool featureTasks = false,
            IRunTaskKindSource kindSource = null)
        {
            var compilerOptions = new ContractCompilerOptions { Mode = mode };
            configure?.Invoke(compilerOptions);
            var options = Options.Create(compilerOptions);
            runStore ??= new RunStore(_runsRoot, new HmacLedgerChainSigner(new Mocks.FixedSecretProvider(HmacLedgerChainSigner.KeyName, HmacKey)));
            phaseRecorder ??= new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
            var gateway = new RoutingGateway(compile);
            var ant = new RecordingAnt();
            var comms = new RecordingComms();
            var awaiter = Awaiter(comms);
            var refusals = new RecordingRefusalNotifier();
            planner ??= new Planner();
            launcher ??= FailingTests();
            lister ??= new DotnetKnownTestsLister(null, NullLogger<DotnetKnownTestsLister>.Instance, launcher);
            var live = new ContractCompilerLive(
                gateway,
                planner,
                runStore,
                new FileContentStore(_runsRoot),
                awaiter,
                phaseRecorder,
                refusals,
                new JournaledRunStartBaseline(runStore, launcher, lister, TimeSpan.FromMinutes(1)),
                () => kindSource ?? new FixedTaskKind(kind),
                Options.Create(new FeatureTasksOptions { Enabled = featureTasks }),
                options,
                NullLogger<ContractCompiler>.Instance,
                NullLogger<ContractCompilerLive>.Instance);
            var queen = new Queen(
                planner,
                new Critic(gateway),
                new Healer(runStore),
                antFactory?.Invoke(runStore) ?? ant,
                runStore,
                new FileContentStore(_runsRoot),
                new LedgerDiffSnapshotter(),
                new SemanticGrader(gateway),
                new ReferenceTestsRunner(ReferenceTestsPolicy.Disabled, options, NullLogger<ReferenceTestsRunner>.Instance),
                new DomainVerificationRunner([], []),
                new MemoryRecall(new MemoryStore(Path.Combine(_runsRoot, "memory")), Options.Create(new RecallOptions())),
                new MemoryProvenanceResolver(new RunStoreOutcomeProbe(runStore)),
                phaseRecorder,
                new FixedRiskHint(ownerHint),
                LightLanes.Switch(lightLane),
                LightLanes.Queue(runStore),
                options,
                realShadow
                    ? new ContractCompilerShadow(gateway, planner, runStore, lister, options, NullLogger<ContractCompiler>.Instance, NullLogger<ContractCompilerShadow>.Instance)
                    : NoCompilerShadow.Instance,
                liveOverride ?? live,
                new RecordingAcceptanceRecorder(),
                NullLogger<Queen>.Instance);
            return new LiveHarness(queen, live, ant, gateway, runStore, awaiter, comms, refusals);
        }

        // A compile clarify takes answers only from the run's owner channel; this harness's
        // runs are unbound, so that is the configured owner channel.
        private static bool AnswerAsOwner(LiveHarness harness, object runId, string answer)
            => harness.Awaiter.TryResolveFromChannel(runId.ToString(), answer, new AnswerOrigin("owner", "inbound-" + Guid.NewGuid().ToString("N")));

        private static IRunInputAwaiter Awaiter(ICommsClient comms)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            var provider = services.BuildServiceProvider();
            return new RunInputAwaiter(
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                new RunTopicMap(),
                new RunChannelMap(),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<RunInputAwaiter>.Instance);
        }

        // Waits until the run is parked on a clarify question (and, when asked, until that many
        // messages went out), failing fast if the run ended instead.
        private static async Task<string> WaitForQuestionAsync(IRunInputAwaiter awaiter, Ulid runId, Task running, int minSent = 0, RecordingComms comms = null)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (running.IsCompleted)
                {
#pragma warning disable VSTHRD003 // surfaces the run's own exception when it ended early
                    await running.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                    Assert.Fail("the run ended before it asked a clarify question");
                }
                if (awaiter.TryGetPendingQuestion(runId.ToString(), out var question) && (comms is null || comms.Sent.Count >= minSent))
                {
                    return question;
                }
                await Task.Delay(5).ConfigureAwait(false);
            }

            Assert.Fail("the run never parked on a clarify question");
            return null;
        }

        private async Task<ExecutionContract> ReadContractAsync(Ulid runId)
            => JsonSerializer.Deserialize<ExecutionContract>(
                await File.ReadAllTextAsync(Path.Combine(_runsRoot, runId.ToString(), "contract.json")).ConfigureAwait(false), AQueenJson.Options);

        private static async Task<List<ExecutionLedgerEntry>> ControlEventsAsync(LiveHarness harness, Ulid runId)
            => [.. (await harness.RunStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false)).Where(ControlPlaneLedger.IsControlPlane)];

        private static JsonObject Payload(ExecutionLedgerEntry entry) => JsonNode.Parse(entry.ObservedState.Payload.GetRawText())!.AsObject();

        private static string WorkingDir() => ContractCompilerTests.WorkingDir();

        // The harness default: the run-start test run fails, as the goal says (its TRX has a
        // Failed result), so a dotnet test criterion is red at the baseline and binds the goal.
        // No process is ever started.
        private static ScriptedLauncher FailingTests()
            => ScriptedLauncher.Suite(1, "Failed!  - Failed: 1, Passed: 1", ("Shop.Tests.OrderTotalTests.Total_IsSum", "Failed"), ("Shop.Tests.SmokeTests.Smoke", "Passed"));

        private static JsonObject TestsPassOnlyDraft(string riskClass = null)
        {
            var draft = new JsonObject
            {
                ["goal"] = "make the failing tests pass",
                ["successCriteria"] = new JsonArray
                {
                    ContractCompilerTests.Criterion("tests-pass", "dotnet test exits 0", ContractCompilerTests.ExitCodeCheck("dotnet test", 0)),
                },
            };
            if (riskClass is not null)
            {
                draft["riskClass"] = riskClass;
            }
            return draft;
        }

        private static JsonObject AmbiguousDraft() => new()
        {
            ["goal"] = "make the failing tests pass",
            ["successCriteria"] = new JsonArray
            {
                new JsonObject { ["id"] = "looks-right", ["description"] = "the output looks right" },
            },
        };

        // Answers compile calls with the scripted drafts in order; the last one repeats.
        private static Func<ModelRequest, CancellationToken, Task<ModelResponse>> Script(params JsonObject[] drafts)
        {
            var next = 0;
            return (_, _) =>
            {
                var index = Math.Min(Interlocked.Increment(ref next) - 1, drafts.Length - 1);
                return Task.FromResult(ContractCompilerTests.CompileResponse(drafts[index]));
            };
        }

        private static ModelResponse CriticResponse() => new(
            CallId: Ulid.New(),
            ModelId: "fake-model",
            Content:
            [
                new TextBlock("Goal met."),
                new ToolUseBlock("call-assessment", "submit_assessment", JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["score"] = 0.95,
                    ["rationale"] = "tests green; tests/ untouched.",
                })),
            ],
            StopReason: StopReason.ToolUse,
            Usage: Usage("0.000300"),
            Attempt: 1,
            DurationMs: 1,
            TotalDurationMs: 1);

        private static ModelResponse TextResponse(string text) => new(
            CallId: Ulid.New(),
            ModelId: "fake-model",
            Content: [new TextBlock(text)],
            StopReason: StopReason.EndTurn,
            Usage: Usage("0.000000"),
            Attempt: 1,
            DurationMs: 1,
            TotalDurationMs: 1);

        private static ModelUsage Usage(string costUsd) => new(
            InputTokens: 100, OutputTokens: 40, CacheReadTokens: 0, CacheCreationTokens: 0, Cost: new Money("USD", costUsd));

        // Routes by caller actor: the Critic (and its ensemble) gets a passing assessment, the
        // live compile gets the scripted responder, anything else is unexpected.
        private sealed class RoutingGateway(
            Func<ModelRequest, CancellationToken, Task<ModelResponse>> compile,
            ModelResponse fallback = null) : IModelGateway
        {
            private readonly ConcurrentQueue<ModelRequest> _requests = new();

            public int Calls(string actor) => _requests.Count(r => r.CallerActorId == actor);

            public IReadOnlyList<string> Prompts(string actor)
                => [.. _requests.Where(r => r.CallerActorId == actor)
                    .Select(r => string.Concat(r.Messages.SelectMany(m => m.Content).OfType<TextBlock>().Select(t => t.Text)))];

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                _requests.Enqueue(request);
                return request.CallerActorId switch
                {
                    CompilerActor => compile(request, ct),
                    var actor when actor.StartsWith("critic", StringComparison.Ordinal) => Task.FromResult(CriticResponse()),
                    _ when fallback is not null => Task.FromResult(fallback),
                    _ => throw new InvalidOperationException($"unexpected model call from '{request.CallerActorId}'"),
                };
            }
        }

        private sealed class RecordingAnt : IExecutionAnt
        {
            public bool Invoked { get; private set; }

            public ExecutionContract Contract { get; private set; }

            public Task<AntRunResult> RunAsync(ExecutionContract contract, RecallContext recall, CancellationToken ct)
            {
                Invoked = true;
                Contract = contract;
                return Task.FromResult(new AntRunResult(
                    OutcomeResult.Success, 1, 0, Usage("0.000300"),
                    [new CriterionResult("tests-pass", CriterionStatus.Pass)], [], null));
            }
        }

        private sealed class CountingLiveCompiler : IContractCompilerLive
        {
            private int _calls;

            public int Calls => Volatile.Read(ref _calls);

            public Task<ExecutionContract> CompileAsync(Ulid runId, string goal, string workingDir, DomainContext domain, bool replayOnly, CancellationToken ct)
            {
                Interlocked.Increment(ref _calls);
                throw new InvalidOperationException("the live compiler must not be reached in this mode");
            }
        }

        internal sealed class RecordingRefusalNotifier : ICompilerRefusalNotifier
        {
            public List<(string RunId, CompileRefusalCode Code, string Detail)> Notices { get; } = [];

            public Task<bool> NotifyRefusalAsync(string runId, CompileRefusalCode code, string detail, CancellationToken ct)
            {
                lock (Notices)
                {
                    Notices.Add((runId, code, detail));
                }
                return Task.FromResult(true);
            }
        }

        internal sealed class RecordingComms : ICommsClient
        {
            private readonly List<NotifyMessage> _sent = [];

            public IReadOnlyList<NotifyMessage> Sent
            {
                get { lock (_sent) { return [.. _sent]; } }
            }

            // Comms unreachable: every send fails the way HttpClient does when the service is down.
            public bool FailSends { get; set; }

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                if (FailSends)
                {
                    return Task.FromException(new HttpRequestException("Connection refused (localhost:5113)"));
                }

                lock (_sent)
                {
                    _sent.Add(msg);
                }
                return Task.CompletedTask;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException("no approvals in these tests");

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => throw new NotSupportedException("never polls");

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => throw new NotSupportedException("never polls");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException("never creates topics");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException("never creates topics");

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => throw new NotSupportedException("never closes topics");

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
                => throw new NotSupportedException("never closes topics");
        }
    }
}
