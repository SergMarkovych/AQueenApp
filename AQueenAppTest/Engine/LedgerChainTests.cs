using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.EnginePersistence
{
    // AB#754: HMAC-SHA256 hash-chain over ledger.jsonl. Appended entries chain; altering
    // any past entry breaks verification at that link; a legacy null-chain ledger loads as
    // legacy (not a tamper error); a missing key fails loud at the write path; resume
    // re-verifies and refuses a tampered run; the acceptance decision's LedgerEventRef is
    // populated and chains onto the ledger head.
    [TestClass]
    public class LedgerChainTests
    {
        private const string TestKey = "test-ledger-hmac-key-0123456789";

        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-chain-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        private static ILedgerChainSigner Signer(string key = TestKey)
            => new HmacLedgerChainSigner(new FixedSecretProvider(HmacLedgerChainSigner.KeyName, key));

        [TestMethod]
        public async Task AppendedEntries_Chain_AndVerifyClean()
        {
            var runId = Ulid.New();
            var store = new RunStore(_runsRoot, Signer());

            await store.AppendLedgerEntryAsync(Entry(runId, 1), CancellationToken.None).ConfigureAwait(false);
            await store.AppendLedgerEntryAsync(Entry(runId, 2), CancellationToken.None).ConfigureAwait(false);
            await store.AppendLedgerEntryAsync(Entry(runId, 3), CancellationToken.None).ConfigureAwait(false);

            var entries = await store.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(3, entries.Count);
            var genesis = await Signer().RunGenesisAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(genesis, entries[0].PrevHash, "Step 1 links to the run's genesis (AB#888).");
            Assert.AreNotEqual(Signer().LegacyGenesisSeed, entries[0].PrevHash, "Nothing chains onto the legacy seed any more.");
            Assert.IsNotNull(entries[0].EntryHmac);
            Assert.AreEqual(entries[0].EntryHmac, entries[1].PrevHash, "Step 2 links to step 1's hmac.");
            Assert.AreEqual(entries[1].EntryHmac, entries[2].PrevHash, "Step 3 links to step 2's hmac.");
        }

        [TestMethod]
        public async Task AlteringAPastEntry_BreaksVerification()
        {
            var runId = Ulid.New();
            var store = new RunStore(_runsRoot, Signer());
            await store.AppendLedgerEntryAsync(Entry(runId, 1), CancellationToken.None).ConfigureAwait(false);
            await store.AppendLedgerEntryAsync(Entry(runId, 2), CancellationToken.None).ConfigureAwait(false);

            // Tamper with the first (past) entry's content while keeping its recorded
            // EntryHmac — the recompute must no longer match at that link.
            var path = Path.Combine(store.RunDirectory(runId), "ledger.jsonl");
            var lines = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
            var first = JsonSerializer.Deserialize<ExecutionLedgerEntry>(lines[0], AQueenJson.Options)!;
            lines[0] = JsonSerializer.Serialize(first with { Confidence = first.Confidence - 0.5m }, AQueenJson.Options);
            await File.WriteAllLinesAsync(path, lines).ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<LedgerChainVerificationException>(
                () => store.ReadLedgerAsync(runId, CancellationToken.None)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task LegacyNullChainLedger_LoadsAsLegacy_NotTampered()
        {
            var runId = Ulid.New();

            // A pre-AB#754 ledger: written by a store with no chain signer (null chain fields).
            var legacyStore = new RunStore(_runsRoot);
            await legacyStore.AppendLedgerEntryAsync(Entry(runId, 1), CancellationToken.None).ConfigureAwait(false);
            await legacyStore.AppendLedgerEntryAsync(Entry(runId, 2), CancellationToken.None).ConfigureAwait(false);

            // Read it back through a chained store: the null-chain entries verify as legacy.
            var chainedStore = new RunStore(_runsRoot, Signer());
            var entries = await chainedStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(2, entries.Count);
            Assert.IsNull(entries[0].EntryHmac, "Legacy entries carry no chain hmac.");
            Assert.IsNull(entries[0].PrevHash);
        }

        [TestMethod]
        public async Task MissingKey_FailsLoud_AtWritePath()
        {
            var runId = Ulid.New();
            var store = new RunStore(_runsRoot, Signer(key: string.Empty));

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => store.AppendLedgerEntryAsync(Entry(runId, 1), CancellationToken.None))
                .ConfigureAwait(false);
        }

        [TestMethod]
        public async Task AcceptanceDecision_LedgerEventRef_IsPopulated_AndChainsToLedgerHead()
        {
            var runId = Ulid.New();
            var signer = Signer();
            var store = new RunStore(_runsRoot, signer);
            await store.AppendLedgerEntryAsync(Entry(runId, 1), CancellationToken.None).ConfigureAwait(false);
            await store.AppendLedgerEntryAsync(Entry(runId, 2), CancellationToken.None).ConfigureAwait(false);

            var decision = SampleDecision();
            await store.WriteAcceptanceAsync(decision, runId, CancellationToken.None).ConfigureAwait(false);

            var path = Path.Combine(store.RunDirectory(runId), "acceptance.json");
            var persisted = JsonSerializer.Deserialize<AcceptanceDecision>(
                await File.ReadAllTextAsync(path).ConfigureAwait(false), AQueenJson.Options)!;

            Assert.IsNotNull(persisted.LedgerEventRef, "LedgerEventRef must be populated when chained.");

            // It must chain onto the ledger head: HMAC(head, decision-without-the-ref).
            var entries = await store.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var head = entries[^1].EntryHmac!;
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                persisted with { LedgerEventRef = null }, AQueenJson.Options);
            var recomputed = await signer.SignAsync(head, payload, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(recomputed, persisted.LedgerEventRef,
                "LedgerEventRef must equal HMAC(ledgerHead || canonical(decision)).");
        }

        [TestMethod]
        public async Task Resume_TamperedRunningRun_IsClosedAsFailedNotResumable()
        {
            // Arrange — AB#828: a refused resume leaves nothing to drive the run.
            var tamperedId = await SeedResumableRun(tamper: true).ConfigureAwait(false);
            var index = new StubIndex();
            index.Add(tamperedId);
            var runStore = new RunStore(_runsRoot, Signer());
            var service = new RunResumptionService(
                index,
                runStore,
                new RunQueue(),
                new RunChannelMap(),
                new RunTopicMap(),
                new InMemoryRunBindingStore(TimeProvider.System),
                AQueen.Tests.TestBase.CompletionNotifiers.None,
                AQueen.Tests.TestBase.PauseServices.For(index, runStore),
                AQueen.Tests.TestBase.PhaseRecorders.ScopesFor(runStore),
                Options.Create(new InboxConsumerOptions()),
                Options.Create(new RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

            // Act
            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, index.Get(tamperedId).Status);
            Assert.AreEqual(RunInterruption.LedgerFailedReason, index.Get(tamperedId).Error);
        }

        [TestMethod]
        public async Task Close_UnsignedLedgerBehindASuccessOutcome_IsNotTrusted()
        {
            // Arrange — every entry's chain fields stripped (they read as "legacy"), plus a
            // planted Success outcome.
            var runId = await SeedResumableRun(tamper: false).ConfigureAwait(false);
            var runStore = new RunStore(_runsRoot, Signer());
            var path = Path.Combine(runStore.RunDirectory(Ulid.Parse(runId)), "ledger.jsonl");
            var lines = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
            var stripped = lines.Select(line => JsonSerializer.Serialize(
                JsonSerializer.Deserialize<ExecutionLedgerEntry>(line, AQueenJson.Options)! with { EntryHmac = null, PrevHash = null },
                AQueenJson.Options));
            await File.WriteAllLinesAsync(path, stripped).ConfigureAwait(false);
            await runStore.WriteOutcomeAsync(
                AQueen.Tests.TestBase.LedgerEntries.Outcome(Ulid.Parse(runId), OutcomeResult.Success), CancellationToken.None)
                .ConfigureAwait(false);
            var index = new StubIndex();
            index.Add(runId);

            // Act
            await Resumption(index, runStore).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Failed, index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.LedgerFailedReason, index.Get(runId).Error);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task Close_LedgerKeyMissingAtRestart_ClosesTheRunAsLedgerFailed(bool withOutcome)
        {
            // Arrange — written with the key; the restarted host has none configured.
            var runId = await SeedResumableRun(tamper: false).ConfigureAwait(false);
            var keyless = new RunStore(_runsRoot, Signer(key: string.Empty));
            if (withOutcome)
            {
                await keyless.WriteOutcomeAsync(
                    AQueen.Tests.TestBase.LedgerEntries.Outcome(Ulid.Parse(runId), OutcomeResult.Success), CancellationToken.None)
                    .ConfigureAwait(false);
            }

            var index = new StubIndex();
            index.Add(runId);
            var queue = new RunQueue();

            // Act
            await Resumption(index, keyless, queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert — nothing stays Running undriven.
            Assert.AreEqual(0, enqueued.Count);
            Assert.AreEqual(RunStatus.Failed, index.Get(runId).Status);
            Assert.AreEqual(RunInterruption.LedgerFailedReason, index.Get(runId).Error);
        }

        private static RunResumptionService Resumption(StubIndex index, RunStore runStore, RunQueue queue = null)
            => new(
                index,
                runStore,
                queue ?? new RunQueue(),
                new RunChannelMap(),
                new RunTopicMap(),
                new InMemoryRunBindingStore(TimeProvider.System),
                AQueen.Tests.TestBase.CompletionNotifiers.None,
                AQueen.Tests.TestBase.PauseServices.For(index, runStore),
                AQueen.Tests.TestBase.PhaseRecorders.ScopesFor(runStore),
                Options.Create(new InboxConsumerOptions()),
                Options.Create(new RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

        [TestMethod]
        [DataRow(true, RunStatus.Failed)]
        [DataRow(false, RunStatus.Succeeded)]
        public async Task Close_RunningRunWithOutcome_TrustsTheOutcomeOnlyWhenItsLedgerVerifies(bool tamper, RunStatus expected)
        {
            // Arrange — the run recorded a signed (AB#832) Success outcome; its ledger is clean or tampered.
            var runId = await SeedResumableRun(tamper).ConfigureAwait(false);
            var runStore = new RunStore(_runsRoot, Signer(), new HmacOutcomeSigner(Signer()));
            await runStore.WriteOutcomeAsync(
                AQueen.Tests.TestBase.LedgerEntries.Outcome(Ulid.Parse(runId), OutcomeResult.Success), CancellationToken.None)
                .ConfigureAwait(false);
            var index = new StubIndex();
            index.Add(runId);
            var service = new RunResumptionService(
                index,
                runStore,
                new RunQueue(),
                new RunChannelMap(),
                new RunTopicMap(),
                new InMemoryRunBindingStore(TimeProvider.System),
                AQueen.Tests.TestBase.CompletionNotifiers.None,
                AQueen.Tests.TestBase.PauseServices.For(index, runStore),
                AQueen.Tests.TestBase.PhaseRecorders.ScopesFor(runStore),
                Options.Create(new InboxConsumerOptions()),
                Options.Create(new RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

            // Act
            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            var record = index.Get(runId);
            Assert.AreEqual(expected, record.Status);
            if (tamper)
            {
                Assert.AreEqual(RunInterruption.LedgerFailedReason, record.Error, "a tampered ledger voids the outcome");
            }
        }

        [TestMethod]
        public async Task Resume_RefusesTamperedRun_ButResumesCleanRun()
        {
            // Clean run: chained ledger verifies -> resumed.
            var cleanId = await SeedResumableRun(tamper: false).ConfigureAwait(false);
            // Tampered run: chain broken -> NOT resumed.
            var tamperedId = await SeedResumableRun(tamper: true).ConfigureAwait(false);

            var index = new StubIndex();
            index.Add(cleanId);
            index.Add(tamperedId);
            var queue = new RunQueue();
            var runStore = new RunStore(_runsRoot, Signer());
            var service = new RunResumptionService(
                index,
                runStore,
                queue,
                new RunChannelMap(),
                new RunTopicMap(),
                new InMemoryRunBindingStore(TimeProvider.System),
                AQueen.Tests.TestBase.CompletionNotifiers.None,
                AQueen.Tests.TestBase.PauseServices.For(index, runStore),
                AQueen.Tests.TestBase.PhaseRecorders.ScopesFor(runStore),
                Options.Create(new InboxConsumerOptions()),
                Options.Create(new RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            CollectionAssert.Contains(enqueued, cleanId, "A clean-chain run must resume.");
            CollectionAssert.DoesNotContain(enqueued, tamperedId, "A tampered-chain run must not resume.");
        }

        private async Task<string> SeedResumableRun(bool tamper)
        {
            var runId = Ulid.New();
            var store = new RunStore(_runsRoot, Signer());
            var dir = store.RunDirectory(runId);
            Directory.CreateDirectory(dir);
            // Resumable = has journal, no outcome.
            await File.WriteAllTextAsync(Path.Combine(dir, "journal.jsonl"), "{}\n").ConfigureAwait(false);
            await store.AppendLedgerEntryAsync(Entry(runId, 1), CancellationToken.None).ConfigureAwait(false);
            await store.AppendLedgerEntryAsync(Entry(runId, 2), CancellationToken.None).ConfigureAwait(false);

            if (tamper)
            {
                var path = Path.Combine(dir, "ledger.jsonl");
                var lines = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
                var first = JsonSerializer.Deserialize<ExecutionLedgerEntry>(lines[0], AQueenJson.Options)!;
                lines[0] = JsonSerializer.Serialize(first with { Confidence = 0.1m }, AQueenJson.Options);
                await File.WriteAllLinesAsync(path, lines).ConfigureAwait(false);
            }

            return runId.Value;
        }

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

        private static AcceptanceDecision SampleDecision()
        {
            var now = DateTimeOffset.UtcNow;
            var gateL1 = new GateL1Result(GateStatus.Pass, 1, 1, now);
            var gateL2 = new GateL2Result(GateL2Status.Pass, 0.95, 0.8, false, now);
            return AcceptanceDecisionFactory.Create(
                decisionId: "dec-chain-a1",
                taskId: "task-chain",
                contractRef: AcceptanceRefs.ContentRef("contract"),
                evidenceRef: AcceptanceRefs.ContentRef("evidence"),
                gateL1: gateL1,
                gateL2: gateL2,
                evidencePresent: true,
                requiresVerification: true,
                attempt: 1,
                maxAttempts: 4,
                policyVersion: "acc-policy-1.0",
                createdAt: now);
        }

        private static ExecutionLedgerEntry Entry(Ulid runId, int step)
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: runId,
                TaskId: Ulid.New(),
                ContractId: Ulid.New(),
                StepNumber: step,
                ActorId: "ide-ant",
                ObservedState: new Observation("v1-ide-observation", empty),
                Interpretation: new Interpretation("(empty)", []),
                ChosenAction: new AgentAction(ActionKind.ReadFile, empty),
                RejectedActions: [],
                ExpectedResult: new Expectation("none", empty),
                ActualResult: new ActionResult(ActionResultStatus.Ok, empty, null, 0),
                VerificationResult: new Verification(VerificationStatus.Partial, "n/a", []),
                Confidence: 1.0m,
                Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
                StartedAt: now,
                FinishedAt: now);
        }

        // Minimal IRunIndex over seeded Running runs (has-journal / no-outcome makes them
        // resumable; the chain verification then gates the actual enqueue).
        private sealed class StubIndex : IRunIndex
        {
            private readonly List<RunRecord> _records = [];

            public void Add(string runId)
                => _records.Add(new RunRecord
                {
                    RunId = runId,
                    Goal = "goal",
                    WorkingDir = "wd",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Status = RunStatus.Running,
                    Error = null,
                });

            public IReadOnlyList<RunRecord> GetAll() => _records;

            public RunRecord Get(string runId) => _records.Find(r => r.RunId == runId);

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null, AQueen.Types.Enums.RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, AQueen.Types.Enums.TaskKind kind = AQueen.Types.Enums.TaskKind.FixBug)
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
                record.Status = outcome.Result == OutcomeResult.Success ? RunStatus.Succeeded : RunStatus.Failed;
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
        }
    }
}
