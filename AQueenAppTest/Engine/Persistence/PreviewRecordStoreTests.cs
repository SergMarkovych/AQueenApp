using System.Text.Json;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Preview;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine.Persistence;

// ADR-0025 AD-2 (AB#915): the preview record is an append-only, HMAC-chained record per preview,
// keyed by the ledger key. A read returns a verified record or a typed failure, never unverified
// data and never an exception for a bad file: an edited line or a reorder is Tampered, another
// preview's or a run's line is ForeignChain, a torn final write is Truncated. An append with a
// head that has moved on is HeadMoved. Ids are host-generated and checked before any file access.
[TestClass]
public class PreviewRecordStoreTests
{
    private const string ProjectDir = @"C:\work\shop";
    private const string Fingerprint = "tree-1";

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-01T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture);

    private readonly List<string> _links = [];

    private string _root;

    [TestInitialize]
    public void Setup()
        => _root = Path.Combine(Path.GetTempPath(), $"aqueen-preview-{Guid.NewGuid():N}");

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var link in _links)
        {
            try { Directory.Delete(link); } catch (IOException) { }
        }

        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private PreviewRecordStore Store(TimeProvider clock = null, string key = SignedRunStores.TestKey)
        => new(
            _root,
            SignedRunStores.LedgerSigner(key),
            Options.Create(new PreviewRecordOptions()),
            clock ?? TimeProvider.System,
            NullLogger<PreviewRecordStore>.Instance);

    private static ModelUsage Usage(string amount = "0.012300") => new(1200, 300, 0, 0, new Money("USD", amount));

    private static ContractDraft Draft(string goal = "Add discount codes")
        => new(goal, [new SuccessCriterion("c1", "an unknown code shows an error", new ExitCodeCheck("dotnet test", 0))]);

    private string RecordPath(Ulid previewId)
        => Path.Combine(_root, PreviewRecordStore.PreviewsDirectoryName, previewId.Value, PreviewRecordStore.RecordFileName);

    private async Task<List<string>> LinesAsync(Ulid previewId)
        => [.. (await File.ReadAllTextAsync(RecordPath(previewId))).Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    private Task WriteLinesAsync(Ulid previewId, IEnumerable<string> lines)
        => File.WriteAllTextAsync(RecordPath(previewId), string.Join('\n', lines) + "\n");

    // Created, drafted, clarify_requested, clarify_answered: four lines.
    private static async Task<PreviewRecordHead> SeedAsync(PreviewRecordStore store)
    {
        var head = await store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None);
        head = (await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Drafted(Draft(), Fingerprint, Usage()), CancellationToken.None)).Head;
        head = (await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.ClarifyRequested(["Show an error for an unknown code?"], Usage("0.004000")), CancellationToken.None)).Head;
        return (await store.AppendAsync(
            head.PreviewId, head.Mac, new PreviewEvent.ClarifyAnswered([new PreviewClarifyAnswer("Show an error for an unknown code?", "Show 'code not recognised'")]), CancellationToken.None)).Head;
    }

    [TestMethod]
    public async Task RoundTrip_EveryEventType_ReadsBackVerifiedInOrder()
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        head = (await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Refused(CompileRefusalCode.NoObservableSignal, "AQueen needs at least one thing it can check"), CancellationToken.None)).Head;
        head = (await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Refused(CompileRefusalCode.AmbiguityUnresolved, "the goal is still unclear", Usage("0.001000")), CancellationToken.None)).Head;
        var approved = await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft("Add discount codes (edited)")), CancellationToken.None);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.IsTrue(approved.Appended);
        Assert.AreEqual(PreviewRecordFailure.None, read.Failure, read.Detail);
        var record = read.Record;
        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4, 5, 6, 7 }, record.Entries.Select(e => e.Seq).ToArray());
        Assert.AreEqual(approved.Head.Mac, record.Head);
        Assert.AreEqual(ProjectDir, record.Created.ProjectDir);
        Assert.AreEqual(Fingerprint, record.Created.BaselineFingerprint);

        var drafted = (PreviewEvent.Drafted)record.Entries[1].Event;
        Assert.AreEqual("Add discount codes", drafted.Draft.Goal);
        Assert.AreEqual(new ExitCodeCheck("dotnet test", 0), drafted.Draft.SuccessCriteria[0].Check);
        Assert.AreEqual(Fingerprint, drafted.BaselineFingerprint);
        Assert.AreEqual(Usage(), drafted.Usage);

        var clarify = (PreviewEvent.ClarifyRequested)record.Entries[2].Event;
        CollectionAssert.AreEqual(new[] { "Show an error for an unknown code?" }, clarify.Questions.ToArray());
        Assert.AreEqual(new Money("USD", "0.004000"), clarify.Usage.Cost);

        var answered = (PreviewEvent.ClarifyAnswered)record.Entries[3].Event;
        Assert.AreEqual(new PreviewClarifyAnswer("Show an error for an unknown code?", "Show 'code not recognised'"), answered.Answers[0]);

        var deterministic = (PreviewEvent.Refused)record.Entries[4].Event;
        Assert.AreEqual(CompileRefusalCode.NoObservableSignal, deterministic.Code);
        Assert.AreEqual("AQueen needs at least one thing it can check", deterministic.Reason);
        Assert.IsNull(deterministic.Usage);
        Assert.AreEqual(new Money("USD", "0.001000"), ((PreviewEvent.Refused)record.Entries[5].Event).Usage.Cost);

        Assert.AreEqual("Add discount codes (edited)", ((PreviewEvent.Approved)record.Entries[6].Event).Draft.Goal);
    }

    [TestMethod]
    public async Task RecordFile_LivesUnderTheRunsRoot_AndNamesTheEventsOnDisk()
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);

        // Act
        var lines = await LinesAsync(head.PreviewId);

        // Assert
        CollectionAssert.AreEqual(
            new[] { "created", "drafted", "clarify_requested", "clarify_answered" },
            lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("body").GetProperty("event").GetString()).ToArray());
        Assert.AreEqual(
            JsonDocument.Parse(lines[0]).RootElement.GetProperty("mac").GetString(),
            JsonDocument.Parse(lines[1]).RootElement.GetProperty("prevMac").GetString());
    }

    [TestMethod]
    [DataRow("Add discount codes", "Add discount CODES", DisplayName = "a value edited in place")]
    [DataRow("\"seq\":2,", "\"seq\": 2,", DisplayName = "the same values in another form")]
    public async Task ByteEditedLine_IsTampered(string original, string edited)
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        Assert.Contains(original, lines[1]);
        lines[1] = lines[1].Replace(original, edited, StringComparison.Ordinal);
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
        Assert.IsNull(read.Record);
    }

    [TestMethod]
    public async Task ReorderedPairOfLines_IsTampered()
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        (lines[1], lines[2]) = (lines[2], lines[1]);
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
        StringAssert.Contains(read.Detail, "reorder");
    }

    [TestMethod]
    public async Task LineCopiedFromAnotherPreview_IsForeignChain()
    {
        // Arrange — the other preview's draft is a validly signed line, under the same key.
        var store = Store();
        var head = await SeedAsync(store);
        var other = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        lines[1] = (await LinesAsync(other.PreviewId))[1];
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.ForeignChain, read.Failure, read.Detail);
        StringAssert.Contains(read.Detail, other.PreviewId.Value);
    }

    [TestMethod]
    public async Task OtherPreviewsLine_WithItsIdRewritten_IsTampered()
    {
        // Arrange — the id edited to this preview's: the line then fails its chain and its mac.
        var store = Store();
        var head = await SeedAsync(store);
        var other = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        lines[1] = (await LinesAsync(other.PreviewId))[1].Replace(other.PreviewId.Value, head.PreviewId.Value, StringComparison.Ordinal);
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "a run ledger line")]
    [DataRow(true, DisplayName = "a ship ledger line")]
    public async Task RunLedgerLinePastedIn_IsForeignChain(bool ship)
    {
        // Arrange — a line the run store signed with the same ledger key.
        var store = Store();
        var head = await SeedAsync(store);
        var runStore = SignedRunStores.Create(Path.Combine(_root, "runs"));
        var runId = Ulid.New();
        await runStore.AppendLedgerEntryAsync(LedgerEntries.For(runId, 1), CancellationToken.None);
        var fileName = "ledger.jsonl";
        if (ship)
        {
            await runStore.AppendShipEventAsync(runId, ShipLedger.Kept, JsonDocument.Parse("{}").RootElement, T0, CancellationToken.None);
            fileName = RunStore.ShipLedgerFileName;
        }

        var runLine = (await File.ReadAllTextAsync(Path.Combine(runStore.RunDirectory(runId), fileName))).Split('\n', StringSplitOptions.RemoveEmptyEntries)[0];
        var lines = await LinesAsync(head.PreviewId);
        lines.Add(runLine);
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.ForeignChain, read.Failure, read.Detail);
    }

    [TestMethod]
    public async Task TruncatedTail_IsTruncated_AndIsNotAppendedTo()
    {
        // Arrange — a crash mid-append: the last line cut short, no terminating newline.
        var store = Store();
        var head = await SeedAsync(store);
        var bytes = await File.ReadAllBytesAsync(RecordPath(head.PreviewId));
        await File.WriteAllBytesAsync(RecordPath(head.PreviewId), bytes[..^20]);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);
        var append = await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Truncated, read.Failure, read.Detail);
        Assert.IsNull(read.Record);
        Assert.AreEqual(PreviewRecordFailure.Truncated, append.Failure, append.Detail);
        Assert.AreEqual(bytes.Length - 20, new FileInfo(RecordPath(head.PreviewId)).Length);
    }

    [TestMethod]
    public async Task NotJsonLine_ThatIsNewlineTerminated_IsTampered_NotTruncated()
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        lines[3] = lines[3][..^20];
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
    }

    [TestMethod]
    public async Task WholeLastLineCut_StillVerifies_ButItsHeadIsNotTheOneTheAppendReturned()
    {
        // Arrange — the chain cannot see a clean cut of whole lines; the head the writer was given
        // (and an expected-head append) can.
        var store = Store();
        var head = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        await WriteLinesAsync(head.PreviewId, lines[..^1]);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);
        var append = await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None);

        // Assert
        Assert.IsTrue(read.Verified, read.Detail);
        Assert.AreNotEqual(head.Mac, read.Record.Head);
        Assert.AreEqual(PreviewRecordFailure.HeadMoved, append.Failure);
    }

    [TestMethod]
    public async Task RecordSignedWithAnotherKey_IsTampered()
    {
        // Arrange
        var head = await SeedAsync(Store(key: "some-other-ledger-key"));

        // Act
        var read = await Store().ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
    }

    [TestMethod]
    public async Task ConcurrentAppends_WithTheSameHead_ExactlyOneWins()
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        const int writers = 8;

        // Act
        var results = await Task.WhenAll(Enumerable.Range(0, writers).Select(i => Task.Run(
            () => store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft($"approval {i}")), CancellationToken.None))));
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(1, results.Count(r => r.Appended));
        Assert.AreEqual(writers - 1, results.Count(r => r.Failure == PreviewRecordFailure.HeadMoved));
        Assert.IsTrue(read.Verified, read.Detail);
        Assert.AreEqual(5, read.Record.Entries.Count);
        Assert.AreEqual(results.Single(r => r.Appended).Head.Mac, read.Record.Head);
    }

    [TestMethod]
    public async Task ConcurrentAppends_FromTwoStoreInstances_ExactlyOneWins_AndTheLoserIsHeadMoved()
    {
        // Arrange — two stores on one runs root share no gate, so only the file itself (the
        // writer's exclusive handle and its length re-check) keeps the record whole.
        var first = Store();
        var second = Store();
        const int rounds = 20;
        var losers = new List<PreviewAppendResult>();

        for (var round = 0; round < rounds; round++)
        {
            var head = await SeedAsync(first);

            // Act
            var results = await Task.WhenAll(
                Task.Run(() => first.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft("first")), CancellationToken.None)),
                Task.Run(() => second.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft("second")), CancellationToken.None)));
            var read = await second.ReadAsync(head.PreviewId, CancellationToken.None);

            // Assert
            Assert.AreEqual(1, results.Count(r => r.Appended), $"round {round}");
            Assert.IsTrue(read.Verified, read.Detail);
            Assert.AreEqual(5, read.Record.Entries.Count);
            Assert.AreEqual(results.Single(r => r.Appended).Head.Mac, read.Record.Head);
            losers.Add(results.Single(r => !r.Appended));
        }

        Assert.IsTrue(losers.All(l => l.Failure == PreviewRecordFailure.HeadMoved), string.Join("; ", losers.Select(l => $"{l.Failure}: {l.Detail}")));
    }

    [TestMethod]
    public async Task AnotherWriterHoldingTheRecord_ReadStillVerifies_AndAnAppendIsHeadMoved()
    {
        // Arrange — a writer in another store instance or process, mid-append, holds the file
        // open for writing (as AppendLockedAsync does). Deterministic version of the race above.
        var store = Store();
        var head = await SeedAsync(store);
        var before = await File.ReadAllBytesAsync(RecordPath(head.PreviewId));
        PreviewReadResult read;
        PreviewAppendResult append;
        var writer = new FileStream(RecordPath(head.PreviewId), FileMode.Open, FileAccess.Write, FileShare.Read);
        await using (writer)
        {
            // Act
            read = await Store().ReadAsync(head.PreviewId, CancellationToken.None);
            append = await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None);
        }

        // Assert
        Assert.IsTrue(read.Verified, read.Detail);
        Assert.AreEqual(PreviewRecordFailure.HeadMoved, append.Failure, append.Detail);
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(RecordPath(head.PreviewId)));
    }

    [TestMethod]
    [DataRow("   ", DisplayName = "spaces")]
    [DataRow("\r", DisplayName = "a carriage return")]
    public async Task BlankUnterminatedTail_IsTampered_AndIsNotAppendedTo(string tail)
    {
        // Arrange — appending onto it would write a line that never verifies again.
        var store = Store();
        var head = await SeedAsync(store);
        await File.AppendAllTextAsync(RecordPath(head.PreviewId), tail);
        var before = await File.ReadAllBytesAsync(RecordPath(head.PreviewId));

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);
        var append = await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
        Assert.AreEqual(PreviewRecordFailure.Tampered, append.Failure, append.Detail);
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(RecordPath(head.PreviewId)));
    }

    [TestMethod]
    [DataRow("", DisplayName = "an empty line")]
    [DataRow("  ", DisplayName = "a line of spaces")]
    [DataRow("\r", DisplayName = "a CRLF line")]
    public async Task BlankLineBetweenTwoLines_IsTampered(string blank)
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        lines.Insert(2, blank);
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
    }

    [TestMethod]
    public async Task CompleteLastLineWithoutItsNewline_Verifies_AndTheNextAppendStartsANewLine()
    {
        // Arrange — the newline itself was the torn part of the last write.
        var store = Store();
        var head = await SeedAsync(store);
        var bytes = await File.ReadAllBytesAsync(RecordPath(head.PreviewId));
        await File.WriteAllBytesAsync(RecordPath(head.PreviewId), bytes[..^1]);

        // Act
        var before = await store.ReadAsync(head.PreviewId, CancellationToken.None);
        var append = await store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None);
        var after = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.IsTrue(before.Verified, before.Detail);
        Assert.IsTrue(append.Appended, append.Detail);
        Assert.IsTrue(after.Verified, after.Detail);
        Assert.AreEqual(5, after.Record.Entries.Count);
        Assert.AreEqual(append.Head.Mac, after.Record.Head);
    }

    [TestMethod]
    [DataRow("\"event\":\"drafted\"", "\"event\":\"drafted2\"", DisplayName = "an unknown event type")]
    [DataRow("\"event\":\"drafted\"", "\"event\":\"drafted\",\"extra\":1", DisplayName = "an extra field")]
    public async Task TerminatedLineWithAnEventTheHostNeverWrites_IsTampered(string from, string to)
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        var lines = await LinesAsync(head.PreviewId);
        Assert.Contains(from, lines[1]);
        lines[1] = lines[1].Replace(from, to, StringComparison.Ordinal);
        await WriteLinesAsync(head.PreviewId, lines);

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
    }

    [TestMethod]
    public async Task RecordLargerThanAnyTheHostWrites_IsTampered()
    {
        // Arrange
        var store = Store();
        var head = await SeedAsync(store);
        var stream = new FileStream(RecordPath(head.PreviewId), FileMode.Open, FileAccess.Write);
        await using (stream)
        {
            stream.SetLength(PreviewRecordStore.MaxRecordBytes + 1);
        }

        // Act
        var read = await store.ReadAsync(head.PreviewId, CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Tampered, read.Failure, read.Detail);
    }

    [TestMethod]
    public async Task AppendWithAStaleHead_IsHeadMoved_AndWritesNothing()
    {
        // Arrange
        var store = Store();
        var created = await store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None);
        await store.AppendAsync(created.PreviewId, created.Mac, new PreviewEvent.Drafted(Draft(), Fingerprint, Usage()), CancellationToken.None);
        var before = await File.ReadAllBytesAsync(RecordPath(created.PreviewId));

        // Act
        var stale = await store.AppendAsync(created.PreviewId, created.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.HeadMoved, stale.Failure);
        Assert.IsNull(stale.Head);
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(RecordPath(created.PreviewId)));
    }

    [TestMethod]
    public async Task InvalidPreviewId_IsRejected_BeforeAnyFileIsTouched()
    {
        // Arrange — each id below names a real record when used as a path segment (Windows paths
        // ignore letter case, and the traversal resolves back into previews/), so reaching the file
        // system would read it.
        var store = Store();
        var head = await SeedAsync(store);
        var ids = new[]
        {
            default,
            Ulid.Empty,
            new Ulid(head.PreviewId.Value.ToLowerInvariant()),
            new Ulid($@"..\{PreviewRecordStore.PreviewsDirectoryName}\{head.PreviewId.Value}"),
            new Ulid("8" + head.PreviewId.Value[1..]),
            new Ulid(head.PreviewId.Value[..25] + "I"),
        };
        var escape = Path.Combine(_root, "escape");

        // Act
        var reads = new List<PreviewReadResult>();
        var appends = new List<PreviewAppendResult>();
        foreach (var id in ids)
        {
            reads.Add(await store.ReadAsync(id, CancellationToken.None));
            appends.Add(await store.AppendAsync(id, head.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None));
        }

        var escaped = await store.AppendAsync(new Ulid(@"..\..\escape"), head.Mac, new PreviewEvent.Approved(Draft()), CancellationToken.None);

        // Assert
        Assert.IsTrue(reads.All(r => r.Failure == PreviewRecordFailure.InvalidId), string.Join("; ", reads.Select(r => r.Failure)));
        Assert.IsTrue(appends.All(a => a.Failure == PreviewRecordFailure.InvalidId), string.Join("; ", appends.Select(a => a.Failure)));
        Assert.AreEqual(PreviewRecordFailure.InvalidId, escaped.Failure);
        Assert.IsFalse(Directory.Exists(escape));
        Assert.HasCount(4, await LinesAsync(head.PreviewId));
    }

    [TestMethod]
    public async Task MissingRecord_IsMissing()
    {
        // Arrange
        var store = Store();

        // Act
        var read = await store.ReadAsync(Ulid.New(), CancellationToken.None);

        // Assert
        Assert.AreEqual(PreviewRecordFailure.Missing, read.Failure);
        Assert.IsNull(read.Record);
    }

    [TestMethod]
    public async Task Expire_DeletesOnlyPreviewsOlderThanTheRetention()
    {
        // Arrange
        var clock = new MutableClock(T0);
        var store = Store(clock);
        var old = await store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None);
        clock.Now = T0 + TimeSpan.FromDays(1);
        var atTheLimit = await store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None);
        clock.Now = T0 + TimeSpan.FromDays(7);
        var fresh = await store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None);
        var notAPreview = Path.Combine(_root, PreviewRecordStore.PreviewsDirectoryName, "not-a-preview");
        Directory.CreateDirectory(notAPreview);

        // Act
        var expired = await store.ExpireAsync(T0 + TimeSpan.FromDays(8), CancellationToken.None);

        // Assert
        CollectionAssert.AreEqual(new[] { old.PreviewId }, expired.ToArray());
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(RecordPath(old.PreviewId))));
        Assert.IsTrue((await store.ReadAsync(atTheLimit.PreviewId, CancellationToken.None)).Verified);
        Assert.IsTrue((await store.ReadAsync(fresh.PreviewId, CancellationToken.None)).Verified);
        Assert.IsTrue(Directory.Exists(notAPreview));
        Assert.AreEqual(PreviewRecordFailure.Missing, (await store.ReadAsync(old.PreviewId, CancellationToken.None)).Failure);
    }

    [TestMethod]
    public async Task Expire_NeverDeletesThroughALinkNamedLikeAnOldPreview()
    {
        // Arrange — a link in previews/ with an expired id's name, pointing at files outside it.
        var clock = new MutableClock(T0);
        var store = Store(clock);
        var real = await store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "keep.txt");
        await File.WriteAllTextAsync(keep, "not a preview");
        var linkId = Ulid.New(T0 - TimeSpan.FromMinutes(1));
        var link = Path.Combine(_root, PreviewRecordStore.PreviewsDirectoryName, linkId.Value);
        CreateDirectoryLinkOrInconclusive(link, outside);

        // Act
        var expired = await store.ExpireAsync(T0 + TimeSpan.FromDays(8), CancellationToken.None);

        // Assert
        CollectionAssert.AreEqual(new[] { real.PreviewId }, expired.ToArray());
        Assert.IsTrue(File.Exists(keep));
        Assert.IsNotNull(new DirectoryInfo(link).LinkTarget);
    }

    // Symbolic links need Developer Mode/admin on Windows; a directory junction does not, so
    // fall back to `mklink /J`. Inconclusive (never a silent pass) when neither can be made.
    private void CreateDirectoryLinkOrInconclusive(string link, string target)
    {
        _links.Add(link);
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive($"symlink could not be created here: {ex.GetType().Name}");
            }

            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = System.Diagnostics.Process.Start(psi);
            process.WaitForExit();
        }

        if (new DirectoryInfo(link).LinkTarget is null)
        {
            Assert.Inconclusive("neither a symlink nor a junction could be created here.");
        }
    }

    [TestMethod]
    public async Task NoLedgerKey_CreateFailsLoud_AndWritesNothing()
    {
        // Arrange — the run store's signed writes throw the same way when the key is unset.
        var store = new PreviewRecordStore(
            _root,
            new HmacLedgerChainSigner(new FixedSecretProvider(HmacLedgerChainSigner.KeyName, string.Empty)),
            Options.Create(new PreviewRecordOptions()),
            TimeProvider.System,
            NullLogger<PreviewRecordStore>.Instance);

        // Act
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None));

        // Assert
        StringAssert.Contains(ex.Message, HmacLedgerChainSigner.KeyName);
        Assert.IsFalse(Directory.Exists(Path.Combine(_root, PreviewRecordStore.PreviewsDirectoryName)));
    }

    [TestMethod]
    public async Task AppendingCreated_IsRefused()
    {
        // Arrange
        var store = Store();
        var head = await store.CreateAsync(ProjectDir, Fingerprint, CancellationToken.None);

        // Act / Assert
        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => store.AppendAsync(head.PreviewId, head.Mac, new PreviewEvent.Created(ProjectDir, Fingerprint), CancellationToken.None));
    }

    [TestMethod]
    [DataRow("EUR", "0.01")]
    [DataRow("USD", "-0.01")]
    [DataRow("USD", "")]
    public void ModelCallingEvent_WithoutAUsdCost_IsRefused(string currency, string amount)
    {
        // Arrange
        var usage = new ModelUsage(1, 1, 0, 0, new Money(currency, amount));

        // Act / Assert
        Assert.ThrowsExactly<ArgumentException>(() => new PreviewEvent.Drafted(Draft(), Fingerprint, usage));
        Assert.ThrowsExactly<ArgumentException>(() => new PreviewEvent.ClarifyRequested(["Which one?"], usage));
        Assert.ThrowsExactly<ArgumentException>(() => new PreviewEvent.Refused(CompileRefusalCode.DraftInvalid, "bad", usage));
    }

    [TestMethod]
    public void RegisteredStore_IsOneSingletonUnderTheRunsRoot()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Runs:Root"] = _root }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddConfigurations(configuration);
        services.AddApplicationServices();
        services.AddAgentEngine(configuration);
        Directory.CreateDirectory(_root);
        using var provider = services.BuildServiceProvider();

        // Act
        var first = provider.GetRequiredService<IPreviewRecordStore>();
        var second = provider.GetRequiredService<IPreviewRecordStore>();

        // Assert
        Assert.IsInstanceOfType<PreviewRecordStore>(first);
        Assert.AreSame(first, second);
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
