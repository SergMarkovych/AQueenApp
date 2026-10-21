using AQueen.App.Data;
using AQueen.App.Data.Runs;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // ADR-0021 D2: inbox receipts and the Goal receipt written with its run, over a real
    // SQLite file. Every writer below is its own store / index instance with no shared
    // in-process state, so whatever refuses a duplicate is the database.
    [TestClass]
    public class EfInboxReceiptStoreSqliteTests
    {
        private const int Racers = 8;

        private readonly MutableClock _clock = new(DateTimeOffset.Parse("2026-10-20T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        private string _dbPath;
        private DbContextOptions<AQueenContext> _options;

        [TestInitialize]
        public void Setup()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"aqueen-receipts-{Guid.NewGuid():N}.db");
            _options = new DbContextOptionsBuilder<AQueenContext>().UseSqlite($"Data Source={_dbPath}").Options;
            using var context = new AQueenContext(_options);
            context.Database.Migrate();
        }

        [TestCleanup]
        public void Cleanup()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(_dbPath);
            }
            catch (IOException)
            {
                // Best-effort cleanup of the temp db file.
            }
        }

        [TestMethod]
        public void TryRecord_SameMessageFromASecondStore_IsRefused_AndKeepsTheFirstReceipt()
        {
            // Arrange
            var messageId = Guid.NewGuid();
            Assert.IsTrue(NewStore().TryRecord(messageId, InboxReceiptKind.Answer, "run-a"));

            // Act
            var second = NewStore().TryRecord(messageId, InboxReceiptKind.Control, "run-b");

            // Assert
            Assert.IsFalse(second);
            var receipt = NewStore().Get(messageId);
            Assert.AreEqual(InboxReceiptKind.Answer, receipt.Kind);
            Assert.AreEqual("run-a", receipt.RunId);
            Assert.AreEqual(_clock.Now, receipt.ProcessedAt);
        }

        [TestMethod]
        public async Task TryRecord_ConcurrentDuplicates_ExactlyOneRecords()
        {
            // Arrange
            var messageId = Guid.NewGuid();
            using var start = new Barrier(Racers);

            // Act
            var results = await Task.WhenAll(Enumerable.Range(0, Racers).Select(_ => Task.Run(() =>
            {
                var store = NewStore();
                start.SignalAndWait();
                return store.TryRecord(messageId, InboxReceiptKind.Answer, null);
            }))).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, results.Count(recorded => recorded));
            Assert.AreEqual(1, CountReceipts());
        }

        [TestMethod]
        public void Register_WithAMessageIdThatAlreadyStartedARun_ThrowsAndCreatesNoRun()
        {
            // Arrange
            var messageId = Guid.NewGuid();
            var first = NewIndex().Register("ship it", "wd", inboxMessageId: messageId);

            // Act
            var thrown = Assert.ThrowsExactly<DuplicateInboundMessageException>(
                () => NewIndex().Register("ship it", "wd", inboxMessageId: messageId));

            // Assert
            Assert.AreEqual(messageId, thrown.MessageId);
            Assert.AreEqual(1, NewIndex().GetAll().Count, "the duplicate must not insert a run");
            var receipt = NewStore().Get(messageId);
            Assert.AreEqual(InboxReceiptKind.Goal, receipt.Kind);
            Assert.AreEqual(first.RunId, receipt.RunId);
        }

        [TestMethod]
        public void Register_WhenAnotherKindAlreadyHoldsTheMessageId_CreatesNoRun()
        {
            // Arrange — the receipt exists but no run does: the run insert must roll back with the receipt insert.
            var messageId = Guid.NewGuid();
            NewStore().TryRecord(messageId, InboxReceiptKind.Answer, null);

            // Act
            Assert.ThrowsExactly<DuplicateInboundMessageException>(
                () => NewIndex().Register("ship it", "wd", inboxMessageId: messageId));

            // Assert
            Assert.AreEqual(0, NewIndex().GetAll().Count);
        }

        [TestMethod]
        public async Task Register_ConcurrentDuplicateGoal_CreatesExactlyOneRun()
        {
            // Arrange
            var messageId = Guid.NewGuid();
            using var start = new Barrier(Racers);

            // Act
            var outcomes = await Task.WhenAll(Enumerable.Range(0, Racers).Select(_ => Task.Run(() =>
            {
                var index = NewIndex();
                start.SignalAndWait();
                try
                {
                    return index.Register("ship it", "wd", inboxMessageId: messageId).RunId;
                }
                catch (DuplicateInboundMessageException)
                {
                    return null;
                }
            }))).ConfigureAwait(false);

            // Assert
            var started = outcomes.Where(runId => runId is not null).ToList();
            Assert.AreEqual(1, started.Count, "exactly one delivery may start the run");
            var runs = NewIndex().GetAll();
            Assert.AreEqual(1, runs.Count);
            Assert.AreEqual(started[0], runs[0].RunId);
            Assert.AreEqual(started[0], NewStore().Get(messageId).RunId);
        }

        [TestMethod]
        public void Register_WithoutAMessageId_WritesNoReceipt()
        {
            // Act
            NewIndex().Register("ship it", "wd");

            // Assert
            Assert.AreEqual(0, CountReceipts());
        }

        [TestMethod]
        public void SetRunId_FillsInTheRunOfAReceiptWrittenBeforeItsMessageResolved()
        {
            // Arrange
            var messageId = Guid.NewGuid();
            NewStore().TryRecord(messageId, InboxReceiptKind.Answer, null);

            // Act
            NewStore().SetRunId(messageId, "run-a");

            // Assert
            Assert.AreEqual("run-a", NewStore().Get(messageId).RunId);
        }

        [TestMethod]
        public void Prune_DeletesOnlyTheReceiptsPastTheRetention()
        {
            // Arrange
            var now = _clock.Now;
            var old = Guid.NewGuid();
            var recent = Guid.NewGuid();
            _clock.Now = now - TimeSpan.FromDays(8);
            NewStore().TryRecord(old, InboxReceiptKind.Control, null);
            _clock.Now = now - TimeSpan.FromDays(6);
            NewStore().TryRecord(recent, InboxReceiptKind.Control, null);
            _clock.Now = now;

            // Act
            var pruned = NewStore().Prune(TimeSpan.FromDays(7));

            // Assert
            Assert.AreEqual(1, pruned);
            Assert.IsFalse(NewStore().Exists(old));
            Assert.IsTrue(NewStore().Exists(recent));
        }

        private EfInboxReceiptStore NewStore() => new(new FileContextFactory(_options), _clock);

        private EfRunIndex NewIndex() => new(new FileContextFactory(_options), _clock);

        private int CountReceipts()
        {
            using var context = new AQueenContext(_options);
            return context.InboxReceipts.Count();
        }

        private sealed class FileContextFactory(DbContextOptions<AQueenContext> options) : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }

        private sealed class MutableClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
