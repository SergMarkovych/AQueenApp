using System.Text.Json;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueenAppTest.Engine;

[TestClass]
public class LedgerDiffSnapshotterTests
{
    private readonly Ulid _runId = Ulid.New();
    private readonly LedgerDiffSnapshotter _sut = new();

    [TestMethod]
    public void Compute_EmptyLedger_ReturnsEmpty()
    {
        var snapshot = _sut.Compute(_runId, []);

        Assert.AreEqual(_runId, snapshot.RunId);
        Assert.AreEqual(0, snapshot.Entries.Count);
        Assert.IsFalse(snapshot.Truncated);
    }

    [TestMethod]
    public void Compute_OneEditModified_ProducesOneEntry()
    {
        var ledger = new[]
        {
            EditLedgerEntry(path: "src/Calculator.cs", oldContent: "x - y", newContent: "x + y"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        var e = snapshot.Entries[0];
        Assert.AreEqual("src/Calculator.cs", e.Path);
        Assert.AreEqual(DiffStatus.Modified, e.Status);
        Assert.AreEqual("x + y", e.AfterContent);
        Assert.IsTrue(e.BeforeHash.Length > 0, "BeforeHash should be non-empty for modified");
        Assert.IsTrue(e.AfterHash.Length > 0, "AfterHash should be non-empty for modified");
        Assert.AreNotEqual(e.BeforeHash, e.AfterHash);
    }

    [TestMethod]
    public void Compute_AddedFile_OldContentEmpty()
    {
        var ledger = new[]
        {
            EditLedgerEntry(path: "tests/NewTest.cs", oldContent: "", newContent: "namespace A;"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(DiffStatus.Added, snapshot.Entries[0].Status);
        Assert.AreEqual(string.Empty, snapshot.Entries[0].BeforeHash);
    }

    [TestMethod]
    public void Compute_DeletedFile_NewContentEmpty()
    {
        var ledger = new[]
        {
            EditLedgerEntry(path: "src/Legacy.cs", oldContent: "namespace Old;", newContent: ""),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(DiffStatus.Deleted, snapshot.Entries[0].Status);
        Assert.AreEqual(string.Empty, snapshot.Entries[0].AfterHash);
    }

    [TestMethod]
    public void Compute_MultipleEditsToSamePath_CollapsesLastWriteWins()
    {
        var ledger = new[]
        {
            EditLedgerEntry(path: "src/Calculator.cs", oldContent: "v1", newContent: "v2"),
            EditLedgerEntry(path: "src/Calculator.cs", oldContent: "v2", newContent: "v3"),
            EditLedgerEntry(path: "src/Calculator.cs", oldContent: "v3", newContent: "v4-final"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("v4-final", snapshot.Entries[0].AfterContent);
        // BeforeHash should reflect the FIRST oldContent ("v1"), not the last edit's old ("v3").
        var expectedBeforeHash = HashOf("v1");
        Assert.AreEqual(expectedBeforeHash, snapshot.Entries[0].BeforeHash);
    }

    [TestMethod]
    public void Compute_NonEditActions_AreIgnored()
    {
        var ledger = new[]
        {
            ReadLedgerEntry(path: "src/Calculator.cs"),
            EditLedgerEntry(path: "src/Calculator.cs", oldContent: "old", newContent: "new"),
            ListFilesLedgerEntry(),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("src/Calculator.cs", snapshot.Entries[0].Path);
    }

    [TestMethod]
    public void Compute_FailedEditAction_IsIgnored()
    {
        var ledger = new[]
        {
            EditLedgerEntry(path: "src/X.cs", oldContent: "a", newContent: "b", ok: false),
            EditLedgerEntry(path: "src/Y.cs", oldContent: "a", newContent: "b", ok: true),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("src/Y.cs", snapshot.Entries[0].Path);
    }

    [TestMethod]
    public void Compute_PreservesInsertionOrder()
    {
        var ledger = new[]
        {
            EditLedgerEntry(path: "src/C.cs", oldContent: "1", newContent: "2"),
            EditLedgerEntry(path: "src/A.cs", oldContent: "1", newContent: "2"),
            EditLedgerEntry(path: "src/B.cs", oldContent: "1", newContent: "2"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        CollectionAssert.AreEqual(
            new[] { "src/C.cs", "src/A.cs", "src/B.cs" },
            snapshot.Entries.Select(e => e.Path).ToArray());
    }

    private ExecutionLedgerEntry EditLedgerEntry(string path, string oldContent, string newContent, bool ok = true)
    {
        var input = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            path,
            oldContent,
            newContent,
        })).RootElement;
        return BuildEntry(ActionKind.EditFile, input, ok);
    }

    private ExecutionLedgerEntry ReadLedgerEntry(string path)
    {
        var input = JsonDocument.Parse(JsonSerializer.Serialize(new { path })).RootElement;
        return BuildEntry(ActionKind.ReadFile, input, ok: true);
    }

    private ExecutionLedgerEntry ListFilesLedgerEntry()
    {
        var input = JsonDocument.Parse("{}").RootElement;
        return BuildEntry(ActionKind.ListFiles, input, ok: true);
    }

    private ExecutionLedgerEntry BuildEntry(ActionKind kind, JsonElement input, bool ok)
    {
        var empty = JsonDocument.Parse("{}").RootElement;
        var now = DateTimeOffset.UtcNow;
        return new ExecutionLedgerEntry(
            EntryId: Ulid.New(),
            RunId: _runId,
            TaskId: Ulid.New(),
            ContractId: Ulid.New(),
            StepNumber: 1,
            ActorId: "ide-ant",
            ObservedState: new Observation("v1-ide-observation", empty),
            Interpretation: new Interpretation("(empty)", []),
            ChosenAction: new AgentAction(kind, input),
            RejectedActions: [],
            ExpectedResult: new Expectation("none", empty),
            ActualResult: new ActionResult(ok ? ActionResultStatus.Ok : ActionResultStatus.Error, empty, null, 0),
            VerificationResult: new Verification(VerificationStatus.Partial, "none", []),
            Confidence: 1.0m,
            Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
            StartedAt: now,
            FinishedAt: now);
    }

    private static string HashOf(string content)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }
}
