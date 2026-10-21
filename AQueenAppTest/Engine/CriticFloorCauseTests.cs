using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#776 / ADR-0020 Phase 1: every reason the floor sits above Pass is a typed cause in
    // exactly one class, carried with the floor. Verdict-neutral: no ceiling rule yet.
    [TestClass]
    public class CriticFloorCauseTests
    {
        [TestMethod]
        public void ComputeTypedFloor_FailedCriterion_IsMechanicalFailCauseNamingTheCriterion()
        {
            // Arrange
            var criteria = new[]
            {
                new CriterionResult("tests-pass", CriterionStatus.Fail),
                new CriterionResult("tests-untouched", CriterionStatus.Pass),
            };

            // Act
            var floor = Critic.ComputeTypedFloor(OutcomeResult.Success, criteria);

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.CriterionFailed, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Mechanical, cause.Class);
            Assert.AreEqual("tests-pass", cause.Detail);
            Assert.AreEqual(CriticVerdict.Fail, floor.Verdict);
        }

        [TestMethod]
        public void ComputeTypedFloor_FailureRun_IsMechanicalFailCause()
        {
            // Act
            var floor = Critic.ComputeTypedFloor(OutcomeResult.Failure, CriticTestBuilders.AllPassCriteria());

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.RunFailure, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Mechanical, cause.Class);
            Assert.AreEqual(CriticVerdict.Fail, floor.Verdict);
        }

        [TestMethod]
        public void ComputeTypedFloor_StoppedRun_IsMechanicalConcernsCause()
        {
            // Act
            var floor = Critic.ComputeTypedFloor(OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.RunStopped, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Mechanical, cause.Class);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        public void ComputeTypedFloor_SuccessAllPass_HasNoCauseAndIsPass()
        {
            // Act
            var floor = Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

            // Assert
            Assert.AreEqual(0, floor.Causes.Count);
            Assert.AreEqual(CriticVerdict.Pass, floor.Verdict);
        }

        [TestMethod]
        public void ApplyMemoryFloor_MemoryUnavailable_IsInfrastructureCause()
        {
            // Arrange
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

            // Act
            var floor = Critic.ApplyMemoryFloor(mechanical, null, "IOException");

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.MemoryUnavailable, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Infrastructure, cause.Class);
            Assert.AreEqual("IOException", cause.Detail);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        [DataRow(nameof(System.Text.Json.JsonException))]
        [DataRow(nameof(InvalidDataException))]
        public void ApplyMemoryFloor_CorruptMemoryStore_IsGovernanceCause(string reason)
        {
            // Arrange
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

            // Act
            var floor = Critic.ApplyMemoryFloor(mechanical, null, reason);

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.MemoryStoreCorrupt, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Governance, cause.Class);
            Assert.AreEqual(reason, cause.Detail);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        public void ApplyMemoryFloor_SourceMissingClaim_IsGovernanceCause()
            => AssertProvenanceCause(
                ProvenanceStatus.SourceMissing, Critic.FloorCauseKind.ProvenanceSourceMissing, FloorCauseClass.Governance);

        [TestMethod]
        public void ApplyMemoryFloor_ContentMismatchClaim_IsGovernanceCause()
            => AssertProvenanceCause(
                ProvenanceStatus.ContentMismatch, Critic.FloorCauseKind.ProvenanceContentMismatch, FloorCauseClass.Governance);

        [TestMethod]
        public void ApplyMemoryFloor_SourceUnreadableClaim_IsInfrastructureCause()
            => AssertProvenanceCause(
                ProvenanceStatus.SourceUnreadable, Critic.FloorCauseKind.ProvenanceSourceUnreadable, FloorCauseClass.Infrastructure);

        private static void AssertProvenanceCause(
            ProvenanceStatus status, Critic.FloorCauseKind expectedKind, FloorCauseClass expectedClass)
        {
            // Arrange
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());
            var provenance = new[] { Claim(status), Claim(status), Claim(ProvenanceStatus.Resolved) };

            // Act
            var floor = Critic.ApplyMemoryFloor(mechanical, provenance, null);

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(expectedKind, cause.Kind);
            Assert.AreEqual(expectedClass, cause.Class);
            Assert.AreEqual(2, cause.Count);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        public void ApplyMemoryFloor_AllResolved_AddsNoCause()
        {
            // Arrange
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

            // Act
            var floor = Critic.ApplyMemoryFloor(mechanical, [Claim(ProvenanceStatus.Resolved)], null);

            // Assert
            Assert.AreSame(mechanical, floor);
        }

        [TestMethod]
        public void ApplyMemoryFloor_StoppedRunWithOutage_KeepsBothCauses()
        {
            // Arrange
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

            // Act
            var floor = Critic.ApplyMemoryFloor(mechanical, null, "IOException");

            // Assert
            CollectionAssert.AreEqual(
                new[] { Critic.FloorCauseKind.RunStopped, Critic.FloorCauseKind.MemoryUnavailable },
                floor.Causes.Select(c => c.Kind).ToArray());
            Assert.IsTrue(floor.Has(FloorCauseClass.Mechanical));
            Assert.IsTrue(floor.Has(FloorCauseClass.Infrastructure));
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict, "two Concerns-weight causes never compound into Fail");
        }

        [TestMethod]
        public void ApplyEvidenceFloor_UnseenEdit_IsVisibilityCause()
        {
            // Act
            var floor = Critic.ApplyEvidenceFloor(Passing(), new Critic.EvidenceGaps(Unseen: 2, DiskMismatch: 0));

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.EditUnseen, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Visibility, cause.Class);
            Assert.AreEqual(2, cause.Count);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        public void ApplyEvidenceFloor_DiskMismatch_IsGovernanceCause()
        {
            // Act
            var floor = Critic.ApplyEvidenceFloor(Passing(), new Critic.EvidenceGaps(Unseen: 0, DiskMismatch: 1));

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.DiskContentMismatch, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Governance, cause.Class);
            Assert.AreEqual(1, cause.Count);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        public void ApplyEvidenceFloor_DiskUnreadable_IsGovernanceDiskMismatchCause()
        {
            // Act
            var floor = Critic.ApplyEvidenceFloor(Passing(), new Critic.EvidenceGaps(0, 0, DiskUnreadable: 2));

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.DiskContentMismatch, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Governance, cause.Class);
            Assert.AreEqual(2, cause.Count);
            Assert.AreEqual(RubricEvidence.Unreadable, cause.Detail);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        public void ApplyEvidenceFloor_TestsIncomplete_IsVisibilityCause()
        {
            // Act
            var floor = Critic.ApplyEvidenceFloor(Passing(), new Critic.EvidenceGaps(0, 0, TestsIncomplete: true));

            // Assert
            var cause = floor.Causes.Single();
            Assert.AreEqual(Critic.FloorCauseKind.TestsIncomplete, cause.Kind);
            Assert.AreEqual(FloorCauseClass.Visibility, cause.Class);
            Assert.AreEqual(CriticVerdict.Concerns, floor.Verdict);
        }

        [TestMethod]
        public void ApplyEvidenceFloor_NoGap_AddsNoCause()
        {
            // Arrange
            var mechanical = Passing();

            // Act
            var floor = Critic.ApplyEvidenceFloor(mechanical, default);

            // Assert
            Assert.AreSame(mechanical, floor);
        }

        [TestMethod]
        public void ApplyEvidenceFloor_GapOnFailFloor_StaysFail()
        {
            // Arrange
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllFailCriteria());

            // Act
            var floor = Critic.ApplyEvidenceFloor(mechanical, new Critic.EvidenceGaps(1, 1, TestsIncomplete: true));

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, floor.Verdict);
        }

        [TestMethod]
        public void CapsEscalation_OnlyInfrastructureCaps()
        {
            Assert.IsTrue(Critic.CapsEscalation(FloorCauseClass.Infrastructure));
            Assert.IsFalse(Critic.CapsEscalation(FloorCauseClass.Mechanical));
            Assert.IsFalse(Critic.CapsEscalation(FloorCauseClass.Governance));
            Assert.IsFalse(Critic.CapsEscalation(FloorCauseClass.Visibility));
            Assert.AreEqual(4, Enum.GetValues<FloorCauseClass>().Length);
        }

        [TestMethod]
        public async Task ReviewAsync_StoppedRunAndOutageAndGovernance_ReportsEachCauseClassOnceInOrder()
        {
            // Act
            var review = await Review(
                OutcomeResult.Stopped, [Claim(ProvenanceStatus.SourceMissing), Claim(ProvenanceStatus.ContentMismatch)], "IOException")
                .ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(
                new[] { FloorCauseClass.Mechanical, FloorCauseClass.Governance, FloorCauseClass.Infrastructure },
                review.FloorCauseClasses.ToArray());
        }

        [TestMethod]
        public async Task ReviewAsync_CleanRun_ReportsNoCauseClasses()
        {
            // Act
            var review = await Review(OutcomeResult.Success, null, null).ConfigureAwait(false);

            // Assert
            Assert.IsNull(review.FloorCauseClasses);
        }

        private static async Task<CriticReview> Review(
            OutcomeResult runResult, IReadOnlyList<ProvenanceCheckResult> provenance, string memoryUnavailableReason)
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitAssessmentResponse(0.95, "r"));
            return await new Critic(gateway)
                .ReviewAsync(
                    contract,
                    CriticTestBuilders.MinimalLedger(),
                    runResult,
                    CriticTestBuilders.AllPassCriteria(),
                    CriticTestBuilders.NoDiff(),
                    new AcceptanceInputs(CriticTestBuilders.EvidenceBundleFor(contract), true, Attempt: 1, MaxAttempts: 4),
                    provenance,
                    memoryUnavailableReason,
                    rubricEvidence: null,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        private static Critic.TypedFloor Passing()
            => Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

        private static ProvenanceCheckResult Claim(ProvenanceStatus status)
            => new(Ulid.New(), Ulid.New(), status, "reason");
    }
}
