using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants;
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
            Assert.IsTrue(harness.Awaiter.TryResolve(runId.ToString(), "Use dotnet test as the check."));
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
            CollectionAssert.AreEqual(new[] { ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ContractCompiled }, events.Select(e => e.ObservedState.SchemaRef).ToArray());
            Assert.AreEqual(1, Payload(events[0])["round"]?.GetValue<int>());
            Assert.IsTrue(Payload(events[0])["questions_ref"]?.GetValue<string>().StartsWith("sha256:", StringComparison.Ordinal));
            Assert.AreEqual(1, Payload(events[1])["clarify_rounds"]?.GetValue<int>());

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
            Assert.IsTrue(harness.Awaiter.TryResolve(runId.ToString(), "It should look right."));
            await WaitForQuestionAsync(harness.Awaiter, runId, running, minSent: 2, comms: harness.Comms).ConfigureAwait(false);
            Assert.IsTrue(harness.Awaiter.TryResolve(runId.ToString(), "Still: it should look right."));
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
                new[] { ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ContractRefused },
                events.Select(e => e.ObservedState.SchemaRef).ToArray());
            Assert.AreEqual("ambiguity_unresolved", Payload(events[2])["reason_code"]?.GetValue<string>());
            Assert.AreEqual(2, Payload(events[2])["clarify_rounds"]?.GetValue<int>());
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
            StringAssert.Contains(refused.Detail, nameof(InvalidOperationException));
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
            Assert.IsTrue(resumed.Awaiter.TryResolve(runId.ToString(), "Use dotnet test as the check."));
            var outcome = await drive.ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, compilesBeforeAnswer, "round 0 is replayed from the journal, not recompiled");
            Assert.AreEqual(1, resumed.Gateway.Calls(CompilerActor), "only round 1 compiles live");
            Assert.AreEqual(1, resumed.Comms.Sent.Count, "the unanswered question is asked again");
            Assert.AreEqual(OutcomeResult.Success, outcome.Result);
            CollectionAssert.AreEqual(new[] { "tests-pass" }, resumed.Ant.Contract.SuccessCriteria.Select(c => c.Id).ToArray());
            var events = await ControlEventsAsync(resumed, runId).ConfigureAwait(false);
            CollectionAssert.AreEqual(
                new[] { ControlPlaneLedger.ClarifyRequested, ControlPlaneLedger.ContractCompiled },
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
            Assert.IsTrue(clarifyHarness.Awaiter.TryResolve(clarified.RunId, "Use dotnet test as the check."));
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
            RunStore runStore = null)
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
            var planner = new Planner();
            var live = new ContractCompilerLive(
                gateway,
                planner,
                runStore,
                new FileContentStore(_runsRoot),
                awaiter,
                phaseRecorder,
                refusals,
                options,
                NullLogger<ContractCompiler>.Instance,
                NullLogger<ContractCompilerLive>.Instance);
            var queen = new Queen(
                planner,
                new Critic(gateway),
                new Healer(runStore),
                ant,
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
                NoCompilerShadow.Instance,
                liveOverride ?? live,
                NullLogger<Queen>.Instance);
            return new LiveHarness(queen, live, ant, gateway, runStore, awaiter, comms, refusals);
        }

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

            public Task<ExecutionContract> CompileAsync(Ulid runId, string goal, string workingDir, DomainContext domain, CancellationToken ct)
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

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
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
