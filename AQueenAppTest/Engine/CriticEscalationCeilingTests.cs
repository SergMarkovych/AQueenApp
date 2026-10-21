using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Configurations;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;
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
        public void Ceiling_StoppedRunWithDiskUnreadable_LLMFail_EscalatesToFail()
        {
            // Arrange
            var mechanical = Stopped();
            var effective = Critic.ApplyEvidenceFloor(mechanical, new Critic.EvidenceGaps(0, 0, DiskUnreadable: 1));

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

        [TestMethod]
        public async Task ReviewDiscreteAsync_StoppedRun_CorruptMemoryStore_LLMSaysFail_EscalatesToFail()
        {
            // Act
            var verdict = await ReviewDiscreteAsync(null, nameof(JsonException)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_CorruptMemoryStore_PromptSaysCorruptNotOutage()
        {
            // Arrange
            ModelRequest seen = null;
            var gateway = new FakeModelGateway(req =>
            {
                seen = req;
                return CriticTestBuilders.SubmitVerdictResponse("fail", "n");
            });

            // Act
            await new Critic(gateway)
                .ReviewDiscreteAsync(
                    CriticTestBuilders.MinimalContract(), CriticTestBuilders.MinimalLedger(), OutcomeResult.Stopped,
                    CriticTestBuilders.AllPassCriteria(), CriticTestBuilders.NoDiff(), null, nameof(JsonException), CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            var prompt = ((TextBlock)seen.Messages[0].Content[0]).Text;
            StringAssert.Contains(prompt, "ARMED but the memory store is CORRUPT (JsonException)");
            Assert.IsFalse(prompt.Contains("UNAVAILABLE", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_StoppedRun_MemoryStoreIOException_LLMSaysFail_CappedAtConcerns()
        {
            // Act
            var verdict = await ReviewDiscreteAsync(null, nameof(IOException)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        [DataRow(nameof(IOException))]
        [DataRow(nameof(UnauthorizedAccessException))]
        [DataRow(nameof(EndOfStreamException))]
        [DataRow(nameof(PathTooLongException))]
        [DataRow(nameof(DriveNotFoundException))]
        public async Task ReviewDiscreteAsync_StoppedRun_MemoryIoOrAccessFailure_LLMSaysFail_CappedAtConcerns(string reason)
        {
            // Act
            var verdict = await ReviewDiscreteAsync(null, reason).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        [TestMethod]
        [DataRow(nameof(NullReferenceException))]
        [DataRow(nameof(FileNotFoundException))]
        [DataRow(nameof(DirectoryNotFoundException))]
        [DataRow("SomeUnknownException")]
        public async Task ReviewDiscreteAsync_StoppedRun_MemoryFailureNotIoOrAccess_IsGovernance_EscalatesToFail(string reason)
        {
            // Act
            var floor = Critic.ApplyMemoryFloor(Stopped(), null, reason);
            var verdict = await ReviewDiscreteAsync(null, reason).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(FloorCauseClass.Governance, floor.Causes.Single(c => c.Kind != Critic.FloorCauseKind.RunStopped).Class);
            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public void ApplyMemoryFloor_EveryCoreLibIoExceptionExceptNotFound_IsInfrastructure()
        {
            // Arrange
            var ioTypes = typeof(IOException).Assembly.GetExportedTypes()
                .Where(t => typeof(IOException).IsAssignableFrom(t)
                    && t != typeof(FileNotFoundException) && t != typeof(DirectoryNotFoundException))
                .ToList();

            // Act
            var classes = ioTypes.ToDictionary(t => t.Name, t => Critic.ApplyMemoryFloor(Passing(), null, t.Name).Causes.Single().Class);

            // Assert
            Assert.IsTrue(ioTypes.Count >= 4, "the CoreLib IOException family was not found");
            foreach (var (name, causeClass) in classes)
            {
                Assert.AreEqual(FloorCauseClass.Infrastructure, causeClass, name);
            }
        }

        [TestMethod]
        public async Task RealStore_NullSubjectLine_RecallFailureIsGovernance_EscalationAllowed()
        {
            // Arrange: the line deserializes cleanly, then recall dereferences the null subject.
            var root = Path.Combine(Path.GetTempPath(), $"aqueen-ceiling-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var planted = new MemoryEvent(
                    Ulid.New(), Ulid.New(), MemoryEventKind.Decision, "an earlier goal", "post-verify governed outcome",
                    JsonDocument.Parse("{\"result\":\"Success\"}").RootElement, DateTimeOffset.UnixEpoch);
                var line = JsonSerializer.Serialize(planted, AQueenJson.Options)
                    .Replace("\"subject\":\"an earlier goal\"", "\"subject\":null", StringComparison.Ordinal);
                StringAssert.Contains(line, "\"subject\":null");
                await File.WriteAllTextAsync(Path.Combine(root, "store.jsonl"), line + "\n").ConfigureAwait(false);
                var recall = new MemoryRecall(new MemoryStore(root), Options.Create(new RecallOptions { Enabled = true }));
                var failure = await Assert.ThrowsExactlyAsync<NullReferenceException>(() => recall.RecallAsync("goal", CancellationToken.None))
                    .ConfigureAwait(false);
                var reason = failure.GetType().Name;

                // Act
                var floor = Critic.ApplyMemoryFloor(Stopped(), null, reason);
                var verdict = await ReviewDiscreteAsync(null, reason).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(FloorCauseClass.Governance, floor.Causes.Single(c => c.Kind != Critic.FloorCauseKind.RunStopped).Class);
                Assert.AreEqual(CriticVerdict.Fail, verdict);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [TestMethod]
        public async Task RealStore_CorruptMidFileLine_RecallFailureIsGovernance_EscalationAllowed()
        {
            // Arrange
            var root = Path.Combine(Path.GetTempPath(), $"aqueen-ceiling-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var valid = new MemoryEvent(
                    Ulid.New(), Ulid.New(), MemoryEventKind.Decision, "an earlier goal", "post-verify governed outcome",
                    JsonDocument.Parse("{\"result\":\"Success\"}").RootElement, DateTimeOffset.UnixEpoch);
                await File.WriteAllTextAsync(
                    Path.Combine(root, "store.jsonl"),
                    "{not json\n" + JsonSerializer.Serialize(valid, AQueenJson.Options) + "\n").ConfigureAwait(false);
                var recall = new MemoryRecall(new MemoryStore(root), Options.Create(new RecallOptions { Enabled = true }));
                var failure = await Assert.ThrowsExactlyAsync<JsonException>(() => recall.RecallAsync("goal", CancellationToken.None))
                    .ConfigureAwait(false);
                var reason = failure.GetType().Name;

                // Act
                var floor = Critic.ApplyMemoryFloor(Stopped(), null, reason);
                var verdict = await ReviewDiscreteAsync(null, reason).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(FloorCauseClass.Governance, floor.Causes.Single(c => c.Kind != Critic.FloorCauseKind.RunStopped).Class);
                Assert.AreEqual(CriticVerdict.Fail, verdict);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_StoppedRun_MemoryOutage_LLMSaysFail_NotesNameOutageThatCapped()
        {
            // Act
            var (_, notes) = await ReviewDiscreteWithNotesAsync(null, nameof(IOException), "fail").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(
                "Escalation capped at concerns - memory recall armed but unavailable (IOException). "
                + "Judge verdict fail not applied: agent thrashed",
                notes);
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_OutageAndGovernance_LLMSaysFail_CapNotesNameOnlyTheOutage()
        {
            // Act
            var (_, notes) = await ReviewDiscreteWithNotesAsync(
                [Claim(ProvenanceStatus.ContentMismatch), Claim(ProvenanceStatus.SourceUnreadable)], null, "fail").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(
                "Escalation capped at concerns - 1 recalled memory claim(s) whose source run could not be read. "
                + "Judge verdict fail not applied: agent thrashed",
                notes);
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_GovernanceEscalation_NotCapped_NotesAreRaw()
        {
            // Act
            var (verdict, notes) = await ReviewDiscreteWithNotesAsync([Claim(ProvenanceStatus.SourceMissing)], null, "fail")
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Fail, verdict);
            Assert.AreEqual("agent thrashed", notes);
        }

        [TestMethod]
        public async Task ReviewDiscreteAsync_MemoryOutage_LLMSaysConcerns_NothingCapped_NotesAreRaw()
        {
            // Act
            var (verdict, notes) = await ReviewDiscreteWithNotesAsync(null, nameof(IOException), "concerns").ConfigureAwait(false);

            // Assert
            Assert.AreEqual(CriticVerdict.Concerns, verdict);
            Assert.AreEqual("agent thrashed", notes);
        }

        private static async Task<(CriticVerdict Verdict, string Notes)> ReviewDiscreteWithNotesAsync(
            IReadOnlyList<ProvenanceCheckResult> provenance, string memoryUnavailableReason, string llmVerdict)
        {
            var gateway = new FakeModelGateway(_ => CriticTestBuilders.SubmitVerdictResponse(llmVerdict, "agent thrashed"));
            return await new Critic(gateway)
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

        private static Critic.TypedFloor Passing()
            => Critic.ComputeTypedFloor(OutcomeResult.Success, CriticTestBuilders.AllPassCriteria());

        private static Critic.TypedFloor Stopped()
            => Critic.ComputeTypedFloor(OutcomeResult.Stopped, CriticTestBuilders.AllPassCriteria());

        private static ProvenanceCheckResult Claim(ProvenanceStatus status)
            => new(Ulid.New(), Ulid.New(), status, "reason");
    }
}
