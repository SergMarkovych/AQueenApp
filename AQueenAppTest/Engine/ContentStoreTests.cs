using System.Text;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Engine;
using AQueen.Types.Acceptance;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.EnginePersistence
{
    // AB#753: the content-addressed blob store. Put returns a sha256 ref; Get is
    // integrity-verified and fails closed on a corrupted blob; every Evidence Bundle
    // content_ref resolves to its exact bytes after the run persists its payloads.
    [TestClass]
    public class ContentStoreTests
    {
        private string _runsRoot;
        private FileContentStore _store;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-cas-{Guid.NewGuid():N}");
            _store = new FileContentStore(_runsRoot);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task Put_ThenGet_RoundTripsExactBytes_AndRefMatchesContentAddress()
        {
            var runId = Ulid.New();
            var content = Encoding.UTF8.GetBytes("int Add(int x, int y) => x + y;");

            var contentRef = await _store.PutAsync(runId, content, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(AcceptanceRefs.ContentRef(content), contentRef,
                "The returned ref must be the sha256 content-address of the bytes.");

            var readBack = await _store.GetAsync(runId, contentRef, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(content, readBack, "Get must return the exact bytes that were Put.");
        }

        [TestMethod]
        public async Task Get_OnCorruptedBlob_FailsClosed()
        {
            var runId = Ulid.New();
            var content = Encoding.UTF8.GetBytes("original payload");
            var contentRef = await _store.PutAsync(runId, content, CancellationToken.None).ConfigureAwait(false);

            // Corrupt the blob on disk: same address (filename), different bytes.
            var hex = contentRef["sha256:".Length..];
            var blobPath = Path.Combine(_runsRoot, runId.Value, "blobs", hex);
            await File.WriteAllBytesAsync(blobPath, Encoding.UTF8.GetBytes("tampered payload"))
                .ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<ContentIntegrityException>(
                () => _store.GetAsync(runId, contentRef, CancellationToken.None)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task Get_OnMissingBlob_FailsClosed()
        {
            var runId = Ulid.New();
            var absentRef = AcceptanceRefs.ContentRef(Encoding.UTF8.GetBytes("never stored"));

            await Assert.ThrowsExactlyAsync<ContentIntegrityException>(
                () => _store.GetAsync(runId, absentRef, CancellationToken.None)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task EveryEvidenceBundleArtifactContentRef_Resolves_AfterPersist()
        {
            var runId = Ulid.New();
            var contract = CriticTestBuilders.ContractWithCriteria();
            var diff = CriticTestBuilders.ModifiedDiff("src/Calculator.cs", "x - y", "x + y");
            var ledger = CriticTestBuilders.MinimalLedger();

            var (bundle, _) = Queen.BuildEvidenceBundle(runId, contract, diff, ledger, DateTimeOffset.UtcNow);
            await Queen.PersistEvidencePayloadsAsync(_store, runId, diff, ledger, CancellationToken.None)
                .ConfigureAwait(false);

            foreach (var artifact in bundle.Artifacts)
            {
                var bytes = await _store.GetAsync(runId, artifact.ContentRef, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.IsTrue(bytes.Length > 0, $"Artifact '{artifact.Name}' content_ref must resolve to bytes.");
            }

            Assert.IsNotNull(bundle.LogsRef);
            var logs = await _store.GetAsync(runId, bundle.LogsRef, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(logs.Length > 0, "The logsRef must resolve to the serialized ledger bytes.");
        }

        [TestMethod]
        public async Task NoDiffRun_ReportArtifactContentRef_Resolves()
        {
            var runId = Ulid.New();
            var contract = CriticTestBuilders.ContractWithCriteria();
            var diff = CriticTestBuilders.NoDiff();
            var ledger = CriticTestBuilders.MinimalLedger();

            var (bundle, evidencePresent) = Queen.BuildEvidenceBundle(runId, contract, diff, ledger, DateTimeOffset.UtcNow);
            await Queen.PersistEvidencePayloadsAsync(_store, runId, diff, ledger, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsFalse(evidencePresent, "A no-diff run's Report artifact is not material evidence.");
            var bytes = await _store.GetAsync(runId, bundle.Artifacts[0].ContentRef, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.AreEqual(runId.Value, Encoding.UTF8.GetString(bytes),
                "The no-file-changes Report payload is the runId.");
        }
    }
}
