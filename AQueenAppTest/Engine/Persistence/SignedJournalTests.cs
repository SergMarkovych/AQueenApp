using System.Text;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.TestBase;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// AB#849: journal.jsonl is a hash-chained MAC log keyed by the ledger key. Every line carries
// its seq, the previous line's mac (genesis first) and a mac over (runId, seq, prevMac, kind,
// key, payload). A read returns verified entries only and fails closed on anything else: a
// forged or edited line, a reorder, a line of another run, a duplicate (kind, key), or an
// unsigned (pre-AB#849) journal. Only a torn final write (unterminated and not JSON) is dropped.
[TestClass]
public class SignedJournalTests
{
    private const string VerifyKind = "verify";
    private const string CriterionKind = "criterion-run dotnet test";

    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-journal-sig-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static ActivityJournalEntry Entry(Ulid runId, int step, string kind, string resultJson)
        => new(runId, step, kind, resultJson, DateTimeOffset.Parse("2026-10-28T10:00:00.1234567+00:00", System.Globalization.CultureInfo.InvariantCulture));

    private static string JournalPath(RunStore store, Ulid runId) => Path.Combine(store.RunDirectory(runId), RunStore.JournalFileName);

    private static async Task<RunStore> SeedAsync(RunStore store, Ulid runId)
    {
        await store.AppendActivityAsync(Entry(runId, 0, "baseline", "{}"), CancellationToken.None);
        await store.AppendActivityAsync(Entry(runId, 1, VerifyKind, "{\"exitCode\":1}"), CancellationToken.None);
        await store.AppendActivityAsync(Entry(runId, 1, CriterionKind, "{\"exitCode\":1,\"anyTestPassed\":false}"), CancellationToken.None);
        return store;
    }

    private static async Task<List<string>> LinesAsync(RunStore store, Ulid runId)
        => [.. (await File.ReadAllTextAsync(JournalPath(store, runId))).Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    private static Task WriteLinesAsync(RunStore store, Ulid runId, IEnumerable<string> lines)
        => File.WriteAllTextAsync(JournalPath(store, runId), string.Join('\n', lines) + "\n");

    private static Task<IReadOnlyList<ActivityJournalEntry>> ReadAsync(RunStore store, Ulid runId)
        => store.ReadJournalAsync(runId, CancellationToken.None);

    [TestMethod]
    public async Task HappyPath_ReadsBackEveryEntryInOrder_WithContiguousSeqs()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);

        // Act
        var entries = await ReadAsync(store, runId);
        var lines = await LinesAsync(store, runId);

