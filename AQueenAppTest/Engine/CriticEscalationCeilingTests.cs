using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Memory;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#776 / ADR-0020 Phase 2: an infrastructure cause caps L2 escalation at
    // max(mechanical floor, Concerns); governance and visibility causes still escalate.
    [TestClass]
    public class CriticEscalationCeilingTests
    {
        [TestMethod]
        public void Ceiling_StoppedRunWithMemoryOutage_LLMFail_IsConcerns()
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyMemoryFloor(mechanical, null, "IOException");

            // Act
            var verdict = ClampThenCeiling(CriticVerdict.Fail, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public void Ceiling_StoppedRunWithUnreadableSource_LLMFail_IsConcerns()
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyMemoryFloor(mechanical, [Claim(ProvenanceStatus.SourceUnreadable)], null);

            // Act
            var verdict = ClampThenCeiling(CriticVerdict.Fail, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        [DataRow(1, false, DisplayName = "EditUnseen")]
        [DataRow(0, true, DisplayName = "TestsIncomplete")]
        public void Ceiling_StoppedRunWithVisibilityGapOnly_LLMFail_EscalatesToFail(int unseen, bool testsIncomplete)
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyEvidenceFloor(mechanical, new Critic.EvidenceGaps(unseen, 0, testsIncomplete));

            // Act
            var verdict = ClampThenCeiling(CriticVerdict.Fail, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        [DataRow(ProvenanceStatus.SourceMissing)]
        [DataRow(ProvenanceStatus.ContentMismatch)]
        public void Ceiling_StoppedRunWithGovernanceProvenance_LLMFail_EscalatesToFail(ProvenanceStatus status)
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyMemoryFloor(mechanical, [Claim(status)], null);

            // Act
            var verdict = ClampThenCeiling(CriticVerdict.Fail, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public void Ceiling_StoppedRunWithDiskMismatch_LLMFail_EscalatesToFail()
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyEvidenceFloor(mechanical, new Critic.EvidenceGaps(0, 1));

            // Act
            var verdict = ClampThenCeiling(CriticVerdict.Fail, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public void Ceiling_StoppedRunWithOutageAndGovernance_LLMFail_IsConcerns()
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyEvidenceFloor(
                Critic.ApplyMemoryFloor(mechanical, [Claim(ProvenanceStatus.ContentMismatch)], "IOException"),
                new Critic.EvidenceGaps(1, 1));

            // Act
            var verdict = ClampThenCeiling(CriticVerdict.Fail, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public void Ceiling_FailFloorWithOutage_StaysFail()
        {
            // Arrange
            var mechanical = Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllFailCriteria());
            var effective = Critic.ApplyMemoryFloor(mechanical, null, "IOException");

            // Act
            var verdict = ClampThenCeiling(CriticVerdict.Pass, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        [DataRow(CriticVerdict.Pass)]
        [DataRow(CriticVerdict.Concerns)]
        public void Ceiling_StoppedRunWithOutage_NonFailVerdict_StaysAtFloor(CriticVerdict llm)
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyMemoryFloor(mechanical, null, "IOException");

            // Act
            var verdict = ClampThenCeiling(llm, effective, mechanical);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_StoppedRun_GovernanceProvenance_LLMSaysFail_EscalatesToFail()
        {
            // Act
            var verdict = await ReviewDiscreteAsync([Claim(ProvenanceStatus.SourceMissing)], null).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_StoppedRun_UnreadableSource_LLMSaysFail_CappedAtConcerns()
        {
            // Act
            var verdict = await ReviewDiscreteAsync([Claim(ProvenanceStatus.SourceUnreadable)], null).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_StoppedRun_OutageAndGovernanceProvenance_LLMSaysFail_CappedAtConcerns()
        {
            // Act
            var verdict = await ReviewDiscreteAsync([Claim(ProvenanceStatus.ContentMismatch)], "IOException").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        private static CriticVerdict ClampThenCeiling(CriticVerdict llm, Critic.TypedFloor effective, Critic.TypedFloor mechanical)
            => Critic.ApplyEscalationCeiling(
                Critic.ClampToFloor(llm, effective.Verdict, mechanical.Verdict), effective, mechanical.Verdict);

        private static async Task<CriticVerdict> ReviewDiscreteAsync(
            IReadOnlyList<ProvenanceCheckResult> provenance, string memoryUnavailableReason)
        {
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitVerdictResponse("fail", "agent thrashed"));
            var (verdict, _) = await new Critic(gateway)
                .ReviewDiscreteAsync(
                    CriticTestBuilders.MinimalContract(),
                    CriticTestBuilders.MinimalLedger(),
                    OutcomeResult.Stopped,
                    CriticTestBuilders.AllPassCriteria(),
                    CriticTestBuilders.NoDiff(),
                    provenance,
                    memoryUnavailableReason,
                    CancellationToken.None)
                .ConfigureAwait(false);
            return verdict;
        }

        private static Critic.TypedFloor Stopped()
            => Critic.ComputeTypedFloor(OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

        private static ProvenanceCheckResult Claim(ProvenanceStatus status)
            => new(Ulid.New(), Ulid.New(), status, "reason");
    }
}
