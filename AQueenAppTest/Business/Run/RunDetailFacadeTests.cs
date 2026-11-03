using System.Globalization;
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
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // AB#813: the run-detail reads (contract / acceptance / agents / diff) and
    // RunMessage.CompletedAt. Fixtures under Fixtures/RunDetail are trimmed copies of
    // a real completed run's artifacts.
    [TestClass]
    public class RunDetailFacadeTests
    {
        private const string UnknownRunId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1";

        private string _workingDir;
        private string _runsRoot;
        private InMemoryRunIndex _index;
        private RunStore _runStore;
        private RunFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-wd-{Guid.NewGuid():N}");
            DotNetFolders.Seed(Directory.CreateDirectory(_workingDir).FullName);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");

            _index = new InMemoryRunIndex(TimeProvider.System);
            _runStore = new RunStore(_runsRoot);
            _facade = new RunFacade(
                _index, new RunQueue(), _runStore, new RunCancellationRegistry(_index), new StubRunInputAwaiter(),
                StubWorkingDirPolicy.Unconfigured, new InMemoryProjectStore(TimeProvider.System), AQueen.Tests.TestBase.PhaseRecorders.For(_runStore),
                AQueen.Tests.TestBase.PauseServices.For(_index, _runStore), NullLogger<RunFacade>.Instance);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        // ---- contract ----

        [TestMethod]
        public async Task GetContractAsync_SealedContract_ProjectsCriteriaAndBudgets()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "contract.json");

            // Act
            var result = await _facade.GetContractAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var contract = result.Value;
            Assert.AreEqual("Make the failing tests pass. Do not modify any file under tests/.", contract.Goal);
            Assert.AreEqual(30, contract.MaxSteps);
            Assert.AreEqual(TimeSpan.FromMinutes(15), contract.Timeout.Value);
            Assert.AreEqual(200000, contract.TokenBudget);
            Assert.AreEqual(new Money("USD", "5.00"), contract.CostBudget);
            CollectionAssert.AreEqual(
                new[] { "tests-pass", "tests-untouched", "reference-tests-pass" },
                contract.Criteria.Select(c => c.Id).ToArray());
        }

        [TestMethod]
        public async Task GetContractAsync_Criteria_CarryHoldoutAndTheContractCheckDiscriminator()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "contract.json");

            // Act
            var result = await _facade.GetContractAsync(runId).ConfigureAwait(false);

            // Assert — checkKind is the exact "kind" value contract.json carries.
            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(
                new[] { "exitCode", "fileUnchanged", "referenceTests" },
                result.Value.Criteria.Select(c => c.CheckKind).ToArray());
            CollectionAssert.AreEqual(
                new[] { false, false, true },
                result.Value.Criteria.Select(c => c.Holdout).ToArray());
        }

        [TestMethod]
        public async Task GetContractAsync_ProseOnlyCriterion_ProjectsAsJudged()
        {
            // Arrange — AB#859: a prose-only criterion has no machine check (check is null).
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteContractWithExtraCriterionAsync(runId, new AQueen.Types.Contracts.SuccessCriterion(
                "importer-readable", "the importer stays readable", Check: null, ProseOnly: true)).ConfigureAwait(false);

            // Act
            var result = await _facade.GetContractAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var prose = result.Value.Criteria.Single(c => c.Id == "importer-readable");
            Assert.AreEqual("judged", prose.CheckKind);
            Assert.AreEqual("the importer stays readable", prose.Description);
        }

        [TestMethod]
        public async Task GetContractAsync_CheckLessCriterionThatIsNotProseOnly_ProjectsNoKind()
        {
            // Arrange — no machine check and not marked prose-only: no kind can be claimed for it.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteContractWithExtraCriterionAsync(runId, new AQueen.Types.Contracts.SuccessCriterion(
                "unchecked", "nothing checks this", Check: null)).ConfigureAwait(false);

            // Act
            var result = await _facade.GetContractAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.IsNull(result.Value.Criteria.Single(c => c.Id == "unchecked").CheckKind);
        }

        [TestMethod]
        public async Task GetContractAsync_UnknownRun_FailsNotFound()
        {
            // Act
            var result = await _facade.GetContractAsync(UnknownRunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task GetContractAsync_NotSealedYet_FailsNotAvailable()
        {
            // Arrange — a registered run with no run directory at all.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.GetContractAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotAvailable, result.Error.Code);
        }

        [TestMethod]
        public async Task GetContractAsync_ZeroLengthFile_FailsNotAvailable()
        {
            // Arrange — a zero-length file holds no document at all. RunStore's atomic
            // writers never leave one; the reader still treats it as "not written yet".
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "contract.json", string.Empty).ConfigureAwait(false);

            // Act
            var result = await _facade.GetContractAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotAvailable, result.Error.Code);
        }

        // ---- acceptance ----

        [TestMethod]
        public async Task GetAcceptanceAsync_AcceptedDecision_ProjectsVerdictAndBothGates()
        {
            // Arrange — AB#847: sealed as production seals it; an unverified accepted decision is never served as accepted.
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            await SealFixtureAcceptanceAsync(store, runId).ConfigureAwait(false);

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var acceptance = result.Value;
            Assert.AreEqual(AcceptanceVerdict.Accepted, acceptance.Verdict);
            Assert.AreEqual(NextAction.EmitCompleted, acceptance.NextAction);
            Assert.AreEqual(GateStatus.Pass, acceptance.GateL1.Status);
            Assert.AreEqual(2, acceptance.GateL1.CriteriaTotal);
            Assert.AreEqual(2, acceptance.GateL1.CriteriaPassed);
            Assert.AreEqual(0, acceptance.GateL1.Failures.Count);
            Assert.AreEqual(GateL2Status.Pass, acceptance.GateL2.Status);
            Assert.AreEqual(0.97, acceptance.GateL2.Score);
            Assert.AreEqual(0.8, acceptance.GateL2.Threshold);
            Assert.IsFalse(acceptance.GateL2.HoldoutApplied);
            Assert.AreEqual(1, acceptance.GateL2.Judges.Count);
            Assert.AreEqual("critic-primary", acceptance.GateL2.Judges[0].JudgeId);
            Assert.AreEqual(0.97, acceptance.GateL2.Judges[0].Score);
        }

        [TestMethod]
        public async Task GetAcceptanceAsync_RejectedWithoutL2_ProjectsL1FailuresAndNullL2()
        {
            // Arrange — written by the engine's own acceptance writer.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var decision = new AcceptanceDecision(
                DecisionId: "dec-task-a1",
                TaskId: "task",
                ContractRef: "sha256:c",
                EvidenceRef: "sha256:e",
                Verdict: AcceptanceVerdict.Rejected,
                Attempt: 1,
                MaxAttempts: 4,
                GateL1: new GateL1Result(
                    GateStatus.Fail, CriteriaTotal: 2, CriteriaPassed: 1, now,
                    [new GateL1Failure("tests-pass", "dotnet test exited 1")]),
                FalseCompletionGuard: new FalseCompletionGuard(EvidencePresent: true),
                DecidedBy: new DecidedBy("acc-policy-1.0"),
                NextAction: NextAction.ReturnToProducer,
                CreatedAt: now);
            await _runStore.WriteAcceptanceAsync(decision, Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false);

            // Act
            var result = await _facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.Rejected, result.Value.Verdict);
            Assert.AreEqual(NextAction.ReturnToProducer, result.Value.NextAction);
            Assert.AreEqual(1, result.Value.GateL1.Failures.Count);
            Assert.AreEqual("tests-pass", result.Value.GateL1.Failures[0].CriterionId);
            Assert.AreEqual("dotnet test exited 1", result.Value.GateL1.Failures[0].Message);
            Assert.IsNull(result.Value.GateL2);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task GetAcceptanceAsync_ProjectsTheEvidenceRule(bool evidencePresent)
        {
            // Arrange — AB#836: both gates pass, so only the evidence rule tells "no files
            // changed" apart from a judged rejection.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var decision = new AcceptanceDecision(
                DecisionId: "dec-task-a1",
                TaskId: "task",
                ContractRef: "sha256:c",
                EvidenceRef: "sha256:e",
                Verdict: evidencePresent ? AcceptanceVerdict.Accepted : AcceptanceVerdict.Rejected,
                Attempt: 1,
                MaxAttempts: 4,
                GateL1: new GateL1Result(GateStatus.Pass, CriteriaTotal: 2, CriteriaPassed: 2, now),
                FalseCompletionGuard: new FalseCompletionGuard(EvidencePresent: evidencePresent),
                DecidedBy: new DecidedBy("acc-policy-1.0"),
                NextAction: evidencePresent ? NextAction.EmitCompleted : NextAction.ReturnToProducer,
                CreatedAt: now);
            await _runStore.WriteAcceptanceAsync(decision, Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false);

            // Act
            var result = await _facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(evidencePresent, result.Value.EvidencePresent);
        }

        // ADR-0023 D5: a verified audit finding on a Light run supersedes the sealed decision
        // on read; an agreeing audit leaves it as sealed.
        [TestMethod]
        [DataRow(true, AcceptanceVerdict.ReviewQueue)]
        [DataRow(false, AcceptanceVerdict.Accepted)]
        public async Task GetAcceptanceAsync_LightLane_VerifiedAudit_ReadsTheSupersedingDecision(bool finding, AcceptanceVerdict expected)
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            var sealedDecision = await SealLightDecisionAsync(store, runId, GovernanceLane.Light).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var auditL2 = new GateL2Result(finding ? GateL2Status.Fail : GateL2Status.Pass, finding ? 0.2 : 0.9, 0.8, false, now);
            var superseding = AcceptanceDecisionFactory.SupersedeOnAudit(sealedDecision, auditL2, "acc-policy-1.0+audit", now);
            await store.WriteAcceptanceAuditAsync(
                Ulid.Parse(runId),
                new AcceptanceAuditRecord(sealedDecision.DecisionId, sealedDecision.LedgerEventRef, auditL2, superseding is not null, now, superseding),
                CancellationToken.None).ConfigureAwait(false);

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(expected, result.Value.Verdict);
        }

        // Should-fix 2: run code can write acceptance-audit.json. An unverified record is never
        // honoured, and on a Full-lane run (the switch off) the file is ignored entirely.
        [TestMethod]
        [DataRow(GovernanceLane.Full)]
        [DataRow(GovernanceLane.Light)]
        public async Task GetAcceptanceAsync_PlantedAuditRecord_IsIgnored(GovernanceLane lane)
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            var sealedDecision = await SealLightDecisionAsync(store, runId, lane).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var fail = new GateL2Result(GateL2Status.Fail, 0.1, 0.8, false, now);
            var planted = new AcceptanceAuditRecord(
                sealedDecision.DecisionId, sealedDecision.LedgerEventRef, fail, true, now,
                AcceptanceDecisionFactory.SupersedeOnAudit(sealedDecision, fail, "acc-policy-1.0+audit", now),
                LedgerEventRef: "0000");
            await File.WriteAllTextAsync(
                Path.Combine(store.RunDirectory(Ulid.Parse(runId)), RunStore.AcceptanceAuditFileName),
                JsonSerializer.Serialize(planted, AQueen.Types.Serialization.AQueenJson.Options)).ConfigureAwait(false);

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.Accepted, result.Value.Verdict, "a planted record is not honoured");
        }

        // AB#847: whether the audit applies is decided by the verified sealed decision (an L2
        // lane skip), never by the Lane in outcome.json, which run code can rewrite.
        [TestMethod]
        public async Task GetAcceptanceAsync_LightLane_VerifiedFinding_OutcomeLaneFlippedToFull_ServesReviewQueue()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            var sealedDecision = await SealLightDecisionAsync(store, runId, GovernanceLane.Light).ConfigureAwait(false);
            await WriteFindingAsync(store, runId, sealedDecision).ConfigureAwait(false);
            var outcomePath = Path.Combine(store.RunDirectory(Ulid.Parse(runId)), "outcome.json");
            var outcome = JsonSerializer.Deserialize<Outcome>(await File.ReadAllTextAsync(outcomePath).ConfigureAwait(false), AQueen.Types.Serialization.AQueenJson.Options);
            await File.WriteAllTextAsync(
                outcomePath, JsonSerializer.Serialize(outcome with { Lane = GovernanceLane.Full }, AQueen.Types.Serialization.AQueenJson.Indented)).ConfigureAwait(false);

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict, "a flipped Lane does not hide the finding");
        }

        [TestMethod]
        public async Task GetAcceptanceAsync_LightLane_VerifiedFinding_GarbageOutcome_ServesReviewQueue()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            var sealedDecision = await SealLightDecisionAsync(store, runId, GovernanceLane.Light).ConfigureAwait(false);
            await WriteFindingAsync(store, runId, sealedDecision).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(store.RunDirectory(Ulid.Parse(runId)), "outcome.json"), "{ not json").ConfigureAwait(false);

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict, "a corrupted outcome does not hide the finding");
        }

        // AB#847: an accepted decision is served as accepted only when its seal verifies. One
        // that does not (rewritten by run code) is served for human review.
        [TestMethod]
        public async Task GetAcceptanceAsync_AcceptedDecisionThatDoesNotVerify_ServesReviewQueue()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            await SealLightDecisionAsync(store, runId, GovernanceLane.Full).ConfigureAwait(false);
            var acceptancePath = Path.Combine(store.RunDirectory(Ulid.Parse(runId)), "acceptance.json");
            var text = await File.ReadAllTextAsync(acceptancePath).ConfigureAwait(false);
            await File.WriteAllTextAsync(acceptancePath, text.Replace("\"attempt\": 1", "\"attempt\": 2", StringComparison.Ordinal)).ConfigureAwait(false);
            Assert.IsNull(await store.ReadVerifiedAcceptanceAsync(Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false), "precondition");

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);
            var served = await ServedAcceptance.ReadAsync(store, Ulid.Parse(runId), _index.Get(runId).Acceptance, legacyGate: null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, result.Value.NextAction);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, true), served.Summary);
        }

        // AB#880: the run row is the floor. Run code can delete acceptance-audit.json, so a run
        // the row records in review is never served accepted from the files it left behind.
        [TestMethod]
        public async Task GetAcceptanceAsync_AuditedLightRun_AuditRecordDeleted_ServesReviewQueue()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            var sealedDecision = await SealLightDecisionAsync(store, runId, GovernanceLane.Light).ConfigureAwait(false);
            await WriteFindingAsync(store, runId, sealedDecision).ConfigureAwait(false);
            _index.RecordAcceptance(runId, new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditFinding, true));
            File.Delete(Path.Combine(store.RunDirectory(Ulid.Parse(runId)), RunStore.AcceptanceAuditFileName));

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);
            var served = await ServedAcceptance.ReadAsync(store, Ulid.Parse(runId), _index.Get(runId).Acceptance, legacyGate: null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict, "deleting the audit record does not restore the accepted decision");
            Assert.AreEqual(NextAction.EscalateHuman, result.Value.NextAction);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.AuditRecordMissing, true), served.Summary);
        }

        // AB#880: a row moved off accepted for any reason other than an audit is served for
        // review as unverified when the files still read accepted.
        [TestMethod]
        [DataRow(AcceptanceVerdict.Rejected, RunAcceptanceReasons.JudgeBelowBar)]
        [DataRow(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified)]
        public async Task GetAcceptanceAsync_RowNotAccepted_FilesAccepted_ServesReviewQueueUnverified(AcceptanceVerdict rowVerdict, string rowReason)
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            await SealLightDecisionAsync(store, runId, GovernanceLane.Full).ConfigureAwait(false);
            _index.RecordAcceptance(runId, new RunAcceptanceSummary(rowVerdict, rowReason, true));

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);
            var served = await ServedAcceptance.ReadAsync(store, Ulid.Parse(runId), _index.Get(runId).Acceptance, legacyGate: null, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict);
            Assert.AreEqual(new RunAcceptanceSummary(AcceptanceVerdict.ReviewQueue, RunAcceptanceReasons.Unverified, true), served.Summary);
        }

        [TestMethod]
        public async Task GetAcceptanceAsync_RowAndFilesAccepted_ServesAccepted()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            await SealLightDecisionAsync(store, runId, GovernanceLane.Full).ConfigureAwait(false);
            _index.RecordAcceptance(runId, new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true));

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.Accepted, result.Value.Verdict);
        }

        // AB#880: the files can make the served verdict worse than the row, never better.
        [TestMethod]
        public async Task GetAcceptanceAsync_RowAccepted_FilesInReview_ServesReviewQueue()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            var sealedDecision = await SealLightDecisionAsync(store, runId, GovernanceLane.Light).ConfigureAwait(false);
            await WriteFindingAsync(store, runId, sealedDecision).ConfigureAwait(false);
            _index.RecordAcceptance(runId, new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true));

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict);
        }

        // AB#854: a run that ended without success cannot vouch for an accepted decision, so with
        // no row (its row write failed) it is served for review, not accepted.
        [TestMethod]
        public async Task GetAcceptanceAsync_FailedRun_NoRow_FilesAccepted_ServesReviewQueue()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            await SealLightDecisionAsync(store, runId, GovernanceLane.Full).ConfigureAwait(false);
            _index.MarkRunning(runId);
            _index.Fail(runId, "boom", RunStopReason.Error);

            // Act
            var result = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsNull(_index.Get(runId).Acceptance, "precondition: no row recorded");
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, result.Value.Verdict);
            Assert.AreEqual(NextAction.EscalateHuman, result.Value.NextAction);
        }

        // AB#854: a stopped run holding an accepted row is served, listed and filtered as review.
        [TestMethod]
        public async Task StoppedRun_RowAccepted_IsReviewQueueInAcceptanceListAndVerdictFilter()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            await SealLightDecisionAsync(store, runId, GovernanceLane.Full).ConfigureAwait(false);
            _index.RecordAcceptance(runId, new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true));
            _index.MarkRunning(runId);
            _index.MarkStopped(runId, "stopped by owner", RunStopReason.Owner);

            // Act
            var acceptance = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);
            var all = await facade.GetRunsAsync().ConfigureAwait(false);
            var onlyAccepted = await facade.GetRunsAsync(verdict: AcceptanceVerdict.Accepted).ConfigureAwait(false);
            var onlyReview = await facade.GetRunsAsync(verdict: AcceptanceVerdict.ReviewQueue).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Stopped, _index.Get(runId).Status, "precondition");
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, acceptance.Value.Verdict);
            var listed = all.Value.Single(r => r.RunId == runId);
            Assert.AreEqual(AcceptanceVerdict.ReviewQueue, listed.Verdict);
            Assert.AreEqual(RunAcceptanceReasons.Unverified, listed.VerdictReason);
            Assert.IsTrue(listed.EvidencePresent);
            Assert.IsFalse(onlyAccepted.Value.Any(r => r.RunId == runId), "a stopped run never matches the accepted filter");
            Assert.IsTrue(onlyReview.Value.Any(r => r.RunId == runId));
        }

        [TestMethod]
        public async Task SucceededRun_RowAccepted_IsAcceptedInAcceptanceListAndVerdictFilter()
        {
            // Arrange
            var (facade, store) = SignedFacade();
            var runId = await StartedRunIdAsync(facade).ConfigureAwait(false);
            await SealLightDecisionAsync(store, runId, GovernanceLane.Full).ConfigureAwait(false);
            var row = new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true);
            _index.RecordAcceptance(runId, row);
            _index.MarkRunning(runId);
            _index.Complete(runId, SucceededOutcome(Ulid.Parse(runId)));

            // Act
            var acceptance = await facade.GetAcceptanceAsync(runId).ConfigureAwait(false);
            var all = await facade.GetRunsAsync().ConfigureAwait(false);
            var onlyAccepted = await facade.GetRunsAsync(verdict: AcceptanceVerdict.Accepted).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunStatus.Succeeded, _index.Get(runId).Status, "precondition");
            Assert.AreEqual(AcceptanceVerdict.Accepted, acceptance.Value.Verdict);
            Assert.AreEqual(NextAction.EmitCompleted, acceptance.Value.NextAction);
            var listed = all.Value.Single(r => r.RunId == runId);
            Assert.AreEqual(row, new RunAcceptanceSummary(listed.Verdict.Value, listed.VerdictReason, listed.EvidencePresent.Value));
            Assert.IsTrue(onlyAccepted.Value.Any(r => r.RunId == runId));
        }

        private static Outcome SucceededOutcome(Ulid runId) => new(
            RunId: runId, ContractId: Ulid.New(), TaskId: Ulid.New(), Result: OutcomeResult.Success,
            TotalSteps: 1, TotalDurationMs: 1, TotalUsage: new AQueen.Types.Ledger.ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [], CriticVerdict: CriticVerdict.Pass, CriticNotes: "ok", FailureHandling: null,
            Lane: GovernanceLane.Full, ResolvedLane: GovernanceLane.Full);

        private static async Task WriteFindingAsync(RunStore store, string runId, AcceptanceDecision sealedDecision)
        {
            var now = DateTimeOffset.UtcNow;
            var fail = new GateL2Result(GateL2Status.Fail, 0.2, 0.8, false, now);
            await store.WriteAcceptanceAuditAsync(
                Ulid.Parse(runId),
                new AcceptanceAuditRecord(
                    sealedDecision.DecisionId, sealedDecision.LedgerEventRef, fail, true, now,
                    AcceptanceDecisionFactory.SupersedeOnAudit(sealedDecision, fail, "acc-policy-1.0+audit", now)),
                CancellationToken.None).ConfigureAwait(false);
        }

        private (RunFacade Facade, RunStore Store) SignedFacade()
        {
            var store = new RunStore(_runsRoot, new AQueen.App.Engine.Persistence.HmacLedgerChainSigner(
                new AQueen.Tests.Mocks.FixedSecretProvider(AQueen.App.Engine.Persistence.HmacLedgerChainSigner.KeyName, "facade-test-key")));
            var facade = new RunFacade(
                _index, new RunQueue(), store, new RunCancellationRegistry(_index), new StubRunInputAwaiter(),
                StubWorkingDirPolicy.Unconfigured, new InMemoryProjectStore(TimeProvider.System), AQueen.Tests.TestBase.PhaseRecorders.For(store),
                AQueen.Tests.TestBase.PauseServices.For(_index, store), NullLogger<RunFacade>.Instance);
            return (facade, store);
        }

        private async Task<string> StartedRunIdAsync(RunFacade facade)
        {
            var started = await facade.StartRunAsync(new RunRequestDto { Goal = "make the tests pass", WorkingDir = _workingDir }).ConfigureAwait(false);
            return started.Value.RunId;
        }

        private static async Task<AcceptanceDecision> SealLightDecisionAsync(RunStore store, string runId, GovernanceLane lane)
        {
            var now = DateTimeOffset.UtcNow;
            var ulid = Ulid.Parse(runId);
            var decision = AcceptanceDecisionFactory.Create(
                "dec-task-a1", "task", "sha256:c", "sha256:e",
                new GateL1Result(GateStatus.Pass, CriteriaTotal: 1, CriteriaPassed: 1, now),
                lane == GovernanceLane.Light
                    ? AcceptanceDecisionFactory.SkippedByLane(0.8, holdoutApplied: false, now)
                    : new GateL2Result(GateL2Status.Pass, 0.9, 0.8, false, now),
                evidencePresent: true, requiresVerification: true, attempt: 1, maxAttempts: 4,
                policyVersion: "acc-policy-1.0", createdAt: now);
            var sealedDecision = await store.WriteAcceptanceAsync(decision, ulid, CancellationToken.None).ConfigureAwait(false);
            await store.WriteOutcomeAsync(
                new Outcome(
                    RunId: ulid, ContractId: Ulid.New(), TaskId: Ulid.New(), Result: OutcomeResult.Success,
                    TotalSteps: 1, TotalDurationMs: 1, TotalUsage: new AQueen.Types.Ledger.ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
                    SuccessCriteria: [], CriticVerdict: CriticVerdict.Pass, CriticNotes: "ok", FailureHandling: null,
                    Lane: lane, ResolvedLane: lane),
                CancellationToken.None).ConfigureAwait(false);
            return sealedDecision;
        }

        [TestMethod]
        public async Task GetAcceptanceAsync_UnknownRun_FailsNotFound()
        {
            // Act
            var result = await _facade.GetAcceptanceAsync(UnknownRunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task GetAcceptanceAsync_NoDecisionYet_FailsNotAvailable()
        {
            // Arrange — the run has other artifacts but the Critic has not decided.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "contract.json");

            // Act
            var result = await _facade.GetAcceptanceAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotAvailable, result.Error.Code);
        }

        // ---- agents ----

        [TestMethod]
        public async Task GetAgentsAsync_ModelCalls_OrdersActorsByFirstCall()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "model-calls.jsonl");

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(
                new[] { "ide-ant", "gate1", "critic", "semantic-grader" },
                result.Value.Agents.Select(a => a.ActorId).ToArray());
        }

        [TestMethod]
        public async Task GetAgentsAsync_ModelCalls_SumsOneActorsCallsExactly()
        {
            // Arrange — ide-ant made 4 of the fixture's 7 calls (steps 1, 2, 3, 4).
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "model-calls.jsonl");

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var ant = result.Value.Agents.Single(a => a.ActorId == "ide-ant");
            Assert.AreEqual(4, ant.Calls);
            Assert.AreEqual(8L, ant.InputTokens);
            Assert.AreEqual(148L, ant.OutputTokens);
            Assert.AreEqual(84876L, ant.CacheReadTokens);
            Assert.AreEqual(94045L, ant.CacheCreationTokens);
            Assert.AreEqual(new Money("USD", "0.386163"), ant.Cost);
            Assert.AreEqual(17522L, ant.TotalDurationMs);
            Assert.AreEqual(DateTimeOffset.Parse("2026-10-19T04:45:56.5697224+00:00", CultureInfo.InvariantCulture), ant.FirstCallAt);
            Assert.AreEqual(DateTimeOffset.Parse("2026-10-19T04:46:18.9925459+00:00", CultureInfo.InvariantCulture), ant.LastCallAt);
            Assert.AreEqual(4, ant.LastStepNumber);
        }

        [TestMethod]
        public async Task GetAgentsAsync_ModelCalls_TotalsSpanEveryActor()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "model-calls.jsonl");

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var totals = result.Value.Totals;
            Assert.AreEqual(7, totals.Calls);
            Assert.AreEqual(14L, totals.InputTokens);
            Assert.AreEqual(571L, totals.OutputTokens);
            Assert.AreEqual(163944L, totals.CacheReadTokens);
            Assert.AreEqual(143922L, totals.CacheCreationTokens);
            Assert.AreEqual(new Money("USD", "0.597821"), totals.Cost);
            Assert.AreEqual(33195L, totals.TotalDurationMs);
        }

        // AB#822: rows recorded before the provenance fields existed still roll up —
        // under one model entry with a null provider and host.
        [TestMethod]
        public async Task GetAgentsAsync_PreProvenanceRows_RollUpUnderNullProviderAndHost()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "model-calls.jsonl");

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var ant = result.Value.Agents.Single(a => a.ActorId == "ide-ant");
            var antModel = ant.Models.Single();
            Assert.AreEqual("sonnet", antModel.ModelId);
            Assert.IsNull(antModel.Provider);
            Assert.IsNull(antModel.Host);
            Assert.AreEqual(4, antModel.Calls);
            Assert.AreEqual(new Money("USD", "0.386163"), antModel.Cost);
            Assert.AreEqual("sonnet", ant.LastModelId);
            Assert.IsNull(ant.LastProvider);
            Assert.IsNull(ant.LastHost);
            var totalModel = result.Value.Totals.Models.Single();
            Assert.AreEqual(7, totalModel.Calls);
            Assert.AreEqual(new Money("USD", "0.597821"), totalModel.Cost);
        }

        [TestMethod]
        public async Task GetAgentsAsync_Models_GroupByModelProviderAndHost_OrderedByCallsThenModelId()
        {
            // Arrange — ide-ant: qwen3 on ollama twice, then one claude-sonnet-4-6 call
            // on anthropic and one a-model call on llama.cpp (the 1-call tie is broken
            // by model id).
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", string.Join("\n",
                CallLine(runId, "ide-ant", 1, "0.000000", modelId: "qwen3", provider: "ollama", host: "localhost:11434"),
                CallLine(runId, "ide-ant", 2, "0.000000", modelId: "qwen3", provider: "ollama", host: "localhost:11434"),
                CallLine(runId, "ide-ant", 3, "0.1234567", modelId: "claude-sonnet-4-6", provider: "anthropic", host: "api.anthropic.com"),
                CallLine(runId, "ide-ant", 4, "0.000001", modelId: "a-model", provider: "llamacpp", host: "gpu-box:8080"))
                + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(
                new[]
                {
                    "qwen3|ollama|localhost:11434|2|0.000000",
                    "a-model|llamacpp|gpu-box:8080|1|0.000001",
                    "claude-sonnet-4-6|anthropic|api.anthropic.com|1|0.1234567",
                },
                Describe(result.Value.Agents.Single().Models));
        }

        [TestMethod]
        public async Task GetAgentsAsync_SameModelFromTwoProviders_IsTwoEntries()
        {
            // Arrange — after a failover the same model id was served by a second provider.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", string.Join("\n",
                CallLine(runId, "ide-ant", 1, "0.100000", modelId: "sonnet", provider: "anthropic", host: "api.anthropic.com"),
                CallLine(runId, "ide-ant", 2, "0.200000", modelId: "sonnet", provider: "claude-cli"))
                + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(
                new[] { "sonnet|anthropic|api.anthropic.com|1|0.100000", "sonnet|claude-cli||1|0.200000" },
                Describe(result.Value.Agents.Single().Models));
        }

        [TestMethod]
        public async Task GetAgentsAsync_LastModel_IsTheLatestStartNotTheLastLine()
        {
            // Arrange — the llama.cpp call starts last but is written first.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", string.Join("\n",
                CallLine(runId, "ide-ant", 2, "0.000000", startSecond: 30, modelId: "a-model", provider: "llamacpp", host: "gpu-box:8080"),
                CallLine(runId, "ide-ant", 1, "0.000000", startSecond: 10, modelId: "qwen3", provider: "ollama", host: "localhost:11434"))
                + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var ant = result.Value.Agents.Single();
            Assert.AreEqual("a-model", ant.LastModelId);
            Assert.AreEqual("llamacpp", ant.LastProvider);
            Assert.AreEqual("gpu-box:8080", ant.LastHost);
        }

        [TestMethod]
        public async Task GetAgentsAsync_LastModel_OnAStartedAtTie_IsTheLaterLine()
        {
            // Arrange — both calls start at the same instant; the later line wins.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", string.Join("\n",
                CallLine(runId, "ide-ant", 1, "0.000000", startSecond: 20, modelId: "qwen3", provider: "ollama", host: "localhost:11434"),
                CallLine(runId, "ide-ant", 1, "0.000000", startSecond: 20, modelId: "a-model", provider: "llamacpp", host: "gpu-box:8080"))
                + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            var ant = result.Value.Agents.Single();
            Assert.AreEqual("a-model", ant.LastModelId);
            Assert.AreEqual("llamacpp", ant.LastProvider);
            Assert.AreEqual("gpu-box:8080", ant.LastHost);
        }

        [TestMethod]
        public async Task GetAgentsAsync_TotalsModels_SpanEveryActorWithExactDecimals()
        {
            // Arrange — two actors share the anthropic model; the critic adds a CLI call.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", string.Join("\n",
                CallLine(runId, "ide-ant", 1, "0.1", modelId: "claude-sonnet-4-6", provider: "anthropic", host: "api.anthropic.com"),
                CallLine(runId, "gate1", 2, "0.2", modelId: "claude-sonnet-4-6", provider: "anthropic", host: "api.anthropic.com"),
                CallLine(runId, "critic", 3, "0.0000005", modelId: "claude-opus-4", provider: "claude-cli"))
                + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(
                new[] { "claude-sonnet-4-6|anthropic|api.anthropic.com|2|0.300000", "claude-opus-4|claude-cli||1|0.0000005" },
                Describe(result.Value.Totals.Models));
        }

        [TestMethod]
        public async Task GetAgentsAsync_NoCallsYet_TotalsHaveNoModels()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(0, result.Value.Totals.Models.Count);
        }

        [TestMethod]
        public async Task GetAgentsAsync_CostSum_IsExactDecimalNotFloatingPoint()
        {
            // Arrange — 0.1 + 0.2 is 0.30000000000000004 in double.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl",
                CallLine(runId, "ide-ant", 1, "0.1") + "\n" + CallLine(runId, "ide-ant", 2, "0.2") + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("0.300000", result.Value.Agents[0].Cost.Amount);
            Assert.AreEqual(0.3m, decimal.Parse(result.Value.Totals.Cost.Amount, CultureInfo.InvariantCulture));
        }

        [TestMethod]
        public async Task GetAgentsAsync_CostAmounts_PadToSixDecimalsButNeverRound()
        {
            // Arrange — a sum carrying more than the gateways' six decimals.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl",
                CallLine(runId, "ide-ant", 1, "0.1234567") + "\n" + CallLine(runId, "gate1", 2, "0.000001") + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual("0.1234567", result.Value.Agents.Single(a => a.ActorId == "ide-ant").Cost.Amount);
            Assert.AreEqual("0.000001", result.Value.Agents.Single(a => a.ActorId == "gate1").Cost.Amount);
            Assert.AreEqual("0.1234577", result.Value.Totals.Cost.Amount);
        }

        [TestMethod]
        public async Task GetAgentsAsync_ActorWhoseEarliestCallIsLaterInTheFile_IsOrderedByThatCall()
        {
            // Arrange — file order alpha, beta; beta's second row is the run's earliest call.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", string.Join("\n",
                CallLine(runId, "alpha", 1, "0.1", startSecond: 20),
                CallLine(runId, "beta", 2, "0.1", startSecond: 30),
                CallLine(runId, "beta", 3, "0.1", startSecond: 5)) + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(new[] { "beta", "alpha" }, result.Value.Agents.Select(a => a.ActorId).ToArray());
        }

        [TestMethod]
        public async Task GetAgentsAsync_FirstCallTie_IsBrokenByActorId()
        {
            // Arrange — same first-call instant; the file lists delta before charlie.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", string.Join("\n",
                CallLine(runId, "delta", 1, "0.1", startSecond: 40),
                CallLine(runId, "charlie", 1, "0.1", startSecond: 40)) + "\n").ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            CollectionAssert.AreEqual(new[] { "charlie", "delta" }, result.Value.Agents.Select(a => a.ActorId).ToArray());
        }

        [TestMethod]
        public async Task GetAgentsAsync_NonUsdCost_FailsLoud()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl",
                CallLine(runId, "ide-ant", 1, "0.1", currency: "EUR") + "\n").ConfigureAwait(false);

            // Act + Assert
            await Assert.ThrowsExactlyAsync<InvalidDataException>(
                async () => await _facade.GetAgentsAsync(runId).ConfigureAwait(false)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task GetAgentsAsync_NoCallsYet_ReturnsEmptyAgentsAndZeroTotals()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(0, result.Value.Agents.Count);
            Assert.AreEqual(0, result.Value.Totals.Calls);
            Assert.AreEqual("0.000000", result.Value.Totals.Cost.Amount);
        }

        [TestMethod]
        public async Task GetAgentsAsync_TornFinalLine_IsSkipped()
        {
            // Arrange — a live run's appender is mid-write on the last row.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            var full = CallLine(runId, "ide-ant", 1, "0.1");
            var torn = CallLine(runId, "ide-ant", 2, "0.2")[..40];
            await WriteRunFileAsync(runId, "model-calls.jsonl", full + "\n" + torn).ConfigureAwait(false);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(1, result.Value.Totals.Calls);
        }

        [TestMethod]
        public async Task GetAgentsAsync_CorruptMiddleLine_FailsLoud()
        {
            // Arrange — the same torn row in a NON-final position is real corruption.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            var torn = CallLine(runId, "ide-ant", 1, "0.1")[..40];
            await WriteRunFileAsync(runId, "model-calls.jsonl",
                torn + "\n" + CallLine(runId, "ide-ant", 2, "0.2") + "\n").ConfigureAwait(false);

            // Act + Assert
            await Assert.ThrowsExactlyAsync<JsonException>(
                async () => await _facade.GetAgentsAsync(runId).ConfigureAwait(false)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task GetAgentsAsync_WhileTheAuditorHoldsTheFileOpen_StillReads()
        {
            // Arrange — the handle File.AppendAllTextAsync holds mid-append
            // (Append / Write / FileShare.Read). A FileShare.Read reader cannot open
            // alongside it, and the reverse order fails the engine's write.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "model-calls.jsonl", CallLine(runId, "ide-ant", 1, "0.1") + "\n").ConfigureAwait(false);
            var path = Path.Combine(_runsRoot, runId, "model-calls.jsonl");
            using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);

            // Act
            var result = await _facade.GetAgentsAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(1, result.Value.Totals.Calls);
        }

        [TestMethod]
        public async Task GetAgentsAsync_UnknownRun_FailsNotFound()
        {
            // Act
            var result = await _facade.GetAgentsAsync(UnknownRunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error.Code);
        }

        // ---- diff ----

        [TestMethod]
        public async Task GetDiffAsync_Snapshot_ProjectsEntries()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "diff.json");

            // Act
            var result = await _facade.GetDiffAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.IsFalse(result.Value.Truncated);
            Assert.AreEqual(1, result.Value.Entries.Count);
            var entry = result.Value.Entries[0];
            Assert.AreEqual("src/Calculator.cs", entry.Path);
            Assert.AreEqual(RunDiffEntryStatus.Modified, entry.Status);
            StringAssert.Contains(entry.BeforeContent, "=> x - y;");
            StringAssert.Contains(entry.AfterContent, "=> x + y;");
        }

        [TestMethod]
        public async Task GetDiffAsync_WhileTheEngineRewritesALargeDiff_NeverServesATornDocument()
        {
            // Arrange — a ~500K-char diff.json that the engine keeps rewriting while the
            // API polls it. An in-place write (truncate + chunked writes) is readable
            // mid-write and fails to parse; the atomic swap never is. Detection is
            // probabilistic (it needs a read to overlap a write) but a pass is not.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await _runStore.WriteDiffSnapshotAsync(LargeDiff(runId, 'a'), CancellationToken.None).ConfigureAwait(false);
            const int rewrites = 20;
            var writer = Task.Run(async () =>
            {
                for (var i = 0; i < rewrites; i++)
                {
                    var fill = (char)('b' + (i % 20));
                    await _runStore.WriteDiffSnapshotAsync(LargeDiff(runId, fill), CancellationToken.None).ConfigureAwait(false);
                    await Task.Delay(25).ConfigureAwait(false);
                }
            });

            // Act
            var reads = 0;
            var failures = new List<string>();
            while (!writer.IsCompleted)
            {
                try
                {
                    var result = await _facade.GetDiffAsync(runId).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        failures.Add(result.Error.Code);
                    }
                }
                catch (JsonException ex)
                {
                    failures.Add(ex.Message);
                }

                reads++;
            }

            await writer.ConfigureAwait(false);

            // Assert — every read parsed a whole document; the writer never failed.
            Assert.IsTrue(reads > 0, "the reader must have polled while the writer ran");
            Assert.AreEqual(0, failures.Count, $"{failures.Count} of {reads} reads failed: {string.Join(" | ", failures.Take(3))}");
        }

        [TestMethod]
        [DataRow("contract.json")]
        [DataRow("acceptance.json")]
        [DataRow("diff.json")]
        public async Task RunStoreWrite_WhileAnApiReaderHoldsTheFile_SwapsTheDocumentIn(string artifact)
        {
            // Arrange — the API reader's open handle on the current document. The engine's
            // File.Replace swap only succeeds against a reader that shares Delete.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteArtifactAsync(artifact, runId, "first-version").ConfigureAwait(false);
            var path = Path.Combine(_runsRoot, runId, artifact);

            using (await RunArtifactReader.OpenSharedAsync(path, CancellationToken.None).ConfigureAwait(false))
            {
                // Act
                await WriteArtifactAsync(artifact, runId, "second-version").ConfigureAwait(false);
            }

            // Assert — the new document is in place and no .tmp is left behind.
            StringAssert.Contains(await File.ReadAllTextAsync(path).ConfigureAwait(false), "second-version");
            Assert.IsFalse(File.Exists(path + ".tmp"));
        }

        [TestMethod]
        public async Task GetDiffAsync_UnknownRun_FailsNotFound()
        {
            // Act
            var result = await _facade.GetDiffAsync(UnknownRunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task GetDiffAsync_NotCapturedYet_FailsNotAvailable()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            CopyFixture(runId, "model-calls.jsonl");

            // Act
            var result = await _facade.GetDiffAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotAvailable, result.Error.Code);
        }

        // ---- progress (AB#814) ----

        [TestMethod]
        public async Task GetProgressAsync_RecordedStages_ProjectsPhaseAndHistory()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            var planning = new DateTimeOffset(2026, 10, 19, 4, 45, 0, TimeSpan.Zero);
            var acting = planning.AddSeconds(2);
            _runStore.WriteProgress(new RunProgress(
                runId, RunPhase.Acting, acting,
                [new RunPhaseMark(RunPhase.Planning, planning), new RunPhaseMark(RunPhase.Acting, acting)]));

            // Act
            var result = await _facade.GetProgressAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(runId, result.Value.RunId);
            Assert.AreEqual(RunPhase.Acting, result.Value.Phase);
            Assert.AreEqual(acting, result.Value.PhaseStartedAt);
            CollectionAssert.AreEqual(
                new[] { RunPhase.Planning, RunPhase.Acting },
                result.Value.History.Select(m => m.Phase).ToArray());
            CollectionAssert.AreEqual(
                new[] { planning, acting },
                result.Value.History.Select(m => m.StartedAt).ToArray());
        }

        [TestMethod]
        public async Task GetProgressAsync_NullHistoryMark_IsSkipped()
        {
            // Arrange - a hand-edited or torn document can carry "history":[null];
            // the projection drops the hole instead of throwing.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "progress.json",
                $"{{\"runId\":\"{runId}\",\"phase\":\"acting\",\"phaseStartedAt\":\"2026-10-19T04:45:02+00:00\","
                + "\"history\":[null,{\"phase\":\"acting\",\"startedAt\":\"2026-10-19T04:45:02+00:00\"}]}")
                .ConfigureAwait(false);

            // Act
            var result = await _facade.GetProgressAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.IsSuccess ? string.Empty : result.Error.Message);
            CollectionAssert.AreEqual(new[] { RunPhase.Acting }, result.Value.History.Select(m => m.Phase).ToArray());
        }

        [TestMethod]
        public async Task GetProgressAsync_UnknownRun_FailsNotFound()
        {
            // Act
            var result = await _facade.GetProgressAsync(UnknownRunId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error.Code);
        }

        [TestMethod]
        public async Task GetProgressAsync_NoStageRecordedYet_FailsNotAvailable()
        {
            // Arrange - a registered run with no run directory at all.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.GetProgressAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotAvailable, result.Error.Code);
        }

        [TestMethod]
        public async Task GetProgressAsync_UnparseableDocument_FailsNotAvailable()
        {
            // Arrange - progress is illumination: a torn or corrupt document reads as
            // "no stage yet", never as a server error.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            await WriteRunFileAsync(runId, "progress.json", "{ not json").ConfigureAwait(false);

            // Act
            var result = await _facade.GetProgressAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.NotAvailable, result.Error.Code);
        }

        [TestMethod]
        public async Task GetProgressAsync_WhileTheDashboardPolls_EngineSwapStillSucceeds()
        {
            // Arrange - the dashboard polls progress while the engine replaces it; the
            // facade must read through the share-tolerant reader, never block the swap.
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            var start = new DateTimeOffset(2026, 10, 19, 4, 45, 0, TimeSpan.Zero);
            _runStore.WriteProgress(new RunProgress(runId, RunPhase.Planning, start, [new RunPhaseMark(RunPhase.Planning, start)]));
            using var cts = new CancellationTokenSource();
            var reader = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    await _facade.GetProgressAsync(runId).ConfigureAwait(false);
                }
            });

            // Act
            for (var i = 1; i <= 50; i++)
            {
                var at = start.AddSeconds(i);
                _runStore.WriteProgress(new RunProgress(runId, RunPhase.Acting, at, [new RunPhaseMark(RunPhase.Acting, at)]));
            }

            await cts.CancelAsync().ConfigureAwait(false);
            await reader.ConfigureAwait(false);
            var result = await _facade.GetProgressAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(start.AddSeconds(50), result.Value.PhaseStartedAt);
        }

        // ---- completedAt ----

        [TestMethod]
        public async Task GetRunAsync_ActiveRun_HasNoCompletedAt()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            _index.MarkRunning(runId);

            // Act
            var result = await _facade.GetRunAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.IsNull(result.Value.CompletedAt);
        }

        [TestMethod]
        public async Task GetRunAsync_TerminalRun_CarriesCompletedAt()
        {
            // Arrange
            var runId = await StartedRunIdAsync().ConfigureAwait(false);
            var before = DateTimeOffset.UtcNow;
            _index.MarkStopped(runId, RunInterruption.StoppedReason, RunStopReason.Owner);

            // Act
            var result = await _facade.GetRunAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess);
            Assert.IsNotNull(result.Value.CompletedAt);
            Assert.IsTrue(result.Value.CompletedAt >= before, "CompletedAt must be stamped when the run stops.");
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

        private static async Task SealFixtureAcceptanceAsync(RunStore store, string runId)
        {
            var json = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", "acceptance.json")).ConfigureAwait(false);
            var decision = JsonSerializer.Deserialize<AcceptanceDecision>(json, AQueen.Types.Serialization.AQueenJson.Options);
            await store.WriteAcceptanceAsync(decision, Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false);
        }

        private void CopyFixture(string runId, string fileName)
        {
            var dir = Path.Combine(_runsRoot, runId);
            Directory.CreateDirectory(dir);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", fileName), Path.Combine(dir, fileName));
        }

        private async Task WriteContractWithExtraCriterionAsync(string runId, AQueen.Types.Contracts.SuccessCriterion extra)
        {
            var fixture = await File.ReadAllTextAsync(
                Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", "contract.json")).ConfigureAwait(false);
            var contract = JsonSerializer.Deserialize<AQueen.Types.Contracts.ExecutionContract>(
                fixture, AQueen.Types.Serialization.AQueenJson.Options);
            await _runStore.WriteContractAsync(
                contract with { RunId = Ulid.Parse(runId), SuccessCriteria = [.. contract.SuccessCriteria, extra] },
                CancellationToken.None).ConfigureAwait(false);
        }

        private async Task WriteRunFileAsync(string runId, string fileName, string content)
        {
            var dir = Path.Combine(_runsRoot, runId);
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content).ConfigureAwait(false);
        }

        // Writes one of the three atomically-swapped artifacts through its real RunStore
        // writer, with `marker` embedded in the document.
        private async Task WriteArtifactAsync(string artifact, string runId, string marker)
        {
            var ulid = Ulid.Parse(runId);
            switch (artifact)
            {
                case "contract.json":
                    var fixture = await File.ReadAllTextAsync(
                        Path.Combine(AppContext.BaseDirectory, "Fixtures", "RunDetail", "contract.json")).ConfigureAwait(false);
                    var contract = JsonSerializer.Deserialize<AQueen.Types.Contracts.ExecutionContract>(
                        fixture, AQueen.Types.Serialization.AQueenJson.Options);
                    await _runStore.WriteContractAsync(contract with { RunId = ulid, Goal = marker }, CancellationToken.None)
                        .ConfigureAwait(false);
                    break;
                case "acceptance.json":
                    var now = DateTimeOffset.UtcNow;
                    var decision = new AcceptanceDecision(
                        marker, "task", "sha256:c", "sha256:e", AcceptanceVerdict.Accepted, 1, 4,
                        new GateL1Result(GateStatus.Pass, 1, 1, now), new FalseCompletionGuard(EvidencePresent: true),
                        new DecidedBy("acc-policy-1.0"), NextAction.EmitCompleted, now);
                    await _runStore.WriteAcceptanceAsync(decision, ulid, CancellationToken.None).ConfigureAwait(false);
                    break;
                case "diff.json":
                    var diff = new DiffSnapshot(ulid, [new DiffEntry(marker, DiffStatus.Added, "B", "A", string.Empty, "x")], Truncated: false);
                    await _runStore.WriteDiffSnapshotAsync(diff, CancellationToken.None).ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(artifact), artifact, "not an atomically-written artifact");
            }
        }

        private static DiffSnapshot LargeDiff(string runId, char fill)
            => new(
                Ulid.Parse(runId),
                [new DiffEntry("src/Big.cs", DiffStatus.Modified, "BEFORE", "AFTER", new string('a', 250_000), new string(fill, 250_000))],
                Truncated: false);

        private static string[] Describe(IEnumerable<RunAgentModelMessage> models)
            => models.Select(m => $"{m.ModelId}|{m.Provider}|{m.Host}|{m.Calls}|{m.Cost.Amount}").ToArray();

        private static string CallLine(
            string runId, string actorId, int stepNumber, string costAmount, string currency = "USD", int? startSecond = null,
            string modelId = "sonnet", string provider = null, string host = null)
        {
            var startedAt = new DateTimeOffset(2026, 10, 19, 4, 45, startSecond ?? stepNumber, TimeSpan.Zero);
            var row = new AQueen.Types.Gateway.ModelCallAuditRow(
                CallId: Ulid.New(),
                RunId: Ulid.Parse(runId),
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                StepNumber: stepNumber,
                CallerActorId: actorId,
                ModelId: modelId,
                Attempt: 1,
                StartedAt: startedAt,
                FinishedAt: startedAt.AddMilliseconds(500),
                DurationMs: 500,
                InputTokens: 10,
                OutputTokens: 20,
                CacheReadTokens: 0,
                CacheCreationTokens: 0,
                Cost: new Money(currency, costAmount),
                StopReason: "ToolUse",
                Outcome: "success",
                ErrorClass: null,
                RequestHash: "REQ",
                ResponseHash: "RESP",
                Provider: provider,
                Host: host);
            return JsonSerializer.Serialize(row, AQueen.Types.Serialization.AQueenJson.Options);
        }
    }
}
