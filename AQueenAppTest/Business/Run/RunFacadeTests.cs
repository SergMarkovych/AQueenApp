using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    [TestClass]
    public class RunFacadeTests
    {
        private string _workingDir;
        private string _runsRoot;
        private RunQueue _queue;
        private InMemoryRunIndex _index;
        private RunCancellationRegistry _cancellation;
        private StubRunInputAwaiter _inputAwaiter;
        private RunFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-wd-{Guid.NewGuid():N}");
            DotNetFolders.Seed(Directory.CreateDirectory(_workingDir).FullName);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");

            _queue = new RunQueue();
            _index = new InMemoryRunIndex(TimeProvider.System);
            _cancellation = new RunCancellationRegistry(_index);
            _inputAwaiter = new StubRunInputAwaiter();
            _facade = new RunFacade(
                _index, _queue, new RunStore(_runsRoot), _cancellation, _inputAwaiter, StubWorkingDirPolicy.Unconfigured,
                new InMemoryProjectStore(TimeProvider.System), AQueen.Tests.TestBase.PhaseRecorders.For(new RunStore(_runsRoot)),
                AQueen.Tests.TestBase.PauseServices.For(_index, new RunStore(_runsRoot), _queue), NullLogger<RunFacade>.Instance);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task StartRunAsync_ValidRequest_RegistersPendingAndEnqueues()
        {
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            Assert.IsTrue(result.IsSuccess, "Expected success for a valid request.");
            Assert.IsFalse(string.IsNullOrEmpty(result.Value.RunId));
            Assert.AreEqual(RunStatus.Pending, result.Value.Status);

            // The run id was enqueued for background execution.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            string dequeued = null;
            await foreach (var id in _queue.DequeueAllAsync(cts.Token).ConfigureAwait(false))
            {
                dequeued = id;
                break;
            }
            Assert.AreEqual(result.Value.RunId, dequeued);
        }

        [TestMethod]
        public async Task StartRunAsync_MissingGoal_Fails()
        {
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "   ",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN001", result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_NonExistentWorkingDir_Fails()
        {
            var result = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}"),
            }).ConfigureAwait(false);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN002", result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_WorkingDirOutsideAllowedRoots_FailsWithoutRegisteringOrEnqueuing()
        {
            // Retrieve — a facade whose working-dir policy rejects every directory.
            var facade = new RunFacade(
                _index, _queue, new RunStore(_runsRoot), _cancellation, _inputAwaiter, new StubWorkingDirPolicy(WorkingDirVerdict.OutsideRoots),
                new InMemoryProjectStore(TimeProvider.System), AQueen.Tests.TestBase.PhaseRecorders.For(new RunStore(_runsRoot)),
                AQueen.Tests.TestBase.PauseServices.For(_index, new RunStore(_runsRoot), _queue), NullLogger<RunFacade>.Instance);

            // Capture
            var result = await facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirNotAllowed, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "workingDir is outside the allowed roots");
            Assert.AreEqual(0, _index.GetAll().Count, "a rejected run must not be registered");

            string dequeued = null;
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            try
            {
                await foreach (var id in _queue.DequeueAllAsync(cts.Token).ConfigureAwait(false))
                {
                    dequeued = id;
                    break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            Assert.IsNull(dequeued, "a rejected run must not be enqueued");
        }

        [TestMethod]
        public async Task StartRunAsync_GuardOn_MissingDirOutsideRoots_FailsAsOutsideNotAsMissing()
        {
            // Retrieve — the guard admits only _workingDir; the requested dir is outside AND absent.
            var facade = FacadeWithRoots(_workingDir);
            var outsideMissing = Path.Combine(Path.GetTempPath(), $"aqueen-outside-{Guid.NewGuid():N}");

            // Capture
            var result = await facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = outsideMissing,
            }).ConfigureAwait(false);

            // Assert — no existence oracle for paths outside the roots.
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.WorkingDirNotAllowed, result.Error.Code);
        }

        [TestMethod]
        public async Task StartRunAsync_GuardOn_MissingDirInsideRoot_FailsAsMissing()
        {
            // Retrieve
            var facade = FacadeWithRoots(_workingDir);

            // Capture
            var result = await facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = Path.Combine(_workingDir, "not-created"),
            }).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN002", result.Error.Code);
        }

        private RunFacade FacadeWithRoots(params string[] roots)
            => new(
                _index, _queue, new RunStore(_runsRoot), _cancellation, _inputAwaiter,
                new WorkingDirPolicy(Options.Create(new RunWorkspaceOptions { AllowedWorkingRoots = [.. roots] }), StubWorkingDirPolicy.TestRunsRoot),
                new InMemoryProjectStore(TimeProvider.System), AQueen.Tests.TestBase.PhaseRecorders.For(new RunStore(_runsRoot)),
                AQueen.Tests.TestBase.PauseServices.For(_index, new RunStore(_runsRoot), _queue), NullLogger<RunFacade>.Instance);

        [TestMethod]
        public async Task StartRunAsync_UndefinedRunMode_FailsAndRegistersNothing()
        {
            // Arrange
            var request = new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
                RunMode = (RunMode)99,
            };

            // Act
            var result = await _facade.StartRunAsync(request).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.UnknownRunMode, result.Error.Code);
            Assert.AreEqual("runMode is not a known mode: 99", result.Error.Message);
            Assert.AreEqual(0, _index.GetAll().Count, "A rejected run must not be registered.");
        }

        [TestMethod]
        public async Task GetRunAsync_UnknownRunId_Fails404()
        {
            var result = await _facade.GetRunAsync("01HV0M5W2K7Z3PXY7ZB9C0NTR1").ConfigureAwait(false);

            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual("ERRRUN404", result.Error.Code);
        }

        [TestMethod]
        public async Task GetRunAsync_AfterStart_ReturnsPendingRecord()
        {
            var started = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            var result = await _facade.GetRunAsync(started.Value.RunId).ConfigureAwait(false);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(started.Value.RunId, result.Value.RunId);
            Assert.AreEqual(RunStatus.Pending, result.Value.Status);
            Assert.AreEqual("make the tests pass", result.Value.Goal);
            Assert.IsNull(result.Value.Outcome);
        }

        [TestMethod]
        public async Task GetLedgerAsync_NoLedgerFileYet_ReturnsEmptyList()
        {
            var started = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);

            var result = await _facade.GetLedgerAsync(started.Value.RunId).ConfigureAwait(false);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(0, result.Value.Count);
        }

        [TestMethod]
        public async Task GetLedgerAsync_CancelledWhileWaitingOnAMissingLedger_Throws()
        {
            // Arrange — the run tree exists but ledger.jsonl does not, so the read waits out
            // the missing-file retry budget unless the caller's token aborts it.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            Directory.CreateDirectory(Path.Combine(_runsRoot, runId));
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync().ConfigureAwait(false);

            // Act + Assert
            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await _facade.GetLedgerAsync(runId, cts.Token).ConfigureAwait(false)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task GetLedgerAsync_TolerantOfTornFinalLine_CarryingMalformedUlid()
        {
            // Arrange — one valid entry, then a final line that is well-formed JSON with a
            // malformed ULID: a torn tail, which the ledger reader may skip.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteLedgerAsync(runId, LedgerLine(runId, 1), MalformedUlidLedgerLine(runId, 2)).ConfigureAwait(false);

            // Act
            var result = await _facade.GetLedgerAsync(runId).ConfigureAwait(false);

            // Assert — the earlier entry survives, the torn tail is dropped.
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(1, result.Value.Count);
            Assert.AreEqual(1, result.Value[0].StepNumber);
        }

        [TestMethod]
        public async Task GetLedgerAsync_FailsLoud_OnMalformedUlidInMiddleLine()
        {
            // Arrange — the same malformed line in a NON-final position. ledger.jsonl is the
            // execution-truth artifact: mid-file corruption must throw, never be served as a
            // success with a silently missing entry.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteLedgerAsync(runId, MalformedUlidLedgerLine(runId, 1), LedgerLine(runId, 2)).ConfigureAwait(false);

            // Act + Assert
            await Assert.ThrowsExactlyAsync<JsonException>(
                async () => await _facade.GetLedgerAsync(runId).ConfigureAwait(false)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task CancelAsync_UnknownRunId_FailsNotFound()
        {
            // Arrange
            const string unknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

            // Act
            var result = await _facade.CancelAsync(unknownRunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        [DataRow(RunStatus.Succeeded)]
        [DataRow(RunStatus.Failed)]
        [DataRow(RunStatus.Stopped)]
        public async Task CancelAsync_TerminalRun_FailsConflict_AndCancelsNothing(RunStatus terminal)
        {
            // Arrange — a terminal run whose (stale) registry entry would show a cancel.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _index.Get(runId).Status = terminal;
            var token = _cancellation.Register(runId, CancellationToken.None);

            // Act
            var result = await _facade.CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.Conflict, result.Error.Code);
            Assert.IsFalse(token.IsCancellationRequested, "A terminal run must not be cancelled.");
        }

        [TestMethod]
        public async Task CancelAsync_RunningRun_CancelsItsRegisteredToken()
        {
            // Arrange — the executor has marked the run Running and registered its token.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            var token = _cancellation.Register(runId, CancellationToken.None);

            // Act
            var result = await _facade.CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(runId, result.Value.RunId);
            Assert.AreEqual(RunStatus.Running, result.Value.Status);
            Assert.IsTrue(token.IsCancellationRequested, "The run's per-run token must be cancelled.");
        }

        [TestMethod]
        public async Task CancelAsync_PendingRun_IsStoppedImmediately_AndNoLongerActive()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.CancelAsync(runId).ConfigureAwait(false);
            var active = await _facade.GetRunsAsync(activeOnly: true).ConfigureAwait(false);

            // Assert — AB#827: no runner is needed to stop a queued run.
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(RunStatus.Stopped, result.Value.Status, "the response reports the run's new status");
            var record = _index.Get(runId);
            Assert.AreEqual(RunStatus.Stopped, record.Status);
            Assert.AreEqual(RunInterruption.StoppedReason, record.Error, "an owner stop, not a resumable interruption");
            Assert.IsNotNull(record.CompletedAt);
            Assert.IsFalse(active.Value.Any(r => r.RunId == runId), "a stopped run is not counted active");
        }

        [TestMethod]
        public async Task CancelAsync_InterruptedRunWaitingToResume_IsStoppedForGood()
        {
            // Arrange — stopped by a host restart; the startup scan re-queues such a run.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, RunInterruption.InterruptedReason, RunStopReason.HostRestart);

            // Act
            var result = await _facade.CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, "an interrupted run is live, so it can be stopped");
            Assert.AreEqual(RunStatus.Stopped, result.Value.Status);
            Assert.AreEqual(RunInterruption.StoppedReason, _index.Get(runId).Error, "no longer resumable");
            Assert.IsFalse(_index.MarkRunning(runId), "the executor's later claim must fail");
        }

        [TestMethod]
        public async Task GetRunsAsync_ActiveOnly_CountsAnInterruptedRunAsActive()
        {
            // Arrange
            var interrupted = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkRunning(interrupted);
            _index.MarkStopped(interrupted, RunInterruption.InterruptedReason, RunStopReason.HostRestart);
            var ownerStopped = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkStopped(ownerStopped, RunInterruption.StoppedReason, RunStopReason.Owner);

            // Act
            var active = await _facade.GetRunsAsync(activeOnly: true).ConfigureAwait(false);

            // Assert
            var ids = active.Value.Select(r => r.RunId).ToList();
            CollectionAssert.Contains(ids, interrupted, "it will run again unless stopped");
            CollectionAssert.DoesNotContain(ids, ownerStopped);
        }

        [TestMethod]
        public async Task CancelAsync_RunningRunWithNoExecutor_IsStoppedImmediately()
        {
            // Arrange — AB#828: Running in the index, but nothing in this process holds
            // its token (no executor will ever record its end).
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);

            // Act
            var result = await _facade.CancelAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(RunStatus.Stopped, result.Value.Status);
            Assert.AreEqual(RunStatus.Stopped, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.StoppedReason, _index.Get(runId).Error);
            Assert.IsFalse(_cancellation.Register(runId, CancellationToken.None).IsCancellationRequested,
                "a run stopped outright must not leave a tombstone behind");
        }

        [TestMethod]
        public async Task CancelAsync_RunningRunWithNoExecutor_AppendsStoppedToItsRecordedPhases()
        {
            // Arrange — the run walked Planning and Acting before its executor went away.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            var started = DateTimeOffset.UtcNow.AddMinutes(-5);
            var store = new RunStore(_runsRoot);
            store.WriteProgress(new RunProgress(runId, RunPhase.Acting, started.AddMinutes(1),
            [
                new RunPhaseMark(RunPhase.Planning, started),
                new RunPhaseMark(RunPhase.Acting, started.AddMinutes(1)),
            ]));

            // Act
            await _facade.CancelAsync(runId).ConfigureAwait(false);

            // Assert
            var progress = store.TryReadProgress(Ulid.Parse(runId));
            Assert.AreEqual(RunPhase.Stopped, progress.Phase);
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.Stopped },
                progress.History.Select(m => m.Phase).ToArray(),
                "the stages the run walked are kept");
        }

        [TestMethod]
        public async Task AnswerAsync_UnknownRunId_FailsNotFound()
        {
            // Arrange
            const string unknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

            // Act
            var result = await _facade.AnswerAsync(unknownRunId, "staging").ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public async Task AnswerAsync_BlankAnswer_FailsAnswerRequired_AndResolvesNothing(string answer)
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _inputAwaiter.Park(runId, "Which environment?");

            // Act
            var result = await _facade.AnswerAsync(runId, answer).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.AnswerRequired, result.Error.Code);
            Assert.AreEqual(0, _inputAwaiter.Resolved.Count, "A blank answer must never resume the run.");
        }

        [TestMethod]
        public async Task AnswerAsync_CompileClarify_IsForbidden_AndResolvesNothing()
        {
            // Arrange: ADR-0022 Phase 4, a Live compile clarify; the HTTP API has no auth yet.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _inputAwaiter.ParkOwnerOnly(runId, "Which test fails today?");

            // Act
            var result = await _facade.AnswerAsync(runId, "also add a test for X").ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.OwnerChannelOnly, result.Error.Code);
            Assert.AreEqual(0, _inputAwaiter.Resolved.Count);
        }

        [TestMethod]
        public async Task AnswerAsync_NoPendingQuestion_FailsConflict()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.AnswerAsync(runId, "staging").ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.Conflict, result.Error.Code);
        }

        [TestMethod]
        public async Task AnswerAsync_PendingQuestion_ResolvesTheRunWithTheAnswer()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _inputAwaiter.Park(runId, "Which environment?");

            // Act
            var result = await _facade.AnswerAsync(runId, "staging").ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(1, _inputAwaiter.Resolved.Count);
            Assert.AreEqual((runId, "staging"), _inputAwaiter.Resolved[0]);
        }

        [TestMethod]
        public async Task GetRunAsync_ParkedRun_SurfacesThePendingQuestion()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);
            _inputAwaiter.Park(runId, "Which environment?");

            // Act
            var result = await _facade.GetRunAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("Which environment?", result.Value.PendingQuestion);
        }

        [TestMethod]
        public async Task GetRunsAsync_SurfacesPendingQuestionOnlyOnTheParkedRun()
        {
            // Arrange
            var parked = await StartedRunIdAsync().ConfigureAwait(false);
            var other = await StartedRunIdAsync().ConfigureAwait(false);
            _inputAwaiter.Park(parked, "Which environment?");

            // Act
            var result = await _facade.GetRunsAsync().ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("Which environment?", result.Value.Single(r => r.RunId == parked).PendingQuestion);
            Assert.IsNull(result.Value.Single(r => r.RunId == other).PendingQuestion);
        }

        private async Task<string> StartedRunIdAsync()
        {
            var started = await _facade.StartRunAsync(new RunRequestDto
            {
                Goal = "make the tests pass",
                WorkingDir = _workingDir,
            }).ConfigureAwait(false);
            return started.Value.RunId;
        }

        private async Task WriteLedgerAsync(string runId, params string[] lines)
        {
            var dir = Path.Combine(_runsRoot, runId);
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(
                Path.Combine(dir, "ledger.jsonl"), string.Join("\n", lines) + "\n").ConfigureAwait(false);
        }

        private static string LedgerLine(string runId, int stepNumber)
            => JsonSerializer.Serialize(MinimalLedgerEntry(runId, stepNumber), AQueenJson.Options);

        private static string MalformedUlidLedgerLine(string runId, int stepNumber)
        {
            var entry = MinimalLedgerEntry(runId, stepNumber);
            return JsonSerializer.Serialize(entry, AQueenJson.Options)
                .Replace(entry.EntryId.Value, "01HV0M5W2K7Z3PXY7ZB9C0NTRI");
        }

        private static ExecutionLedgerEntry MinimalLedgerEntry(string runId, int stepNumber)
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: Ulid.Parse(runId),
                TaskId: Ulid.New(),
                ContractId: Ulid.New(),
                StepNumber: stepNumber,
                ActorId: "ide-ant",
                ObservedState: new Observation("v1-ide-observation", empty),
                Interpretation: new Interpretation("(empty)", []),
                ChosenAction: new AgentAction(ActionKind.ReadFile, empty),
                RejectedActions: [],
                ExpectedResult: new Expectation("none", empty),
                ActualResult: new ActionResult(ActionResultStatus.Ok, empty, null, 0),
                VerificationResult: new Verification(VerificationStatus.Partial, "none", []),
                Confidence: 1.0m,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                StartedAt: now,
                FinishedAt: now);
        }
    }
}