        // Assert
        CollectionAssert.AreEqual(
            new[] { (0, "baseline"), (1, VerifyKind), (1, CriterionKind) },
            entries.Select(e => (e.StepNumber, e.Kind)).ToArray());
        Assert.AreEqual("{\"exitCode\":1,\"anyTestPassed\":false}", entries[2].ResultJson);
        CollectionAssert.AreEqual(new long[] { 1, 2, 3 }, lines.Select(l => JsonNode.Parse(l)["seq"].GetValue<long>()).ToArray());
        Assert.AreEqual(JsonNode.Parse(lines[0])["mac"].GetValue<string>(), JsonNode.Parse(lines[1])["prevMac"].GetValue<string>());
    }

    [TestMethod]
    public async Task ForgedAppendedEntry_WithGuessedMac_IsUntrusted()
    {
        // Arrange — run code appends a passing criterion-run chained onto the real tail; it can
        // copy the last mac into prevMac but cannot compute the new line's mac without the key.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        var forged = JsonNode.Parse(lines[^1]).AsObject();
        forged["seq"] = 4;
        forged["stepNumber"] = 2;
        forged["key"] = "2";
        forged["prevMac"] = JsonNode.Parse(lines[^1])["mac"].GetValue<string>();
        forged["resultJson"] = "{\"exitCode\":0,\"anyTestPassed\":true}";
        forged["mac"] = new string('a', 64);
        lines.Add(forged.ToJsonString());
        await WriteLinesAsync(store, runId, lines);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "does not match its mac");
    }

    [TestMethod]
    public async Task ForgedAppendedEntry_Unsigned_IsUntrusted()
    {
        // Arrange — a bare pre-AB#849 shaped line: no seq, no mac. Optional verification would
        // read it; the signed journal does not.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        await new RunStore(_root).AppendActivityAsync(Entry(runId, 2, VerifyKind, "{\"exitCode\":0}"), CancellationToken.None);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "unsigned");
    }

    [TestMethod]
    public async Task EditedPayload_IsUntrusted()
    {
        // Arrange — flip the recorded failing criterion run to a pass in place.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        var edited = JsonNode.Parse(lines[2]).AsObject();
        edited["resultJson"] = "{\"exitCode\":0,\"anyTestPassed\":true}";
        lines[2] = edited.ToJsonString();
        await WriteLinesAsync(store, runId, lines);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "does not match its mac");
    }

    [TestMethod]
    public async Task EditedKind_IsUntrusted()
    {
        // Arrange — the kind is in the mac too: a verify result relabelled as another activity.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        var edited = JsonNode.Parse(lines[1]).AsObject();
        edited["kind"] = "approval";
        lines[1] = edited.ToJsonString();
        await WriteLinesAsync(store, runId, lines);

        // Act / Assert
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
    }

    [TestMethod]
    public async Task ReorderedLines_AreUntrusted()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        (lines[1], lines[2]) = (lines[2], lines[1]);
        await WriteLinesAsync(store, runId, lines);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "seq");
    }

    [TestMethod]
    public async Task RemovedMiddleLine_IsASeqGap_AndUntrusted()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        lines.RemoveAt(1);
        await WriteLinesAsync(store, runId, lines);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "gap");
    }

    [TestMethod]
    public async Task LineCopiedFromAnotherRun_IsUntrusted()
    {
        // Arrange — another run's first line is a valid genesis-chained seq-1 line; copied as
        // this run's first line it still fails: the mac binds the run id.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        var otherRun = Ulid.New();
        await store.AppendActivityAsync(Entry(otherRun, 0, VerifyKind, "{\"exitCode\":0}"), CancellationToken.None);
        var foreign = (await LinesAsync(store, otherRun))[0];
        Directory.CreateDirectory(store.RunDirectory(runId));
        await WriteLinesAsync(store, runId, [foreign]);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "belongs to run");
    }

    [TestMethod]
    public async Task LineCopiedFromAnotherRun_WithRunIdRewritten_FailsItsMac()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        var otherRun = Ulid.New();
        await store.AppendActivityAsync(Entry(otherRun, 0, VerifyKind, "{\"exitCode\":0}"), CancellationToken.None);
        var foreign = JsonNode.Parse((await LinesAsync(store, otherRun))[0]).AsObject();
        foreign["runId"] = runId.Value;
        Directory.CreateDirectory(store.RunDirectory(runId));
        await WriteLinesAsync(store, runId, [foreign.ToJsonString()]);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "does not match its mac");
    }

    [TestMethod]
    public async Task DuplicateKindAndKey_EvenValidlySigned_IsUntrusted()
    {
        // Arrange — a second, validly signed line for a (kind, key) already journaled: last-wins
        // would replay it, so the journal is untrusted instead. Signed here with the test key to
        // stand for a writer bug; run code cannot sign.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        var signer = new HmacJournalSigner(SignedRunStores.LedgerSigner());
        var prevMac = JsonNode.Parse(lines[^1])["mac"].GetValue<string>();
        var duplicate = JsonNode.Parse(lines[1]).AsObject();
        var payload = Encoding.UTF8.GetBytes("1\n2026-10-28T10:00:00.1234567+00:00\n{\"exitCode\":0}");
        duplicate["seq"] = 4;
        duplicate["prevMac"] = prevMac;
        duplicate["resultJson"] = "{\"exitCode\":0}";
        duplicate["mac"] = await signer.SignAsync(runId, 4, prevMac, VerifyKind, "1", payload, CancellationToken.None);
        lines.Add(duplicate.ToJsonString());
        await WriteLinesAsync(store, runId, lines);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "a second time");
    }

    [TestMethod]
    public async Task Append_OfAKindAndKeyAlreadyJournaled_IsRefused()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);

        // Act / Assert
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => store.AppendActivityAsync(Entry(runId, 1, VerifyKind, "{\"exitCode\":0}"), CancellationToken.None));
        Assert.AreEqual(3, (await ReadAsync(store, runId)).Count, "the refused line is not written");
    }

    [TestMethod]
    public async Task SameKindAtTwoKeys_IsTrusted()
    {
        // Arrange — the run-start capture is journaled once per point at step 0.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await store.AppendActivityAsync(Entry(runId, 0, "test-suite-baseline", "{\"point\":0}"), "point-0", CancellationToken.None);
        await store.AppendActivityAsync(Entry(runId, 0, "test-suite-baseline", "{\"point\":1}"), "point-1", CancellationToken.None);

        // Act
        var entries = await ReadAsync(store, runId);

        // Assert
        Assert.AreEqual(2, entries.Count);
    }

    [TestMethod]
    public async Task LegacyUnsignedJournal_IsUntrusted()
    {
        // Arrange — a journal written before AB#849 (no signer): nothing of it is replayed.
        var runId = Ulid.New();
        var legacy = new RunStore(_root);
        await SeedAsync(legacy, runId);
        var store = SignedRunStores.Create(_root);

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "line 1 is unsigned");
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(
            () => store.AppendActivityAsync(Entry(runId, 2, VerifyKind, "{}"), CancellationToken.None),
            "an untrusted journal is never extended");
    }

    [TestMethod]
    public async Task WrongKey_IsUntrusted()
    {
        // Arrange
        var runId = Ulid.New();
        await SeedAsync(SignedRunStores.Create(_root, "another-key"), runId);

        // Act / Assert
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(SignedRunStores.Create(_root), runId));
    }

    [TestMethod]
    public async Task TornLastLine_IsDropped_AndCutOffBeforeTheNextAppend()
    {
        // Arrange — a crash mid-append: the final write stops short of its newline. Decision
        // (AB#849): that segment alone is dropped. It removes an entry, never forges one; the
        // dropped activity re-executes live.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var path = JournalPath(store, runId);
        var lines = await LinesAsync(store, runId);
        await File.AppendAllTextAsync(path, lines[^1][..(lines[^1].Length / 2)]);

        // Act
        var afterCrash = await ReadAsync(store, runId);
        await store.AppendActivityAsync(Entry(runId, 2, VerifyKind, "{\"exitCode\":1}"), CancellationToken.None);
        var afterAppend = await ReadAsync(store, runId);

        // Assert
        Assert.AreEqual(3, afterCrash.Count, "the torn final segment is dropped");
        Assert.AreEqual(4, afterAppend.Count, "the next append chains onto the last verified line");
        Assert.AreEqual(4, (await LinesAsync(store, runId)).Count, "the torn bytes are cut off, not left mid-file");
    }

    [TestMethod]
    public async Task TornWriteBeforeItsNewline_IsKept_AndTheNextAppendStartsANewLine()
    {
        // Arrange — the whole line landed but its newline did not: it is JSON and verifies.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var path = JournalPath(store, runId);
        var text = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, text.TrimEnd('\n'));

        // Act
        var afterCrash = await ReadAsync(store, runId);
        await store.AppendActivityAsync(Entry(runId, 2, VerifyKind, "{}"), CancellationToken.None);

        // Assert
        Assert.AreEqual(3, afterCrash.Count);
        Assert.AreEqual(4, (await ReadAsync(store, runId)).Count);
    }

    [TestMethod]
    public async Task UnparseableTerminatedLastLine_IsUntrusted()
    {
        // Arrange — a crash never leaves a newline after a cut-off line, so this was written.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        await File.AppendAllTextAsync(JournalPath(store, runId), "{\"runId\":\"garb\n");

        // Act / Assert
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
    }

    [TestMethod]
    public async Task UnterminatedForgedLastLine_ThatParses_IsUntrusted_NotDropped()
    {
        // Arrange — dropping is only for a segment that is not JSON. A parseable forgery left
        // without its newline is not a torn write and fails the journal.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        var forged = JsonNode.Parse(lines[^1]).AsObject();
        forged["seq"] = 4;
        forged["key"] = "2";
        forged["prevMac"] = forged["mac"].GetValue<string>();
        forged["mac"] = new string('b', 64);
        await File.AppendAllTextAsync(JournalPath(store, runId), forged.ToJsonString());

        // Act / Assert
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
    }

    [TestMethod]
    public async Task TornLineMidFile_IsUntrusted()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        lines.Insert(2, lines[2][..10]);
        await WriteLinesAsync(store, runId, lines);

        // Act / Assert
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
    }

    [TestMethod]
    public async Task Append_AfterAnotherWriterAppended_ReverifiesAndRefusesToExtend()
    {
        // Arrange — the store caches the head it wrote; a line added behind its back changes the
        // file, so the next append verifies the whole journal again instead of chaining on.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        await new RunStore(_root).AppendActivityAsync(Entry(runId, 2, VerifyKind, "{\"exitCode\":0}"), CancellationToken.None);

        // Act / Assert
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(
            () => store.AppendActivityAsync(Entry(runId, 3, VerifyKind, "{}"), CancellationToken.None));
    }

    [TestMethod]
    public async Task Append_AfterTheTailWasCut_ChainsOntoWhatIsLeft()
    {
        // Arrange — a clean cut of the last line: the cached head no longer matches the file.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await SeedAsync(store, runId);
        var lines = await LinesAsync(store, runId);
        await WriteLinesAsync(store, runId, lines.Take(2));

        // Act
        await store.AppendActivityAsync(Entry(runId, 2, VerifyKind, "{}"), CancellationToken.None);

        // Assert
        var entries = await ReadAsync(store, runId);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, entries.Select(e => e.StepNumber).ToArray());
    }

    // Steps 1..steps: each step journals clock + verify, then its signed ledger entry, which
    // records the journal head at that point.
    private static async Task<RunStore> RunStepsAsync(RunStore store, Ulid runId, int steps)
    {
        await store.AppendActivityAsync(Entry(runId, 0, "baseline", "{}"), CancellationToken.None);
        for (var step = 1; step <= steps; step++)
        {
            await store.AppendActivityAsync(Entry(runId, step, "clock", "1"), CancellationToken.None);
            await store.AppendActivityAsync(Entry(runId, step, VerifyKind, "{\"exitCode\":1}"), CancellationToken.None);
            await store.AppendLedgerEntryAsync(LedgerEntries.For(runId, step), CancellationToken.None);
        }
        return store;
    }

    [TestMethod]
    public async Task LedgerEntries_RecordTheJournalHead()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await RunStepsAsync(store, runId, 2);
        var lines = await LinesAsync(store, runId);

        // Act
        var ledger = await store.ReadLedgerAsync(runId, CancellationToken.None);

        // Assert
        Assert.AreEqual(5L, ledger[^1].JournalSeq);
        Assert.AreEqual(JsonNode.Parse(lines[4])["mac"].GetValue<string>(), ledger[^1].JournalMac);
    }

    [TestMethod]
    public async Task JournalCutBackBelowTheLedgersHead_IsUntrusted()
    {
        // Arrange — AB#849 rollback: a valid prefix (the end of step 1) while the ledger records
        // step 3. The chain alone verifies; the ledger's recorded head does not.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await RunStepsAsync(store, runId, 3);
        var lines = await LinesAsync(store, runId);
        await WriteLinesAsync(store, runId, lines.Take(3));

        // Act / Assert
        var ex = await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
        StringAssert.Contains(ex.Message, "cut back");
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(
            () => store.AppendActivityAsync(Entry(runId, 2, "clock", "1"), CancellationToken.None),
            "a cut-back journal is never extended");
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(
            () => store.AppendLedgerEntryAsync(LedgerEntries.For(runId, 4), CancellationToken.None),
            "nor re-anchored by a new ledger entry");
    }

    [TestMethod]
    public async Task JournalAheadOfTheLedger_IsTrusted()
    {
        // Arrange — the journal runs ahead of the ledger between a step's activities and its entry.
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await RunStepsAsync(store, runId, 2);
        await store.AppendActivityAsync(Entry(runId, 3, "clock", "1"), CancellationToken.None);

        // Act
        var entries = await ReadAsync(store, runId);

        // Assert
        Assert.AreEqual(6, entries.Count);
    }

    [TestMethod]
    public async Task JournalReplacedAtTheLedgersSeq_IsUntrusted()
    {
        // Arrange — same length at the anchor, but a different line there (another run's signed
        // journal of the same shape cannot match the mac either).
        var store = SignedRunStores.Create(_root);
        var runId = Ulid.New();
        await RunStepsAsync(store, runId, 1);
        var other = SignedRunStores.Create(Path.Combine(_root, "other"));
        await other.AppendActivityAsync(Entry(runId, 0, "baseline", "{\"other\":1}"), CancellationToken.None);
        await other.AppendActivityAsync(Entry(runId, 1, "clock", "2"), CancellationToken.None);
        await other.AppendActivityAsync(Entry(runId, 1, VerifyKind, "{\"exitCode\":0}"), CancellationToken.None);
        File.Copy(JournalPath(other, runId), JournalPath(store, runId), overwrite: true);
        Assert.AreEqual(3, (await LinesAsync(store, runId)).Count, "a validly chained journal of the same length");

        // Act / Assert
        await Assert.ThrowsExactlyAsync<JournalVerificationException>(() => ReadAsync(store, runId));
    }

    [TestMethod]
    public void JournalSigner_WithoutALedgerChainSigner_IsRefused()
    {
        // Act / Assert — the journal's anchor is the chained ledger.
        Assert.ThrowsExactly<ArgumentException>(
            () => new RunStore(_root, journalSigner: new HmacJournalSigner(SignedRunStores.LedgerSigner())));
    }

    [TestMethod]
    public async Task NoJournal_ReadsEmpty()
    {
        // Arrange
        var store = SignedRunStores.Create(_root);

        // Act
        var entries = await ReadAsync(store, Ulid.New());

        // Assert
        Assert.AreEqual(0, entries.Count);
    }
}
