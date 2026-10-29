using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Engine;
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

    [TestMethod]
    public void Compute_ReadThenReplace_ProducesOneEntryWithExactContent()
    {
        const string original = "int x = 1;\nint y = 2;\n";
        const string expected = "int x = 99;\nint y = 2;\n";
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", original),
            ReplaceEntry("src/a.cs", "int x = 1;", "int x = 99;", expected),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        var e = snapshot.Entries[0];
        Assert.AreEqual("src/a.cs", e.Path);
        Assert.AreEqual(DiffStatus.Modified, e.Status);
        Assert.AreEqual(original, e.BeforeContent);
        Assert.AreEqual(expected, e.AfterContent);
        Assert.AreEqual(HashOf(original), e.BeforeHash);
        Assert.AreEqual(HashOf(expected), e.AfterHash);
    }

    [TestMethod]
    public void Compute_ReadThenTwoReplaces_CollapsesToFinalContent()
    {
        const string original = "a = 1;\nb = 2;\n";
        const string afterFirst = "a = 10;\nb = 2;\n";
        const string afterSecond = "a = 10;\nb = 20;\n";
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", original),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", afterFirst),
            ReplaceEntry("src/a.cs", "b = 2;", "b = 20;", afterSecond),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual(original, snapshot.Entries[0].BeforeContent);
        Assert.AreEqual(afterSecond, snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_ReplaceThenRevert_ProducesNoEntryButKeepsOtherChanges()
    {
        const string original = "var taxed = AddTax(net);\n";
        const string hacked = "var taxed = AddTax(net) + 0.01m;\n";
        const string otherOriginal = "x = 1;\n";
        const string otherFixed = "x = 2;\n";
        var ledger = new[]
        {
            FullReadEntry("src/OrderTotal.cs", original),
            ReplaceEntry("src/OrderTotal.cs", "AddTax(net);", "AddTax(net) + 0.01m;", hacked),
            FullReadEntry("src/Rounding.cs", otherOriginal),
            ReplaceEntry("src/Rounding.cs", "x = 1;", "x = 2;", otherFixed),
            ReplaceEntry("src/OrderTotal.cs", "AddTax(net) + 0.01m;", "AddTax(net);", original),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("src/Rounding.cs", snapshot.Entries[0].Path);
        Assert.AreEqual(otherFixed, snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_EditThenRevert_ProducesNoEntry()
    {
        var ledger = new[]
        {
            EditLedgerEntry(path: "src/Calculator.cs", oldContent: "v1", newContent: "v2"),
            EditLedgerEntry(path: "src/Calculator.cs", oldContent: "v2", newContent: "v1"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_ReplaceWithoutPriorRead_IsSkipped()
    {
        var ledger = new[]
        {
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_PartialReadWithRangeInput_IsNotABase()
    {
        const string content = "a = 1;\n";
        var input = JsonSerializer.SerializeToElement(new { path = "src/a.cs", limit = 1 });
        var ledger = new[]
        {
            BuildEntry(ActionKind.ReadFile, input, ok: true, ReadOutput("src/a.cs", content, content.Length, truncated: null)),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    [DataRow(true, 7)]
    [DataRow(false, 99)]
    public void Compute_TruncatedOrLengthMismatchedRead_IsNotABase(bool truncated, int bytesRead)
    {
        const string content = "a = 1;\n";
        var input = JsonSerializer.SerializeToElement(new { path = "src/a.cs" });
        var ledger = new[]
        {
            BuildEntry(ActionKind.ReadFile, input, ok: true, ReadOutput("src/a.cs", content, bytesRead, truncated)),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_PartialReadAfterValidBase_InvalidatesIt()
    {
        const string content = "a = 1;\n";
        var rangedInput = JsonSerializer.SerializeToElement(new { path = "src/a.cs", offset = 0 });
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", content),
            BuildEntry(ActionKind.ReadFile, rangedInput, ok: true, ReadOutput("src/a.cs", content, content.Length, truncated: null)),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_CrlfFile_ReplayReappliesCrlf()
    {
        const string original = "line1\r\nline2\r\nline3\r\n";
        const string expected = "line1\r\nchanged\r\nline3\r\n";
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", original),
            ReplaceEntry("src/a.cs", "line1\nline2", "line1\nchanged", expected),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual(original, snapshot.Entries[0].BeforeContent);
        Assert.AreEqual(expected, snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_EditThenReplace_CollapsesToOriginalAndFinal()
    {
        var ledger = new[]
        {
            EditLedgerEntry("src/a.cs", "v1\n", "v2\n", ok: true, writtenContent: "v2\n"),
            ReplaceEntry("src/a.cs", "v2", "v3", "v3\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("v1\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("v3\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_ReplaceThenEdit_CollapsesToReadBaseAndEditContent()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "v1\n"),
            ReplaceEntry("src/a.cs", "v1", "v2", "v2\n"),
            EditLedgerEntry("src/a.cs", "v2\n", "v3\n", ok: true, writtenContent: "v3\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("v1\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("v3\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_FailedReplace_IsNotIncluded()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10;\n", ok: false),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_ReplaceWithLegacyEmptyOutput_IsSkippedWithoutThrowing()
    {
        var replaceInput = JsonSerializer.SerializeToElement(new { path = "src/a.cs", oldString = "a = 1;", newString = "a = 10;" });
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            BuildEntry(ActionKind.ReplaceInFile, replaceInput, ok: true),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_ReplayDisagreesWithSha256_SkipsUntilNextFullRead()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            // Disk had changed outside the ledger, so the handler's byte count disagrees with the replay.
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10; // external\n"),
            // Would replay cleanly on the stale base, but that base was invalidated above.
            ReplaceEntry("src/a.cs", "a = 10;", "a = 11;", "a = 11;\n"),
            FullReadEntry("src/a.cs", "a = 10; // external\n"),
            ReplaceEntry("src/a.cs", "a = 10;", "a = 12;", "a = 12; // external\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("a = 10; // external\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("a = 12; // external\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_SameLengthChangeOutsideLedger_SkipsUntilNextFullRead()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\nabc\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 2;", "a = 2;\nxyz\n"),
            FullReadEntry("src/a.cs", "a = 2;\nxyz\n"),
            ReplaceEntry("src/a.cs", "a = 2;", "a = 3;", "a = 3;\nxyz\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("a = 2;\nxyz\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("a = 3;\nxyz\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public async Task Compute_RealReplaceAfterSameLengthChangeOutsideLedger_ReportsNoAfterContentThatDiffersFromDisk()
    {
        var root = Path.Combine(Path.GetTempPath(), $"aqueen-snapshot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        try
        {
            var file = Path.Combine(root, "src", "a.cs");
            await File.WriteAllTextAsync(file, "a = 1;\nabc\n");
            var read = FullReadEntry("src/a.cs", await File.ReadAllTextAsync(file));
            await File.WriteAllTextAsync(file, "a = 1;\nxyz\n");
            var replaceInput = JsonSerializer.SerializeToElement(new { path = "src/a.cs", oldString = "a = 1;", newString = "a = 2;" });
            var result = await new ReplaceInFileHandler().ExecuteAsync(replaceInput, ContractFactory.IdeContract(root), CancellationToken.None);
            Assert.IsTrue(result.Ok, result.Error);
            var disk = await File.ReadAllTextAsync(file);

            var snapshot = _sut.Compute(_runId, [read, BuildEntry(ActionKind.ReplaceInFile, replaceInput, ok: true, result.Output)]);

            Assert.IsFalse(
                snapshot.Entries.Any(e => !string.Equals(e.AfterContent, disk, StringComparison.Ordinal)),
                "an entry reports AfterContent that is not what is on disk");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Compute_LegacyReplaceOutputWithoutSha256_FallsBackToBytesWritten()
    {
        var replaceInput = JsonSerializer.SerializeToElement(new { path = "src/a.cs", oldString = "a = 1;", newString = "a = 2;" });
        var legacyOutput = JsonSerializer.SerializeToElement(new { path = "src/a.cs", occurrencesReplaced = 1, bytesWritten = 7 });
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            BuildEntry(ActionKind.ReplaceInFile, replaceInput, ok: true, legacyOutput),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("a = 2;\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_SameLengthFormattingChangeBeforeEdit_IsNotABaseForReplay()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\rb\r"),
            EditLedgerEntry("src/a.cs", "a = 1;\nb\n", "a = 2;\nb\n", ok: true, writtenContent: "a = 2;\nb\n"),
            ReplaceEntry("src/a.cs", "a = 2;", "a = 3;", "a = 3;\nb\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_ReplayMatchCountNotOne_SkipsAndInvalidatesBase()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "x\nx\n"),
            ReplaceEntry("src/a.cs", "x", "y", "y\nx\n"),
            ReplaceEntry("src/a.cs", "x\nx", "z\nz", "z\nz\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    [DataRow("./src/a.cs")]
    [DataRow("src\\a.cs")]
    [DataRow("src//a.cs")]
    [DataRow("src/./a.cs")]
    public void Compute_ReadAndReplacePathSpelledDifferently_ResolveToOnePath(string readPath)
    {
        var ledger = new[]
        {
            FullReadEntry(readPath, "a = 1;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("src/a.cs", snapshot.Entries[0].Path);
        Assert.AreEqual("a = 1;\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("a = 10;\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_ReplaceThroughAlias_AdvancesSharedBase()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\nb = 2;\n"),
            ReplaceEntry("src//a.cs", "b = 2;", "b = 3;", "a = 1;\nb = 3;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 4;", "a = 4;\nb = 3;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("src//a.cs", snapshot.Entries[0].Path, "DiffEntry.Path keeps the first written spelling.");
        Assert.AreEqual("a = 1;\nb = 2;\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("a = 4;\nb = 3;\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_PathCaseVariant_FoldsOnlyOnWindows()
    {
        var ledger = new[]
        {
            FullReadEntry("SRC/A.cs", "a = 1;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 10;", "a = 10;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(OperatingSystem.IsWindows() ? 1 : 0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_SkippedReplaceAfterRecordedEntry_DropsStaleEntry()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 2;", "a = 2;\n"),
            RangedReadEntry("src/a.cs", "a = 2;\n"),
            ReplaceEntry("src/a.cs", "a = 2;", "a = 3;", "a = 3;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    [TestMethod]
    public void Compute_StaleEntryThenFullReadAndReplace_RestoresEntryWithFinalContent()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 2;", "a = 2;\n"),
            RangedReadEntry("src/a.cs", "a = 2;\n"),
            ReplaceEntry("src/a.cs", "a = 2;", "a = 3;", "a = 3;\n"),
            FullReadEntry("src/a.cs", "a = 3;\n"),
            ReplaceEntry("src/a.cs", "a = 3;", "a = 4;", "a = 4;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("a = 1;\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("a = 4;\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_StaleEntryThenEdit_RestoresEntryWithEditContent()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 2;", "a = 2;\n"),
            RangedReadEntry("src/a.cs", "a = 2;\n"),
            ReplaceEntry("src/a.cs", "a = 2;", "a = 3;", "a = 3;\n"),
            EditLedgerEntry("src/a.cs", "a = 3;\n", "a = 5;\n", ok: true, writtenContent: "a = 5;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual("a = 1;\n", snapshot.Entries[0].BeforeContent);
        Assert.AreEqual("a = 5;\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_SkippedReplaceThroughAlias_MarksCanonicalEntryStale()
    {
        var ledger = new[]
        {
            FullReadEntry("src/a.cs", "a = 1;\n"),
            ReplaceEntry("src/a.cs", "a = 1;", "a = 2;", "a = 2;\n"),
            RangedReadEntry("src/a.cs", "a = 2;\n"),
            ReplaceEntry("src\\a.cs", "a = 2;", "a = 3;", "a = 3;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    // AB#867: a created file is an Added entry with no before-image.
    [TestMethod]
    public void Compute_CreateFile_IsAdded()
    {
        var ledger = new[] { CreateEntry("src/Invoice.cs", "class Invoice { }\n") };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        var e = snapshot.Entries[0];
        Assert.AreEqual("src/Invoice.cs", e.Path);
        Assert.AreEqual(DiffStatus.Added, e.Status);
        Assert.AreEqual(string.Empty, e.BeforeContent);
        Assert.AreEqual(string.Empty, e.BeforeHash);
        Assert.AreEqual("class Invoice { }\n", e.AfterContent);
        Assert.AreEqual(HashOf("class Invoice { }\n"), e.AfterHash);
    }

    // The created content is a known base, so a later replace replays on it and the
    // file stays Added with its final content.
    [TestMethod]
    public void Compute_CreateThenReplace_IsAddedWithTheFinalContent()
    {
        var ledger = new[]
        {
            CreateEntry("src/Invoice.cs", "int total = 1;\n"),
            ReplaceEntry("src/Invoice.cs", "int total = 1;", "int total = 2;", "int total = 2;\n"),
        };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(1, snapshot.Entries.Count);
        Assert.AreEqual(DiffStatus.Added, snapshot.Entries[0].Status);
        Assert.AreEqual("int total = 2;\n", snapshot.Entries[0].AfterContent);
    }

    [TestMethod]
    public void Compute_FailedCreateFile_IsIgnored()
    {
        var ledger = new[] { CreateEntry("src/Invoice.cs", "class Invoice { }", ok: false) };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    // A reported hash that disagrees with the input content means the snapshotter
    // cannot say what is on disk, so the entry is dropped rather than fabricated.
    [TestMethod]
    public void Compute_CreateFileWhoseReportedHashDisagrees_IsDropped()
    {
        var ledger = new[] { CreateEntry("src/Invoice.cs", "class Invoice { }", writtenContent: "something else") };

        var snapshot = _sut.Compute(_runId, ledger);

        Assert.AreEqual(0, snapshot.Entries.Count);
    }

    private ExecutionLedgerEntry CreateEntry(string path, string content, bool ok = true, string writtenContent = null)
    {
        var written = writtenContent ?? content;
        var input = JsonSerializer.SerializeToElement(new { path, content });
        var output = JsonSerializer.SerializeToElement(new
        {
            path,
            bytesWritten = Encoding.UTF8.GetByteCount(written),
            sha256 = HashOf(written),
            created = true,
        });
        return BuildEntry(ActionKind.CreateFile, input, ok, output);
    }

    private ExecutionLedgerEntry RangedReadEntry(string path, string content)
    {
        var input = JsonSerializer.SerializeToElement(new { path, limit = 200 });
        return BuildEntry(ActionKind.ReadFile, input, ok: true, ReadOutput(path, content, content.Length, truncated: null));
    }

    private ExecutionLedgerEntry FullReadEntry(string path, string content)
    {
        var input = JsonSerializer.SerializeToElement(new { path });
        return BuildEntry(ActionKind.ReadFile, input, ok: true, ReadOutput(path, content, content.Length, truncated: null));
    }

    private static JsonElement ReadOutput(string path, string content, int bytesRead, bool? truncated)
    {
        var output = new JsonObject
        {
            ["path"] = path,
            ["bytesRead"] = bytesRead,
            ["content"] = content,
        };
        if (truncated is { } t)
        {
            output["truncated"] = t;
        }
        return JsonSerializer.SerializeToElement(output);
    }

    // bytesWritten and sha256 mirror what the handler reports for the content it
    // actually wrote; sha256 is the signal the snapshotter uses to detect a replay
    // that diverged.
    private ExecutionLedgerEntry ReplaceEntry(string path, string oldString, string newString, string writtenContent, bool ok = true)
    {
        var input = JsonSerializer.SerializeToElement(new { path, oldString, newString });
        var output = JsonSerializer.SerializeToElement(new
        {
            path,
            occurrencesReplaced = 1,
            bytesWritten = Encoding.UTF8.GetByteCount(writtenContent),
            sha256 = HashOf(writtenContent),
        });
        return BuildEntry(ActionKind.ReplaceInFile, input, ok, output);
    }

    private ExecutionLedgerEntry EditLedgerEntry(string path, string oldContent, string newContent, bool ok, string writtenContent)
    {
        var input = JsonSerializer.SerializeToElement(new { path, oldContent, newContent });
        var output = JsonSerializer.SerializeToElement(new
        {
            path,
            bytesWritten = Encoding.UTF8.GetByteCount(writtenContent),
            sha256 = HashOf(writtenContent),
            patchApplied = true,
        });
        return BuildEntry(ActionKind.EditFile, input, ok, output);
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

    private ExecutionLedgerEntry BuildEntry(ActionKind kind, JsonElement input, bool ok, JsonElement? output = null)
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
            ActualResult: new ActionResult(ok ? ActionResultStatus.Ok : ActionResultStatus.Error, output ?? empty, null, 0),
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
