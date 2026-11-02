using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.App.Data.Host;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Configurations;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#888: every per-run signed artifact is bound to the run it was written for. Another run's
// files copied into this run's directory never verify as this run's.
[TestClass]
public class RunBindingTests
{
    private string _runsRoot;

    [TestInitialize]
    public void Setup()
    {
        _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-binding-{Guid.NewGuid():N}");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public async Task AcceptanceAndLedger_CopiedIntoAnotherRun_DoNotVerify()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var source = Ulid.New();
        await store.AppendLedgerEntryAsync(LedgerEntries.For(source, 1), CancellationToken.None).ConfigureAwait(false);
        await store.WriteAcceptanceAsync(Decision(GovernanceLane.Full), source, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNotNull(await store.ReadVerifiedAcceptanceAsync(source, CancellationToken.None).ConfigureAwait(false), "precondition");
        var target = Ulid.New();
        Copy(store, source, target, "acceptance.json", "ledger.jsonl");

        // Act
        var verified = await store.ReadVerifiedAcceptanceAsync(target, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.IsNull(verified, "another run's decision and ledger are not this run's decision");
    }

    [TestMethod]
    public async Task Acceptance_WithNoLedger_CopiedIntoAnotherRun_DoesNotVerify()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var source = Ulid.New();
        await store.WriteAcceptanceAsync(Decision(GovernanceLane.Full), source, CancellationToken.None).ConfigureAwait(false);
        var target = Ulid.New();
        Copy(store, source, target, "acceptance.json");

        // Act
        var verified = await store.ReadVerifiedAcceptanceAsync(target, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.IsNull(verified, "a decision sealed onto an empty ledger is anchored to its own run's genesis");
    }

    [TestMethod]
    public async Task AuditRecord_CopiedWithItsDecisionAndLedger_IsNotHonoured()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var source = Ulid.New();
        await store.AppendLedgerEntryAsync(LedgerEntries.For(source, 1), CancellationToken.None).ConfigureAwait(false);
        var sealedDecision = await store.WriteAcceptanceAsync(Decision(GovernanceLane.Light), source, CancellationToken.None).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var fail = new GateL2Result(GateL2Status.Fail, 0.2, 0.8, false, now);
        var superseding = AcceptanceDecisionFactory.SupersedeOnAudit(sealedDecision, fail, "acc-policy-1.0+audit", now);
        await store.WriteAcceptanceAuditAsync(
            source,
            new AcceptanceAuditRecord(sealedDecision.DecisionId, sealedDecision.LedgerEventRef, fail, true, now, superseding),
            CancellationToken.None).ConfigureAwait(false);
        var target = Ulid.New();
        Copy(store, source, target, "acceptance.json", "ledger.jsonl", RunStore.AcceptanceAuditFileName);

        // Act
        var served = await ServedAcceptance.ReadAsync(store, target, null, legacyGate: null, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.IsNotNull(served, "precondition: the copied decision is still served, as unverified");
        Assert.IsNull(served.HonouredAudit, "an audit of another run's decision is never honoured here");
        Assert.AreNotEqual(AcceptanceVerdict.Accepted, served.Decision.Verdict);
    }

    [TestMethod]
    public async Task ShipLedger_CopiedWithItsLedger_DoesNotVerify()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var source = Ulid.New();
        await store.AppendLedgerEntryAsync(LedgerEntries.For(source, 1), CancellationToken.None).ConfigureAwait(false);
        await store.AppendShipEventAsync(source, "ship.kept", Payload(), DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
        Assert.HasCount(1, await store.ReadShipEventsAsync(source, CancellationToken.None).ConfigureAwait(false), "precondition");
        var target = Ulid.New();
        Copy(store, source, target, "ledger.jsonl", RunStore.ShipLedgerFileName);

        // Act + Assert
        await Assert.ThrowsAsync<LedgerChainVerificationException>(
            () => store.ReadShipEventsAsync(target, CancellationToken.None)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ShipLedger_WithNoLedger_CopiedIntoAnotherRun_DoesNotVerify()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var source = Ulid.New();
        await store.AppendShipEventAsync(source, "ship.kept", Payload(), DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
        var target = Ulid.New();
        Copy(store, source, target, RunStore.ShipLedgerFileName);

        // Act + Assert
        await Assert.ThrowsAsync<LedgerChainVerificationException>(
            () => store.ReadShipEventsAsync(target, CancellationToken.None)).ConfigureAwait(false);
    }

    // AB#832 already binds outcome.json's signature to the run id; this keeps it so.
    [TestMethod]
    public async Task Outcome_CopiedIntoAnotherRun_DoesNotVerify()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var source = Ulid.New();
        await store.WriteOutcomeAsync(LedgerEntries.Outcome(source, OutcomeResult.Success), CancellationToken.None).ConfigureAwait(false);
        Assert.IsTrue(await store.VerifyOutcomeAsync(source, CancellationToken.None).ConfigureAwait(false), "precondition");
        var target = Ulid.New();
        Copy(store, source, target, "outcome.json", RunStore.OutcomeSignatureFileName);

        // Act
        var verifies = await store.VerifyOutcomeAsync(target, CancellationToken.None).ConfigureAwait(false);
        var read = await store.TryReadOutcomeAsync(target, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.IsFalse(verifies);
        Assert.IsNull(read);
    }

    [TestMethod]
    public async Task UnchainedEntryWithAPrevHash_CannotRestartTheChainOnAnotherRunsGenesis()
    {
        // Arrange — another run's chain, behind an unsigned line that names that run's genesis.
        var store = SignedRunStores.Create(_runsRoot);
        var source = Ulid.New();
        await store.AppendLedgerEntryAsync(LedgerEntries.For(source, 1), CancellationToken.None).ConfigureAwait(false);
        var sourceLines = await File.ReadAllLinesAsync(Path.Combine(store.RunDirectory(source), "ledger.jsonl")).ConfigureAwait(false);
        var first = JsonSerializer.Deserialize<ExecutionLedgerEntry>(sourceLines[0], AQueenJson.Options);
        var target = Ulid.New();
        var planted = LedgerEntries.For(target, 1) with { PrevHash = first.PrevHash };
        Directory.CreateDirectory(store.RunDirectory(target));
        await File.WriteAllLinesAsync(
            Path.Combine(store.RunDirectory(target), "ledger.jsonl"),
            [JsonSerializer.Serialize(planted, AQueenJson.Options), .. sourceLines]).ConfigureAwait(false);

        // Act + Assert
        await Assert.ThrowsExactlyAsync<LedgerChainVerificationException>(
            () => store.ReadLedgerAsync(target, CancellationToken.None)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task LegacyLedger_ReadAsTrusted_FailsAsLegacyUnbound()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var runId = Ulid.New();
        await LegacyChains.WriteLedgerAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId).ConfigureAwait(false);

        // Act
        var ex = await Assert.ThrowsExactlyAsync<LedgerChainVerificationException>(
            () => store.ReadLedgerAsync(runId, CancellationToken.None)).ConfigureAwait(false);

        // Assert
        Assert.IsTrue(ex.LegacyUnbound, ex.Message);
    }

    [TestMethod]
    public async Task LegacyRun_WithAnAcceptedRow_IsServedAccepted_AsLegacyUnbound()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        var sealedDecision = await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Full))
            .ConfigureAwait(false);
        index.RecordAcceptance(record.RunId, RunAcceptanceSummary.From(sealedDecision));
        Assert.IsNull(await store.ReadVerifiedAcceptanceAsync(runId, CancellationToken.None).ConfigureAwait(false), "precondition: not run-bound");

        // Act
        var served = await ServedAcceptance.ReadAsync(store, runId, index.Get(record.RunId).Acceptance, Gate(index), CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.IsTrue(served.LegacyUnbound);
        Assert.AreEqual(AcceptanceVerdict.Accepted, served.Decision.Verdict, "the row's verdict is served");
        Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.LegacyUnbound, true), served.Summary);
    }

