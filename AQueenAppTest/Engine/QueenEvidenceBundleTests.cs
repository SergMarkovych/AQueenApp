using System.Text.RegularExpressions;
using AQueen.App.Engine.Deliberation;
using AQueen.Tests.Engine;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.EngineDeliberation
{
    // AB#751: Queen assembles the Evidence Bundle from the run's material artifacts.
    [TestClass]
    public class QueenEvidenceBundleTests
    {
        private static readonly Regex Sha256Pattern = new("^sha256:[a-f0-9]{64}$");

        [TestMethod]
        public void BuildEvidenceBundle_WithDiff_HasMaterialArtifacts_EvidencePresent()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var runId = Ulid.New();
            var diff = CriticTestBuilders.ModifiedDiff("src/Calculator.cs", "x - y", "x + y");

            var (bundle, evidencePresent) = Queen.BuildEvidenceBundle(
                runId, contract, diff, CriticTestBuilders.MinimalLedger(), DateTimeOffset.UtcNow);

            Assert.IsTrue(evidencePresent);
            Assert.AreEqual(1, bundle.Artifacts.Count);
            Assert.AreEqual(ArtifactKind.Diff, bundle.Artifacts[0].Kind);
            Assert.AreEqual("src/Calculator.cs", bundle.Artifacts[0].Name);
            Assert.AreEqual(contract.TaskId.Value, bundle.TaskId);
            Assert.AreEqual(runId.Value, bundle.ProducedBy.RunId);
            StringAssert.Matches(bundle.ContractRef, Sha256Pattern);
            StringAssert.Matches(bundle.Artifacts[0].ContentRef, Sha256Pattern);
            StringAssert.Matches(bundle.LogsRef, Sha256Pattern);
        }

        [TestMethod]
        public void BuildEvidenceBundle_NoDiff_HasReportArtifact_EvidenceAbsent()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var runId = Ulid.New();

            var (bundle, evidencePresent) = Queen.BuildEvidenceBundle(
                runId, contract, CriticTestBuilders.NoDiff(), CriticTestBuilders.MinimalLedger(),
                DateTimeOffset.UtcNow);

            // A run with no file changes still yields a schema-valid (non-empty)
            // bundle, but the sole Report artifact is NOT material evidence.
            Assert.IsFalse(evidencePresent);
            Assert.AreEqual(1, bundle.Artifacts.Count);
            Assert.AreEqual(ArtifactKind.Report, bundle.Artifacts[0].Kind);
        }

        [TestMethod]
        public void BuildEvidenceBundle_ContractRef_IsStableForSameContract()
        {
            var contract = CriticTestBuilders.ContractWithCriteria();
            var runId = Ulid.New();
            var now = DateTimeOffset.UtcNow;

            var a = Queen.BuildEvidenceBundle(runId, contract, CriticTestBuilders.NoDiff(),
                CriticTestBuilders.MinimalLedger(), now).Bundle.ContractRef;
            var b = AcceptanceRefs.ContractRef(contract);

            Assert.AreEqual(b, a);
        }
    }
}
