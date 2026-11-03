using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#537: on host startup, RunResumptionService re-enqueues runs that were
    // interrupted by a previous shutdown/kill so the executor re-drives them via
    // the AB#528 journal replay. The resumable predicate is the load-bearing logic:
    //   (Status == Running) OR (Status == Stopped AND Error == "Interrupted")
    //   AND journal.jsonl exists AND outcome.json does NOT exist.
    // Terminal runs (Succeeded/Failed), owner-stops, never-started runs (no journal),
    // and already-finished runs (outcome present) must NOT be re-enqueued — a spurious
    // resume would re-drive a completed run at every host startup.
    [TestClass]
    public class RunResumptionServiceTests
    {
        private string _runsRoot;
        private RunStore _store;
        private SeedableIndex _index;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-resume-{Guid.NewGuid():N}");
            _store = SignedRunStores.Create(_runsRoot);
            _index = new SeedableIndex();
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task Scan_EnqueuesOnlyResumableRuns()
        {
            // Retrieve — one run per scenario, seeded into the index + run tree.
            var running = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            var interrupted = await Seed(RunStatus.Stopped, "Interrupted", journal: true, outcome: false).ConfigureAwait(false);
            var ownerStopped = await Seed(RunStatus.Stopped, "Stopped", journal: true, outcome: false).ConfigureAwait(false);
            var succeeded = await Seed(RunStatus.Succeeded, null, journal: true, outcome: true).ConfigureAwait(false);
            var failed = await Seed(RunStatus.Failed, "boom", journal: true, outcome: false).ConfigureAwait(false);
            var runningNoJournal = await Seed(RunStatus.Running, null, journal: false, outcome: false).ConfigureAwait(false);
            var runningHasOutcome = await Seed(RunStatus.Running, null, journal: true, outcome: true).ConfigureAwait(false);

            var queue = new RunQueue();

            // Capture — run the one-shot startup scan, then drain everything queued.
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert — exactly the two genuinely-mid-flight runs, nothing else.
            CollectionAssert.AreEquivalent(
                new[] { running, interrupted },
                enqueued,
                "Only Running and Stopped+Interrupted runs with a journal and no outcome are resumable.");
            CollectionAssert.DoesNotContain(enqueued, ownerStopped, "Owner-requested stop must not resume.");
            CollectionAssert.DoesNotContain(enqueued, succeeded, "A succeeded run must not resume.");
            CollectionAssert.DoesNotContain(enqueued, failed, "A failed run must not resume.");
            CollectionAssert.DoesNotContain(enqueued, runningNoJournal, "A run that never started (no journal) must not resume.");
            CollectionAssert.DoesNotContain(enqueued, runningHasOutcome, "A run with an outcome (finished) must not resume.");
        }

        [TestMethod]
        public async Task Scan_ClosesRunningRunsItDoesNotResume_AsFailedNotResumable_AndLeavesTheRest()
        {
            // Arrange — AB#828: Running rows nothing will drive again, beside rows the scan
            // must leave exactly as they are.
            var resumable = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            var interrupted = await Seed(RunStatus.Stopped, RunInterruption.InterruptedReason, journal: true, outcome: false).ConfigureAwait(false);
            var neverStarted = await Seed(RunStatus.Running, error: null, journal: false, outcome: false).ConfigureAwait(false);
            var finishedOnDisk = await Seed(RunStatus.Running, error: null, journal: true, outcome: true).ConfigureAwait(false);
            var pending = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false).ConfigureAwait(false);
            var ownerStopped = await Seed(RunStatus.Stopped, RunInterruption.StoppedReason, journal: true, outcome: false).ConfigureAwait(false);
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert — AB#838: the recent Pending row is re-enqueued too.
            CollectionAssert.AreEquivalent(new[] { resumable, interrupted, pending }, enqueued, "resume is unchanged");
            Assert.AreEqual(RunStatus.Running, _index.Get(resumable).Status, "a resumed run stays Running for its executor");
            Assert.AreEqual(RunStatus.Stopped, _index.Get(interrupted).Status);
            Assert.AreEqual(RunInterruption.InterruptedReason, _index.Get(interrupted).Error);
            Assert.AreEqual(RunStatus.Failed, _index.Get(neverStarted).Status, "it has nothing to resume it");
            Assert.AreEqual(RunInterruption.NotResumableReason, _index.Get(neverStarted).Error);
            Assert.AreEqual(RunStatus.Succeeded, _index.Get(finishedOnDisk).Status, "it had recorded its (successful) outcome");
            Assert.IsNotNull(_index.Get(finishedOnDisk).Outcome);

            Assert.AreEqual(RunStatus.Pending, _index.Get(pending).Status, "a re-enqueued Pending row is left for its executor to claim");
            Assert.AreEqual(RunStatus.Stopped, _index.Get(ownerStopped).Status);
            Assert.AreEqual(RunInterruption.StoppedReason, _index.Get(ownerStopped).Error);
        }

        [TestMethod]
        public async Task Scan_ClosedRunWithRecordedPhases_GetsFailedAppendedToThem()
        {
            // Arrange — a crashed run with no journal and no outcome (index still Running)
            // that had recorded two stages.
            var runId = await Seed(RunStatus.Running, error: null, journal: false, outcome: false).ConfigureAwait(false);
            var started = DateTimeOffset.UtcNow.AddHours(-2);
            _store.WriteProgress(new RunProgress(runId, RunPhase.Acting, started.AddMinutes(1),
            [
                new RunPhaseMark(RunPhase.Planning, started),
                new RunPhaseMark(RunPhase.Acting, started.AddMinutes(1)),
            ]));

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            var progress = _store.TryReadProgress(Ulid.Parse(runId));
            Assert.AreEqual(RunPhase.Failed, progress.Phase);
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.Failed },
                progress.History.Select(m => m.Phase).ToArray());
        }

        [TestMethod]
        [DataRow(OutcomeResult.Success, RunStatus.Succeeded)]
        [DataRow(OutcomeResult.Failure, RunStatus.Failed)]
        [DataRow(OutcomeResult.Stopped, RunStatus.Stopped)]
        public async Task Scan_RunningRunWithRecordedOutcome_IsCompletedFromIt(OutcomeResult result, RunStatus expected)
        {
            // Arrange — killed after outcome.json was written but before the index was.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await _store.AppendLedgerEntryAsync(LedgerEntries.For(Ulid.Parse(runId), 1), CancellationToken.None).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, result), CancellationToken.None).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            var record = _index.Get(runId);
            Assert.AreEqual(expected, record.Status);
            Assert.AreEqual(result, record.Outcome.Result);
            Assert.IsNull(record.Error);
        }

        [TestMethod]
        [DataRow("{\"runId\":\"01K")]
        [DataRow("")]
        [DataRow("{}")]
        public async Task Scan_RunningRunWithUnusableOutcomeFile_IsFailedNotResumable(string contents)
        {
            // Arrange — a torn (WriteOutcomeAsync writes in place), empty, or foreign document.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_store.RunDirectory(Ulid.Parse(runId)), "outcome.json"), contents)
                .ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.NotResumableReason, _index.Get(runId).Error);
        }

        [TestMethod]
        public async Task Scan_GovernedRunWithSuccessOutcomeButNoLedger_IsNotCompleted_AndFailsAsUnbacked()
        {
            // Arrange — a governed run cannot succeed without a step in its ledger; a
            // Success outcome.json with no ledger behind it is not trusted (it may be planted).
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, OutcomeResult.Success), CancellationToken.None).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.OutcomeUnbackedReason, _index.Get(runId).Error);
            Assert.IsNull(_index.Get(runId).Outcome);
        }

        [TestMethod]
        public async Task Scan_GovernedSuccessBackedOnlyByCompilerEvents_FailsAsUnbacked()
        {
            // Arrange — ADR-0022: a step-0 control-plane event (contract.compiled) is not a
            // step, so it cannot back a Success outcome any more than an empty ledger can.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            var payload = System.Text.Json.JsonSerializer.SerializeToElement(new { @event = ControlPlaneLedger.ContractCompiled });
            await _store.AppendLedgerEntryAsync(new ExecutionLedgerEntry(
                EntryId: Ulid.New(), RunId: Ulid.Parse(runId), TaskId: Ulid.Empty, ContractId: Ulid.Empty,
                StepNumber: ControlPlaneLedger.StepNumber, ActorId: ControlPlaneLedger.CompilerActorId,
                ObservedState: new Observation(ControlPlaneLedger.ContractCompiled, payload),
                Interpretation: new Interpretation("contract compiled", []),
                ChosenAction: new AgentAction(ActionKind.AskOwner, payload),
                RejectedActions: [],
                ExpectedResult: new Expectation(ControlPlaneLedger.ContractCompiled, payload),
                ActualResult: new ActionResult(ActionResultStatus.Ok, payload, null, 0),
                VerificationResult: new Verification(VerificationStatus.Pass, "contract compiled", []),
                Confidence: 1m,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                StartedAt: DateTimeOffset.UtcNow,
                FinishedAt: DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, OutcomeResult.Success), CancellationToken.None).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.OutcomeUnbackedReason, _index.Get(runId).Error);
        }

        [TestMethod]
        [DataRow(OutcomeResult.Failure, RunStatus.Failed)]
        [DataRow(OutcomeResult.Stopped, RunStatus.Stopped)]
        public async Task Scan_GovernedRunEndingWithoutAStep_IsCompletedFromItsNonSuccessOutcome(OutcomeResult result, RunStatus expected)
        {
            // Arrange — e.g. stopped by a budget cap or failed verification before any step:
            // an empty ledger is genuine for such a run, and its outcome claims no success.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, result), CancellationToken.None).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(expected, _index.Get(runId).Status);
            Assert.AreEqual(result, _index.Get(runId).Outcome.Result);
        }

        [TestMethod]
        public async Task Scan_APrimeRunWithOutcomeAndNoLedger_IsCompletedFromIt()
        {
            // Arrange — A-prime keeps no ledger, so there is nothing to check its outcome against.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false, mode: RunMode.APrime).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, OutcomeResult.Success), CancellationToken.None).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Succeeded, _index.Get(runId).Status);
        }

        [TestMethod]
        public async Task Scan_APrimeRunWithTamperedOutcome_IsNotCompleted_AndFailsAsUnbacked()
        {
            // Arrange — AB#832: a signed Failure rewritten to Success after the fact.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false, mode: RunMode.APrime).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, OutcomeResult.Failure), CancellationToken.None).ConfigureAwait(false);
            await PlantOutcomeAsync(runId, OutcomeFor(runId, OutcomeResult.Success)).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.OutcomeUnbackedReason, _index.Get(runId).Error);
            Assert.IsNull(_index.Get(runId).Outcome);
        }

        [TestMethod]
        public async Task Scan_APrimeRunWithUnsignedOutcome_IsNotCompleted_AndFailsAsUnbacked()
        {
            // Arrange — no outcome.json.sig: written before AB#832, planted, or the host died
            // between the outcome.json and outcome.json.sig swaps.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false, mode: RunMode.APrime).ConfigureAwait(false);
            await PlantOutcomeAsync(runId, OutcomeFor(runId, OutcomeResult.Success)).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.OutcomeUnbackedReason, _index.Get(runId).Error);
        }

        [TestMethod]
        public async Task Scan_GovernedRunWithVerifyingLedgerButUnsignedOutcome_IsNotCompleted_AndFailsAsUnbacked()
        {
            // Arrange — AB#832: the ledger chain alone no longer vouches for outcome.json.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await _store.AppendLedgerEntryAsync(LedgerEntries.For(Ulid.Parse(runId), 1), CancellationToken.None).ConfigureAwait(false);
            await PlantOutcomeAsync(runId, OutcomeFor(runId, OutcomeResult.Success)).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.OutcomeUnbackedReason, _index.Get(runId).Error);
            Assert.IsNull(_index.Get(runId).Outcome);
        }

        [TestMethod]
        public async Task Scan_GovernedRunWithTamperedOutcome_IsNotCompleted_AndFailsAsUnbacked()
        {
            // Arrange — the signed outcome stays beside a rewritten outcome.json.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await _store.AppendLedgerEntryAsync(LedgerEntries.For(Ulid.Parse(runId), 1), CancellationToken.None).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, OutcomeResult.Failure), CancellationToken.None).ConfigureAwait(false);
            await PlantOutcomeAsync(runId, OutcomeFor(runId, OutcomeResult.Success)).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.OutcomeUnbackedReason, _index.Get(runId).Error);
        }

        [TestMethod]
        public async Task Scan_GovernedRunWithBrokenLedger_StillFailsOnTheLedger_EvenWithASignedOutcome()
        {
            // Arrange — AB#828's ledger check is unchanged: a signed outcome does not excuse it.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await new RunStore(_runsRoot).AppendLedgerEntryAsync(LedgerEntries.For(Ulid.Parse(runId), 1), CancellationToken.None).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(OutcomeFor(runId, OutcomeResult.Success), CancellationToken.None).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — the entry is unsigned, so the ledger fails before the signature is consulted.
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.LedgerFailedReason, _index.Get(runId).Error);
        }

        [TestMethod]
        public async Task Scan_LegacyUnsignedJournal_IsNotResumed_AndFailsOnTheJournal()
        {
            // Arrange — AB#849: an in-flight run whose journal was written before signing. Its
            // ledger verifies, but nothing of its journal is replayed: the run fails instead.
            var runId = Ulid.New();
            _index.Add(runId.Value, RunStatus.Running, error: null);
            await new RunStore(_runsRoot).AppendActivityAsync(
                new ActivityJournalEntry(runId, 0, "baseline", "{}", DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, enqueued.Count, "an unsigned journal is not replayed");
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId.Value).Status);
            Assert.AreEqual(RunInterruption.JournalFailedReason, _index.Get(runId.Value).Error);
        }

        [TestMethod]
        public async Task Scan_ForgedJournalLine_IsNotResumed_AndFailsOnTheJournal()
        {
            // Arrange — AB#849: run code appended a passing verify result with a made-up mac.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            var path = Path.Combine(_store.RunDirectory(Ulid.Parse(runId)), RunStore.JournalFileName);
            var forged = System.Text.Json.Nodes.JsonNode.Parse((await File.ReadAllTextAsync(path).ConfigureAwait(false)).TrimEnd('\n')).AsObject();
            forged["seq"] = 2;
            forged["kind"] = "verify";
            forged["prevMac"] = forged["mac"].GetValue<string>();
            forged["resultJson"] = "{\"exitCode\":0}";
            forged["mac"] = new string('c', 64);
            await File.AppendAllTextAsync(path, forged.ToJsonString() + "\n").ConfigureAwait(false);
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, enqueued.Count);
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.JournalFailedReason, _index.Get(runId).Error);
        }

        [TestMethod]
        public async Task Scan_JournalCutBelowTheLedgersRecordedHead_IsNotResumed_AndFailsOnTheJournal()
        {
            // Arrange — AB#849: step 1's ledger entry records the journal head; run code then
            // empties the journal (a valid, empty chain) and the host dies.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await _store.AppendLedgerEntryAsync(LedgerEntries.For(Ulid.Parse(runId), 1), CancellationToken.None).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_store.RunDirectory(Ulid.Parse(runId)), RunStore.JournalFileName), string.Empty).ConfigureAwait(false);
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, enqueued.Count);
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.JournalFailedReason, _index.Get(runId).Error);
        }

        [TestMethod]
        public async Task Scan_OversizedOutcomeFile_IsNotTrusted_AndTheRunFails()
        {
            // Arrange — a valid outcome padded past the 1 MiB cap (trailing whitespace is valid JSON),
            // with a ledger that would otherwise back it.
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            await _store.AppendLedgerEntryAsync(LedgerEntries.For(Ulid.Parse(runId), 1), CancellationToken.None).ConfigureAwait(false);
            var json = System.Text.Json.JsonSerializer.Serialize(OutcomeFor(runId, OutcomeResult.Success), AQueen.Types.Serialization.AQueenJson.Options);
            await File.WriteAllTextAsync(
                Path.Combine(_store.RunDirectory(Ulid.Parse(runId)), "outcome.json"),
                json + new string(' ', RunStore.MaxOutcomeBytes)).ConfigureAwait(false);

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, _index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.NotResumableReason, _index.Get(runId).Error);
        }

        [TestMethod]
        public async Task Scan_CorruptLedgerOnOneRun_DoesNotStopTheScan_AndBothRunsAreClosed()
        {
            // Arrange — a resumable run whose ledger has a corrupt line mid-file, then a
            // Running run that never started (both still Running in the index).
            var corrupt = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            var ledgerPath = Path.Combine(_store.RunDirectory(Ulid.Parse(corrupt)), "ledger.jsonl");
            await _store.AppendLedgerEntryAsync(LedgerEntries.For(Ulid.Parse(corrupt), 1), CancellationToken.None).ConfigureAwait(false);
            var good = await File.ReadAllTextAsync(ledgerPath).ConfigureAwait(false);
            await File.WriteAllTextAsync(ledgerPath, "{not json\n" + good).ConfigureAwait(false);
            var neverStarted = await Seed(RunStatus.Running, error: null, journal: false, outcome: false).ConfigureAwait(false);
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, enqueued.Count, "a run with an unreadable ledger is not resumed");
            Assert.AreEqual(RunStatus.Failed, _index.Get(corrupt).Status);
            Assert.AreEqual(RunInterruption.LedgerFailedReason, _index.Get(corrupt).Error);
            Assert.AreEqual(RunStatus.Failed, _index.Get(neverStarted).Status, "the scan went on past the corrupt run");
            Assert.AreEqual(RunInterruption.NotResumableReason, _index.Get(neverStarted).Error);
        }

        [TestMethod]
        public async Task Scan_RunCompletedFromItsOutcome_GetsFinishedAppendedToItsPhases()
        {
            // Arrange
            var runId = await Seed(RunStatus.Running, error: null, journal: true, outcome: true).ConfigureAwait(false);
            var started = DateTimeOffset.UtcNow.AddHours(-2);
            _store.WriteProgress(new RunProgress(runId, RunPhase.Memory, started.AddMinutes(1),
            [
                new RunPhaseMark(RunPhase.Planning, started),
                new RunPhaseMark(RunPhase.Memory, started.AddMinutes(1)),
            ]));

            // Act
            await Build(new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            var progress = _store.TryReadProgress(Ulid.Parse(runId));
            Assert.AreEqual(RunPhase.Finished, progress.Phase);
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Memory, RunPhase.Finished },
                progress.History.Select(m => m.Phase).ToArray());
        }

        [TestMethod]
        public async Task Scan_EmptyJournalRun_IsStillResumable()
        {
            // A run whose journal exists but holds no steps yet is mid-flight: it
            // started, was interrupted before journaling anything, and re-driving from
            // step 1 (nothing to replay) is correct.
            var runId = Ulid.New();
            _index.Add(runId.Value, RunStatus.Running, error: null);
            Directory.CreateDirectory(_store.RunDirectory(runId));
            await File.WriteAllTextAsync(Path.Combine(_store.RunDirectory(runId), "journal.jsonl"), string.Empty).ConfigureAwait(false);

            var queue = new RunQueue();
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            Assert.AreEqual(1, enqueued.Count);
            Assert.AreEqual(runId.Value, enqueued[0]);
        }

        [TestMethod]
        public async Task Scan_NoResumableRuns_EnqueuesNothing()
        {
            await Seed(RunStatus.Succeeded, null, journal: true, outcome: true).ConfigureAwait(false);
            await Seed(RunStatus.Stopped, "Stopped", journal: true, outcome: false).ConfigureAwait(false);

            var queue = new RunQueue();
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            Assert.AreEqual(0, enqueued.Count, "No mid-flight run means nothing is re-enqueued.");
        }

        [TestMethod]
        public async Task Scan_EnqueuesEachCandidateExactlyOnce()
        {
            var a = await Seed(RunStatus.Running, null, journal: true, outcome: false).ConfigureAwait(false);
            var b = await Seed(RunStatus.Stopped, "Interrupted", journal: true, outcome: false).ConfigureAwait(false);

            var queue = new RunQueue();
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            Assert.AreEqual(2, enqueued.Count, "Each candidate is enqueued exactly once per startup scan.");
            CollectionAssert.AreEquivalent(new[] { a, b }, enqueued);
        }

        // Re-resume safety: after a host restarts AGAIN mid-resume, the run is still
        // Running / has-journal / no-outcome, so a second scan re-enqueues it. The
        // journal replay makes the re-drive idempotent (proven by IdeAntDurabilityTests),
        // so re-resuming is correct, not a special case.
        [TestMethod]
        public async Task Scan_RunStillMidFlight_ResumesAgainOnNextStartup()
        {
            var runId = await Seed(RunStatus.Running, null, journal: true, outcome: false).ConfigureAwait(false);

            var firstQueue = new RunQueue();
            await Build(firstQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(1, (await DrainAsync(firstQueue).ConfigureAwait(false)).Count);

            // Simulate a second restart with a fresh queue; index + disk state unchanged.
            var secondQueue = new RunQueue();
            await Build(secondQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var second = await DrainAsync(secondQueue).ConfigureAwait(false);

            Assert.AreEqual(1, second.Count, "A still-mid-flight run is re-resumed on the next startup.");
            Assert.AreEqual(runId, second[0]);
        }

        // AB#729: a resumed run is re-bound to its project channel by reverse-mapping
        // its persisted WorkingDir through ProjectChannels, so its outbound (approval /
        // notify) keeps going to the project channel after a host restart instead of
        // falling back to the single configured channel.
        [TestMethod]
        public async Task Resume_RebindsChannelFromWorkingDir()
        {
            // Retrieve — a mid-flight run persisted with WorkingDir D:\Git\Comms.
            var runId = await Seed(RunStatus.Running, null, journal: true, outcome: false, workingDir: @"D:\Git\Comms")
                .ConfigureAwait(false);
            var channelMap = new RunChannelMap();
            var options = new InboxConsumerOptions
            {
                ProjectChannels = new(StringComparer.Ordinal)
                {
                    ["comms"] = @"D:\Git\Comms",
                    ["aqueen"] = @"D:\Git\AQueenApp",
                },
            };

            // Capture
            await Build(new RunQueue(), channelMap, options).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — the resumed run is bound back to its project channel.
            Assert.AreEqual("comms", channelMap.Get(runId), "A resumed run must re-bind to its project channel.");
        }

        // AB#744: a run persisted with an explicit ChannelId restores to THAT channel,
        // beating the WorkingDir reverse-map. Here the persisted channel ("comms")
        // differs from what the reverse-map would produce for the WorkingDir
        // (D:\Git\AQueenApp -> "aqueen"), so this proves the persisted value wins.
        [TestMethod]
        public async Task Resume_RestoresPersistedChannelId()
        {
            // Retrieve — a mid-flight run whose persisted ChannelId ("comms") does NOT
            // match its WorkingDir's reverse-mapped channel ("aqueen").
            var runId = await Seed(
                    RunStatus.Running, null, journal: true, outcome: false,
                    workingDir: @"D:\Git\AQueenApp", channelId: "comms")
                .ConfigureAwait(false);
            var channelMap = new RunChannelMap();
            var options = new InboxConsumerOptions
            {
                ProjectChannels = new(StringComparer.Ordinal)
                {
                    ["comms"] = @"D:\Git\Comms",
                    ["aqueen"] = @"D:\Git\AQueenApp",
                },
            };

            // Capture
            await Build(new RunQueue(), channelMap, options).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — the persisted channel wins over the WorkingDir reverse-map.
            Assert.AreEqual("comms", channelMap.Get(runId),
                "A persisted ChannelId must be restored exactly, not inferred from WorkingDir.");
        }

        // AB#729: a run whose WorkingDir matches no ProjectChannels entry (started in
        // DefaultWorkingDir) has no project channel to restore — it stays unbound and
        // correctly falls back to the configured single channel.
        [TestMethod]
        public async Task Resume_UnmappedWorkingDir_LeavesChannelUnbound()
        {
            // Retrieve — a run whose dir is not in the map.
            var runId = await Seed(RunStatus.Running, null, journal: true, outcome: false, workingDir: @"D:\Git\Other")
                .ConfigureAwait(false);
            var channelMap = new RunChannelMap();
            var options = new InboxConsumerOptions
            {
                ProjectChannels = new(StringComparer.Ordinal) { ["comms"] = @"D:\Git\Comms" },
            };

            // Capture
            await Build(new RunQueue(), channelMap, options).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — no binding restored.
            Assert.IsNull(channelMap.Get(runId), "An unmapped working dir must leave the run unbound.");
        }

        // AB#838: a run still Pending at boot is re-enqueued when it is recent (after the
        // resumed runs, oldest first) and Failed when it is older than the window. The
        // window applies to Pending rows only.
        [TestMethod]
        public async Task Scan_MixedRunningAndPendingRuns_ResumesThenRequeuesRecentPendingOldestFirst_AndFailsStalePending()
        {
            // Arrange — seeded out of creation order; the resumable Running run is old.
            var now = DateTimeOffset.UtcNow;
            var resumable = await Seed(RunStatus.Running, error: null, journal: true, outcome: false, createdAt: now.AddDays(-3)).ConfigureAwait(false);
            var newerPending = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddHours(-1)).ConfigureAwait(false);
            var stalePending = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddDays(-3)).ConfigureAwait(false);
            var olderPending = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddHours(-5)).ConfigureAwait(false);
            var neverStarted = await Seed(RunStatus.Running, error: null, journal: false, outcome: false).ConfigureAwait(false);
            var queue = new RunQueue();

            // Act
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { resumable, olderPending, newerPending }, enqueued);
            Assert.AreEqual(RunStatus.Pending, _index.Get(olderPending).Status);
            Assert.AreEqual(RunStatus.Pending, _index.Get(newerPending).Status);
            Assert.AreEqual(RunStatus.Failed, _index.Get(stalePending).Status);
            Assert.AreEqual(RunInterruption.StalePendingReason, _index.Get(stalePending).Error);
            Assert.AreEqual(RunInterruption.NotResumableReason, _index.Get(neverStarted).Error);
        }

        [TestMethod]
        public async Task Scan_PendingRequeueWindow_IsTakenFromOptions()
        {
            // Arrange
            var now = DateTimeOffset.UtcNow;
            var inside = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddMinutes(-10)).ConfigureAwait(false);
            var outside = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddHours(-1)).ConfigureAwait(false);
            var queue = new RunQueue();
            var options = new RunResumptionOptions { PendingRequeueWindow = TimeSpan.FromMinutes(30) };

            // Act
            await Build(queue, resumptionOptions: options).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { inside }, enqueued);
            Assert.AreEqual(RunInterruption.StalePendingReason, _index.Get(outside).Error);
        }

        // The age compare cannot underflow: the largest window validation allows, and one
        // that bypasses validation altogether, re-enqueue every Pending run and leave the
        // AB#828 close pass running.
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Scan_VeryLargeWindow_RequeuesEveryPendingRun_AndStillClosesNotResumedRuns(bool unvalidatedMaxValue)
        {
            // Arrange
            var now = DateTimeOffset.UtcNow;
            var old = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddDays(-300)).ConfigureAwait(false);
            var recent = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddHours(-1)).ConfigureAwait(false);
            var neverStarted = await Seed(RunStatus.Running, error: null, journal: false, outcome: false).ConfigureAwait(false);
            var queue = new RunQueue();
            var window = unvalidatedMaxValue ? TimeSpan.MaxValue : RunResumptionOptions.MaxPendingRequeueWindow;
            var options = new RunResumptionOptions { PendingRequeueWindow = window };

            // Act
            await Build(queue, resumptionOptions: options).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { old, recent }, enqueued);
            Assert.AreEqual(RunStatus.Failed, _index.Get(neverStarted).Status, "the close pass still ran");
            Assert.AreEqual(RunInterruption.NotResumableReason, _index.Get(neverStarted).Error);
        }

        // A boot that dies before the executor claims anything leaves a recent Pending row
        // Pending: the next boot enqueues it exactly once more, and a row already failed as
        // stale is neither failed again nor enqueued.
        [TestMethod]
        public async Task Scan_DoubleBoot_RequeuesARecentPendingRunOncePerBoot_AndNeverRequeuesAStaleOne()
        {
            // Arrange
            var now = DateTimeOffset.UtcNow;
            var recent = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddHours(-1)).ConfigureAwait(false);
            var stale = await Seed(RunStatus.Pending, error: null, journal: false, outcome: false, createdAt: now.AddDays(-3)).ConfigureAwait(false);
            var firstQueue = new RunQueue();
            var secondQueue = new RunQueue();

            // Act
            await Build(firstQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var first = await DrainAsync(firstQueue).ConfigureAwait(false);
            await Build(secondQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var second = await DrainAsync(secondQueue).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { recent }, first);
            CollectionAssert.AreEqual(new[] { recent }, second);
            Assert.AreEqual(RunStatus.Pending, _index.Get(recent).Status);
            Assert.AreEqual(RunStatus.Failed, _index.Get(stale).Status);
            Assert.AreEqual(1, _index.FailCalls(stale), "the second boot does not touch the stale run again");
        }

        private RunResumptionService Build(
            RunQueue queue, IRunChannelMap channelMap = null, InboxConsumerOptions options = null, RunResumptionOptions resumptionOptions = null)
            => new(
                _index,
                _store,
                queue,
                channelMap ?? new RunChannelMap(),
                new RunTopicMap(),
                new InMemoryRunBindingStore(TimeProvider.System),
                CompletionNotifiers.None,
                AQueen.Tests.TestBase.PauseServices.For(_index, _store),
                PhaseRecorders.ScopesFor(_store),
                Options.Create(options ?? new InboxConsumerOptions()),
                Options.Create(resumptionOptions ?? new RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

        private static Outcome OutcomeFor(string runId, OutcomeResult result) => new(
            RunId: Ulid.Parse(runId),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: result,
            TotalSteps: 1,
            TotalDurationMs: 1,
            TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: null);

        // Overwrites outcome.json the way an actor with write access to the run tree would,
        // leaving any outcome.json.sig in place.
        private Task PlantOutcomeAsync(string runId, Outcome outcome)
            => File.WriteAllTextAsync(
                Path.Combine(_store.RunDirectory(Ulid.Parse(runId)), "outcome.json"),
                System.Text.Json.JsonSerializer.Serialize(outcome, AQueen.Types.Serialization.AQueenJson.Indented));

        private async Task<string> Seed(
            RunStatus status, string error, bool journal, bool outcome, string workingDir = "wd", string channelId = null,
            RunMode mode = RunMode.Governed, DateTimeOffset? createdAt = null)
        {
            var runId = Ulid.New();
            _index.Add(runId.Value, status, error, workingDir, channelId, mode, createdAt);
            var dir = _store.RunDirectory(runId);
            Directory.CreateDirectory(dir);
            if (journal)
            {
                // AB#849: a signed journal, as production writes it (an unsigned one is not resumed).
                await _store.AppendActivityAsync(
                    new ActivityJournalEntry(runId, 0, "baseline", "{}", DateTimeOffset.UtcNow), CancellationToken.None).ConfigureAwait(false);
            }

            if (outcome)
            {
                await _store.AppendLedgerEntryAsync(LedgerEntries.For(runId, 1), CancellationToken.None).ConfigureAwait(false);
                await _store.WriteOutcomeAsync(OutcomeFor(runId.Value, OutcomeResult.Success), CancellationToken.None).ConfigureAwait(false);
            }

            return runId.Value;
        }

        // The startup scan enqueues synchronously before we drain, so every queued id
        // is already buffered. The unbounded channel never completes, so we drain under
        // a short timeout: ReadAllAsync surfaces buffered items, then the cancellation
        // (no further item) ends the loop via OperationCanceledException.
        private static async Task<List<string>> DrainAsync(RunQueue queue)
        {
            var result = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                await foreach (var id in queue.DequeueAllAsync(cts.Token).ConfigureAwait(false))
                {
                    result.Add(id);
                }
            }
            catch (OperationCanceledException)
            {
            }
            return result;
        }

        // Test index seeded with arbitrary (runId, status, error) tuples — mirrors the
        // states production transitions produce, without driving the full lifecycle.
        private sealed class SeedableIndex : IRunIndex
        {
            private readonly List<RunRecord> _records = [];
            private readonly Dictionary<string, int> _failCalls = new(StringComparer.Ordinal);

            public void Add(
                string runId, RunStatus status, string error, string workingDir = "wd", string channelId = null,
                RunMode mode = RunMode.Governed, DateTimeOffset? createdAt = null)
                => _records.Add(new RunRecord
                {
                    Mode = mode,
                    RunId = runId,
                    Goal = "goal",
                    WorkingDir = workingDir,
                    ChannelId = channelId,
                    CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
                    Status = status,
                    Error = error,
                });

            public IReadOnlyList<RunRecord> GetAll() => _records;

            public RunRecord Get(string runId) => _records.Find(r => r.RunId == runId);

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, AQueen.Types.Enums.RunMode mode = AQueen.Types.Enums.RunMode.Governed, string projectId = null, AQueen.Types.Enums.RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, AQueen.Types.Enums.TaskKind kind = AQueen.Types.Enums.TaskKind.FixBug)
                => throw new NotSupportedException();

            public RunRecord FindByIdempotencyKey(string idempotencyKey) => throw new NotSupportedException();

            public bool MarkRunning(string runId) => throw new NotSupportedException();

            public bool Complete(string runId, Outcome outcome)
            {
                var record = Get(runId);
                if (record is null || record.Status != RunStatus.Running)
                {
                    return false;
                }

                record.Outcome = outcome;
                record.Status = outcome.Result switch
                {
                    OutcomeResult.Success => RunStatus.Succeeded,
                    OutcomeResult.Stopped => RunStatus.Stopped,
                    _ => RunStatus.Failed,
                };
                return true;
            }

            public bool Fail(string runId, string error, RunStopReason stopReason, RunStatus? expected = null)
            {
                var record = Get(runId);
                if (record is null || (expected is { } status && record.Status != status))
                {
                    return false;
                }

                record.Status = RunStatus.Failed;
                record.Error = error;
                record.StopReason = stopReason;
                _failCalls[runId] = FailCalls(runId) + 1;
                return true;
            }

            public bool MarkStopped(string runId, string reason, RunStopReason stopReason, RunStatus? expected = null) => throw new NotSupportedException();

            public bool MarkPaused(string runId, RunPause pause) => throw new NotSupportedException();

            public bool ResumePaused(string runId) => throw new NotSupportedException();

            // AB#882: counts as the real index does (no row, or at the cap: false).
            public bool TryCountResume(string runId, int maxResumes)
            {
                if (Get(runId) is not { } record || record.ResumeCount >= maxResumes)
                {
                    return false;
                }

                record.ResumeCount++;
                return true;
            }

            public bool RecordAcceptance(string runId, AQueen.Types.Acceptance.RunAcceptanceSummary summary, bool onlyIfUnrecorded = false) => throw new NotSupportedException();

            public bool RecordShip(string runId, RunShip ship, AQueen.Messages.ShipState? expected) => throw new NotSupportedException();

            // Successful Fail transitions recorded against the run.
            public int FailCalls(string runId) => _failCalls.GetValueOrDefault(runId);
        }
    }
}