    [TestMethod]
    public async Task LegacyRun_WhoseRowIsInReview_IsServedTheRowsVerdict()
    {
        // Arrange — the files say accepted; the row (which run code cannot write) says review.
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Full)).ConfigureAwait(false);
        index.RecordAcceptance(record.RunId, new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true));

        // Act
        var served = await ServedAcceptance.ReadAsync(store, runId, index.Get(record.RunId).Acceptance, Gate(index), CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.AreEqual(AcceptanceVerdict.ReviewQueue, served.Decision.Verdict);
        Assert.AreEqual(NextAction.EscalateHuman, served.Decision.NextAction);
        Assert.AreEqual(RunAcceptanceReasons.LegacyUnbound, served.Summary.Reason);
    }

    [TestMethod]
    public async Task LegacyRun_WithNoRow_IsNotServedAccepted()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Full)).ConfigureAwait(false);

        // Act
        var served = await ServedAcceptance.ReadAsync(store, runId, recorded: null, Gate(index), CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(AcceptanceVerdict.ReviewQueue, served.Decision.Verdict);
        Assert.AreEqual(RunAcceptanceReasons.Unverified, served.Summary.Reason);
    }

    [TestMethod]
    public async Task LegacyRun_IsNeverReconciledToAccepted()
    {
        // Arrange — a succeeded run whose host died before recording its (accepted) verdict.
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        index.MarkRunning(record.RunId);
        index.Complete(record.RunId, LedgerEntries.Outcome(runId, OutcomeResult.Success));
        await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Full)).ConfigureAwait(false);
        var reconciler = new RunAcceptanceReconciler(
            index, store, NullLogger<RunAcceptanceReconciler>.Instance, Gate(index));

        // Act
        await reconciler.ReconcileAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(
            new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, true),
            index.Get(record.RunId).Acceptance);
    }

    // A run the owner's host created after 2026-10-30 but before this build first started (the
    // run-bound cutover) is legacy, and is served its row's verdict.
    [TestMethod]
    public async Task LegacyRun_WhoseRowWasCreatedAfter2026_10_30_IsStillServedItsRowVerdict()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var createdAt = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
        var index = new InMemoryRunIndex(new FixedClock(createdAt));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        var sealedDecision = await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Full))
            .ConfigureAwait(false);
        index.RecordAcceptance(record.RunId, RunAcceptanceSummary.From(sealedDecision));

        // Act
        var served = await ServedAcceptance.ReadAsync(store, runId, index.Get(record.RunId).Acceptance, Gate(index, createdAt.AddDays(1)), CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.IsTrue(served.LegacyUnbound);
        Assert.AreEqual(AcceptanceVerdict.Accepted, served.Decision.Verdict);
        Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.LegacyUnbound, true), served.Summary);
    }

    [TestMethod]
    public async Task LegacyRun_CopiedIntoAnotherLegacyRun_DoesNotGainTheSourcesVerdict()
    {
        // Arrange — both runs predate AB#888; the target's row recorded a rejection.
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var source = Ulid.Parse(index.Register("goal", "wd").RunId);
        await LegacyChains.WriteRunAsync(store.RunDirectory(source), SignedRunStores.LedgerSigner(), source, Decision(GovernanceLane.Full)).ConfigureAwait(false);
        var target = index.Register("goal", "wd");
        index.RecordAcceptance(target.RunId, new RunAcceptanceSummary(AcceptanceVerdict.Rejected, RunAcceptanceReasons.ChecksFailed, false));
        Copy(store, source, Ulid.Parse(target.RunId), "acceptance.json", "ledger.jsonl");

        // Act
        var served = await ServedAcceptance.ReadAsync(store, Ulid.Parse(target.RunId), index.Get(target.RunId).Acceptance, Gate(index), CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.AreEqual(AcceptanceVerdict.Rejected, served.Decision.Verdict);
        Assert.AreEqual(NextAction.ReturnToProducer, served.Decision.NextAction);
    }

    [TestMethod]
    public async Task InterruptedLegacyRun_IsNotResumed_AndFailsAsLegacyUnbound()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        index.MarkRunning(record.RunId);
        await LegacyChains.WriteLedgerAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(store.RunDirectory(runId), RunStore.JournalFileName), "{}\n").ConfigureAwait(false);
        var queue = new RunQueue();

        // Act
        await Resumption(index, store, queue).StartAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(RunStatus.Failed, index.Get(record.RunId).Status);
        Assert.AreEqual(RunInterruption.LedgerLegacyUnboundReason, index.Get(record.RunId).Error);
    }

    [TestMethod]
    public async Task PausedLegacyRun_IsNotResumed_AndFailsAsLegacyUnbound()
    {
        // Arrange — its signed journal (AB#849) holds the owner's answer; the ledger it is
        // anchored to is in the legacy format.
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        index.MarkRunning(record.RunId);
        var now = DateTimeOffset.UtcNow;
        index.MarkPaused(record.RunId, new RunPause(1, "which?", now, now.AddDays(7), "fingerprint"));
        await store.AppendActivityAsync(
            new ActivityJournalEntry(runId, 1, IdeAnt.AskOwnerKind, "{}", now), CancellationToken.None).ConfigureAwait(false);
        await LegacyChains.WriteLedgerAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId).ConfigureAwait(false);

        // Act
        await Resumption(index, store, new RunQueue()).StartAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(RunStatus.Failed, index.Get(record.RunId).Status);
        Assert.AreEqual(RunInterruption.LedgerLegacyUnboundReason, index.Get(record.RunId).Error);
    }

    [TestMethod]
    public async Task PausedLegacyRun_AnsweredByTheOwner_IsNotResumed_AndFailsAsLegacyUnbound()
    {
        // Arrange — the owner answers a paused run whose ledger is in the legacy format.
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        index.MarkRunning(record.RunId);
        var now = DateTimeOffset.UtcNow;
        index.MarkPaused(record.RunId, new RunPause(1, "which?", now, now.AddDays(7), "tree-1"));
        await LegacyChains.WriteLedgerAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId).ConfigureAwait(false);
        using var pauses = PauseServices.For(index, store, fingerprint: new FixedFingerprint("tree-1"));

        // Act
        var result = await pauses.ResumeAsync(record.RunId, "the first one", CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(RunResumeStatus.LedgerFailed, result.Status);
        StringAssert.Contains(result.Message, "legacy-unbound");
        Assert.AreEqual(RunStatus.Failed, index.Get(record.RunId).Status);
        Assert.AreEqual(RunInterruption.LedgerLegacyUnboundReason, index.Get(record.RunId).Error);
    }

    // Startup re-derives every run. An accepted legacy lane skip with no verified audit record goes
    // to review (never left accepted), and a row that already holds that is not rewritten.
    [TestMethod]
    public async Task LegacyUnauditedLaneSkip_RederivedAtStartup_GoesToReview_AndIsRecordedOnce()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        var sealedDecision = await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Light))
            .ConfigureAwait(false);
        index.RecordAcceptance(record.RunId, RunAcceptanceSummary.From(sealedDecision));
        var acceptance = new CountingAcceptanceRecorder(new RunIndexAcceptanceRecorder(index));
        var audits = LightLanes.Queue(store, sampleRate: 1, acceptance, legacyGate: Gate(index));

        // Act
        await audits.RederiveAsync(CancellationToken.None).ConfigureAwait(false);
        await audits.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(
            new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.LegacyUnboundUnaudited, true),
            index.Get(record.RunId).Acceptance);
        Assert.AreEqual(1, acceptance.Records, "the second start finds the row already in review and does not write it");
    }

    private sealed class CountingAcceptanceRecorder(IRunAcceptanceRecorder inner) : IRunAcceptanceRecorder
    {
        public int Records { get; private set; }

        public void Record(Ulid runId, RunAcceptanceSummary summary)
        {
            Records++;
            inner.Record(runId, summary);
        }

        public void Clear(Ulid runId) => inner.Clear(runId);

        public RunAcceptanceSummary Recorded(Ulid runId) => inner.Recorded(runId);
    }

    [TestMethod]
    public async Task LegacyUnauditedLaneSkip_WithAnAcceptedRow_IsServedForReview()
    {
        // Arrange — the row says accepted, but nothing shows the lane skip was ever audited.
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        var sealedDecision = await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Light))
            .ConfigureAwait(false);
        index.RecordAcceptance(record.RunId, RunAcceptanceSummary.From(sealedDecision));

        // Act
        var served = await ServedAcceptance.ReadAsync(store, runId, index.Get(record.RunId).Acceptance, Gate(index), CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(AcceptanceVerdict.ReviewQueue, served.Decision.Verdict);
        Assert.AreEqual(NextAction.EscalateHuman, served.Decision.NextAction);
        Assert.AreEqual(RunAcceptanceReasons.LegacyUnboundUnaudited, served.Summary.Reason);
    }

    [TestMethod]
    public async Task LegacyAuditedLaneSkip_WithAnAcceptedRow_IsServedAccepted()
    {
        // Arrange — the lane skip has a verified audit record (no finding).
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(new FixedClock(BeforeRunBinding));
        var record = index.Register("goal", "wd");
        var runId = Ulid.Parse(record.RunId);
        var sealedDecision = await LegacyChains.WriteRunAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, Decision(GovernanceLane.Light))
            .ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        await store.WriteAcceptanceAuditAsync(
            runId,
            new AcceptanceAuditRecord(sealedDecision.DecisionId, sealedDecision.LedgerEventRef, new GateL2Result(GateL2Status.Pass, 0.9, 0.8, false, now), false, now),
            CancellationToken.None).ConfigureAwait(false);
        index.RecordAcceptance(record.RunId, RunAcceptanceSummary.From(sealedDecision));

        // Act
        var served = await ServedAcceptance.ReadAsync(store, runId, index.Get(record.RunId).Acceptance, Gate(index), CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.AreEqual(AcceptanceVerdict.Accepted, served.Decision.Verdict);
        Assert.AreEqual(RunAcceptanceReasons.LegacyUnbound, served.Summary.Reason);
    }

    // The ledger head is the last SIGNED entry's hmac, and a signed ledger holds no unsigned line.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnchainedLine_InASignedLedger_IsNotTrusted_AndDoesNotMoveTheAnchor(bool appended)
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var runId = Ulid.New();
        await store.AppendLedgerEntryAsync(LedgerEntries.For(runId, 1), CancellationToken.None).ConfigureAwait(false);
        await store.AppendLedgerEntryAsync(LedgerEntries.For(runId, 2), CancellationToken.None).ConfigureAwait(false);
        var path = Path.Combine(store.RunDirectory(runId), "ledger.jsonl");
        var signedLines = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
        var planted = JsonSerializer.Serialize(LedgerEntries.For(runId, 3), AQueenJson.Options);
        await File.WriteAllLinesAsync(path, appended ? [.. signedLines, planted] : [planted, .. signedLines]).ConfigureAwait(false);

        // Act
        var read = () => store.ReadLedgerAsync(runId, CancellationToken.None);
        await store.WriteAcceptanceAsync(Decision(GovernanceLane.Full), runId, CancellationToken.None).ConfigureAwait(false);
        var withPlant = await store.ReadVerifiedAcceptanceAsync(runId, CancellationToken.None).ConfigureAwait(false);
        await File.WriteAllLinesAsync(path, signedLines).ConfigureAwait(false);
        var withoutPlant = await store.ReadVerifiedAcceptanceAsync(runId, CancellationToken.None).ConfigureAwait(false);

        // Assert
        await File.WriteAllLinesAsync(path, appended ? [.. signedLines, planted] : [planted, .. signedLines]).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<LedgerChainVerificationException>(read).ConfigureAwait(false);
        Assert.IsNull(withPlant, "a ledger with an unsigned line does not verify");
        Assert.IsNotNull(withoutPlant, "the decision was sealed onto the last signed entry, not onto the planted line");
    }

    // AB#888: the run row is set to Accepted before the post-hoc Light-lane audit. A pre-AB#888
    // Full-lane run's ledger and decision copied into a run created since the cutover must not
    // take the legacy path: it is unverified, served for review, and re-derived into review.
    [TestMethod]
    public async Task V2Run_WithACopiedLegacyFullLaneRun_IsServedReviewQueue_AndRederivedIntoReview()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var index = new InMemoryRunIndex(TimeProvider.System);
        var source = Ulid.New();
        await LegacyChains.WriteRunAsync(store.RunDirectory(source), SignedRunStores.LedgerSigner(), source, Decision(GovernanceLane.Full)).ConfigureAwait(false);
        var target = index.Register("goal", "wd");
        var targetId = Ulid.Parse(target.RunId);
        await store.AppendLedgerEntryAsync(LedgerEntries.For(targetId, 1), CancellationToken.None).ConfigureAwait(false);
        var own = await store.WriteAcceptanceAsync(Decision(GovernanceLane.Light), targetId, CancellationToken.None).ConfigureAwait(false);
        index.RecordAcceptance(target.RunId, RunAcceptanceSummary.From(own));
        Copy(store, source, targetId, "acceptance.json", "ledger.jsonl");
        var audits = LightLanes.Queue(store, sampleRate: 1, new RunIndexAcceptanceRecorder(index), legacyGate: Gate(index));

        // Act
        var served = await ServedAcceptance.ReadAsync(store, targetId, index.Get(target.RunId).Acceptance, Gate(index), CancellationToken.None).ConfigureAwait(false);
        await audits.RederiveAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.IsFalse(served.LegacyUnbound, "a run created since the cutover never takes the legacy path");
        Assert.AreEqual(AcceptanceVerdict.ReviewQueue, served.Decision.Verdict);
        Assert.AreEqual(RunAcceptanceReasons.Unverified, served.Summary.Reason);
        Assert.AreEqual(AcceptanceVerdict.ReviewQueue, index.Get(target.RunId).Acceptance.Verdict, "the re-derive puts the row in review");
    }

    // The key-check-only reader tolerates an unsigned pre-AB#754 prefix; a trusted read does not.
    [TestMethod]
    public async Task LedgerWithAnUnsignedPrefix_FailsATrustedRead_ButPassesTheKeyCheck()
    {
        // Arrange
        var store = SignedRunStores.Create(_runsRoot);
        var runId = Ulid.New();
        await LegacyChains.WriteLedgerAsync(store.RunDirectory(runId), SignedRunStores.LedgerSigner(), runId, unsignedPrefix: 2).ConfigureAwait(false);

        // Act
        var keyChecked = await store.ReadLedgerForKeyCheckAsync(runId, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.HasCount(4, keyChecked);
        await Assert.ThrowsExactlyAsync<LedgerChainVerificationException>(() => store.ReadLedgerAsync(runId, CancellationToken.None)).ConfigureAwait(false);
    }

    private static readonly DateTimeOffset BeforeRunBinding = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    // The host-recorded run-bound cutover these tests' hosts first started at (after BeforeRunBinding,
    // before now).
    private static readonly DateTimeOffset Cutover = new(2026, 10, 15, 0, 0, 0, TimeSpan.Zero);

    private static RunIndexLegacyLedgerGate Gate(InMemoryRunIndex index, DateTimeOffset? cutover = null)
        => new(index, new InMemoryHostMetadataStore(), new FixedClock(cutover ?? Cutover));

    private static RunResumptionService Resumption(
        InMemoryRunIndex index, RunStore runStore, RunQueue queue)
        => new(
            index,
            runStore,
            queue,
            new RunChannelMap(),
            new RunTopicMap(),
            new InMemoryRunBindingStore(TimeProvider.System),
            CompletionNotifiers.None,
            PauseServices.For(index, runStore),
            PhaseRecorders.ScopesFor(runStore),
            Options.Create(new InboxConsumerOptions()),
            Options.Create(new RunResumptionOptions()),
            TimeProvider.System,
            NullLogger<RunResumptionService>.Instance);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static void Copy(RunStore store, Ulid from, Ulid to, params string[] files)
    {
        Directory.CreateDirectory(store.RunDirectory(to));
        foreach (var file in files)
        {
            File.Copy(Path.Combine(store.RunDirectory(from), file), Path.Combine(store.RunDirectory(to), file), overwrite: true);
        }
    }

    private static JsonElement Payload() => JsonDocument.Parse("{\"branch\":\"aqueen/task\"}").RootElement;

    private static AcceptanceDecision Decision(GovernanceLane lane)
    {
        var now = DateTimeOffset.UtcNow;
        return AcceptanceDecisionFactory.Create(
            "dec-task-a1", "task", "sha256:c", "sha256:e",
            new GateL1Result(GateStatus.Pass, CriteriaTotal: 1, CriteriaPassed: 1, now),
            lane == GovernanceLane.Light
                ? AcceptanceDecisionFactory.SkippedByLane(0.8, holdoutApplied: false, now)
                : new GateL2Result(GateL2Status.Pass, 0.9, 0.8, false, now),
            evidencePresent: true, requiresVerification: true, attempt: 1, maxAttempts: 4,
            policyVersion: "acc-policy-1.0", createdAt: now);
    }
}
