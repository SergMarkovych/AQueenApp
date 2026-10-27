using AQueen.App.Engine.Persistence;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#832: outcome.json is signed into outcome.json.sig with the ledger key, over the exact
// bytes written and bound to the run id. Anything else — a changed byte, no signature, a
// signed outcome moved into another run's directory, another key — does not verify.
[TestClass]
public class OutcomeSignatureTests
{
    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-outcome-sig-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static Outcome OutcomeFor(Ulid runId) => new(
        RunId: runId,
        ContractId: Ulid.New(),
        TaskId: Ulid.New(),
        Result: OutcomeResult.Success,
        TotalSteps: 1,
        TotalDurationMs: 1,
        TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
        SuccessCriteria: [],
        CriticVerdict: CriticVerdict.Pass,
        CriticNotes: "ok",
        FailureHandling: null);

    private string OutcomePath(RunStore store, Ulid runId) => Path.Combine(store.RunDirectory(runId), "outcome.json");

    private string SignaturePath(RunStore store, Ulid runId) => Path.Combine(store.RunDirectory(runId), "outcome.json.sig");

    [TestMethod]
    public async Task WrittenOutcome_Verifies()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();

        // Act
        await store.WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        var read = await store.TryReadOutcomeAsync(runId, CancellationToken.None);

        // Assert
        Assert.IsTrue(File.Exists(SignaturePath(store, runId)), "outcome.json.sig is written beside outcome.json");
        Assert.IsTrue(await store.VerifyOutcomeAsync(runId, CancellationToken.None));
        Assert.IsNotNull(read);
        Assert.IsTrue(read.Verified);
        Assert.AreEqual(runId, read.Outcome.RunId);
    }

    [TestMethod]
    public async Task RewrittenOutcome_IsResignedAndVerifies()
    {
        // Arrange — the dispatcher rewrites outcome.json to record a failed memory write.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await store.WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        var firstSignature = await File.ReadAllTextAsync(SignaturePath(store, runId));

        // Act
        await store.WriteOutcomeAsync(OutcomeFor(runId) with { MemoryWriteFailure = "IOException" }, CancellationToken.None);

        // Assert
        Assert.AreNotEqual(firstSignature, await File.ReadAllTextAsync(SignaturePath(store, runId)));
        Assert.IsTrue(await store.VerifyOutcomeAsync(runId, CancellationToken.None));
    }

    [TestMethod]
    public async Task TamperedByte_DoesNotVerify_ButTheOutcomeIsStillReadable()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await store.WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        var text = await File.ReadAllTextAsync(OutcomePath(store, runId));
        StringAssert.Contains(text, "\"ok\"");
        await File.WriteAllTextAsync(OutcomePath(store, runId), text.Replace("\"ok\"", "\"oK\"", StringComparison.Ordinal));

        // Act
        var read = await store.TryReadOutcomeAsync(runId, CancellationToken.None);

        // Assert
        Assert.IsFalse(await store.VerifyOutcomeAsync(runId, CancellationToken.None));
        Assert.IsNotNull(read);
        Assert.IsFalse(read.Verified);
    }

    [TestMethod]
    public async Task MissingSignature_DoesNotVerify()
    {
        // Arrange — e.g. a crash between the outcome.json and outcome.json.sig swaps.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await store.WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        File.Delete(SignaturePath(store, runId));

        // Act
        var read = await store.TryReadOutcomeAsync(runId, CancellationToken.None);

        // Assert
        Assert.IsFalse(await store.VerifyOutcomeAsync(runId, CancellationToken.None));
        Assert.IsFalse(read.Verified);
    }

    [TestMethod]
    public async Task SignedOutcomeCopiedIntoAnotherRun_DoesNotVerify()
    {
        // Arrange — both files of a genuinely signed run, copied into another run's directory.
        var store = SignedRunStores.Create(_root);
        var signedRun = Ulid.New();
        var otherRun = Ulid.New();
        await store.WriteOutcomeAsync(OutcomeFor(signedRun), CancellationToken.None);
        await store.WriteOutcomeAsync(OutcomeFor(otherRun), CancellationToken.None);
        File.Copy(OutcomePath(store, signedRun), OutcomePath(store, otherRun), overwrite: true);
        File.Copy(SignaturePath(store, signedRun), SignaturePath(store, otherRun), overwrite: true);

        // Act
        var verified = await store.VerifyOutcomeAsync(otherRun, CancellationToken.None);

        // Assert
        Assert.IsFalse(verified);
    }

    [TestMethod]
    public async Task SignatureFromAnotherRun_DoesNotVerify()
    {
        // Arrange — only the .sig is swapped in; the run's own outcome.json stays.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        var donor = Ulid.New();
        await store.WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        await store.WriteOutcomeAsync(OutcomeFor(donor), CancellationToken.None);
        File.Copy(SignaturePath(store, donor), SignaturePath(store, runId), overwrite: true);

        // Act
        var verified = await store.VerifyOutcomeAsync(runId, CancellationToken.None);

        // Assert
        Assert.IsFalse(verified);
    }

    [TestMethod]
    public async Task OutcomeSignedWithAnotherKey_DoesNotVerify()
    {
        // Arrange
        var runId = Ulid.New();
        await SignedRunStores.Create(_root, key: "some-other-key").WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);

        // Act
        var verified = await SignedRunStores.Create(_root).VerifyOutcomeAsync(runId, CancellationToken.None);

        // Assert
        Assert.IsFalse(verified);
    }

    [TestMethod]
    public async Task LegacyUnsignedOutcome_IsReadable_ButNotVerified()
    {
        // Arrange — written before AB#832: no signature.
        var runId = Ulid.New();
        await new RunStore(_root).WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        var store = SignedRunStores.Create(_root);

        // Act
        var read = await store.TryReadOutcomeAsync(runId, CancellationToken.None);

        // Assert
        Assert.IsFalse(File.Exists(SignaturePath(store, runId)));
        Assert.AreEqual(runId, read.Outcome.RunId);
        Assert.IsFalse(read.Verified);
    }

    [TestMethod]
    public async Task MissingKey_FailsLoud_AndWritesNoUnsignedOutcome()
    {
        // Arrange — the ledger signer's rule: never written unsigned when the key is absent.
        var store = SignedRunStores.Create(_root, key: string.Empty);
        var runId = Ulid.New();

        // Act
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => store.WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None));

        // Assert
        Assert.IsFalse(store.HasOutcome(runId));
    }

    [TestMethod]
    public async Task MissingKey_ReadsTheOutcome_AsNotVerified()
    {
        // Arrange — a signed run read back by a host without the key.
        var runId = Ulid.New();
        await SignedRunStores.Create(_root).WriteOutcomeAsync(OutcomeFor(runId), CancellationToken.None);
        var keyless = SignedRunStores.Create(_root, key: string.Empty);

        // Act
        var read = await keyless.TryReadOutcomeAsync(runId, CancellationToken.None);

        // Assert
        Assert.AreEqual(runId, read.Outcome.RunId);
        Assert.IsFalse(read.Verified);
        Assert.IsFalse(await keyless.VerifyOutcomeAsync(runId, CancellationToken.None));
    }
}
