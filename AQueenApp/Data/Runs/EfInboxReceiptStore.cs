using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data.Runs
{
    // ADR-0021 D2: EF-backed inbox receipts. Singleton like EfRunIndex: a short-lived
    // AQueenContext per operation via IDbContextFactory. Duplicate detection is the
    // MessageId primary key, never an in-process check, so it holds across restarts and
    // across concurrent writers.
    public sealed class EfInboxReceiptStore : IInboxReceiptStore
    {
        // SQLITE_CONSTRAINT: the primary-key violation of a second insert of one id.
        private const int SqliteConstraintError = 19;

        private readonly IDbContextFactory<AQueenContext> _contextFactory;
        private readonly TimeProvider _clock;

        public EfInboxReceiptStore(IDbContextFactory<AQueenContext> contextFactory, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(contextFactory);
            ArgumentNullException.ThrowIfNull(clock);
            _contextFactory = contextFactory;
            _clock = clock;
        }

        public bool Exists(Guid messageId)
            => Exists(_contextFactory, messageId);

        public bool TryRecord(Guid messageId, InboxReceiptKind kind, string runId)
        {
            using var context = _contextFactory.CreateDbContext();
            context.InboxReceipts.Add(NewEntity(messageId, kind, runId, _clock));
            try
            {
                context.SaveChanges();
                return true;
            }
            catch (DbUpdateException ex) when (IsDuplicate(ex, _contextFactory, messageId))
            {
                return false;
            }
        }

        public void SetRunId(Guid messageId, string runId)
        {
            using var context = _contextFactory.CreateDbContext();
            context.InboxReceipts.Where(x => x.MessageId == messageId)
                .ExecuteUpdate(s => s.SetProperty(x => x.RunId, runId));
        }

        public InboxReceipt Get(Guid messageId)
        {
            using var context = _contextFactory.CreateDbContext();
            var entity = context.InboxReceipts.AsNoTracking().FirstOrDefault(x => x.MessageId == messageId);
            return entity is null
                ? null
                : new InboxReceipt(entity.MessageId, entity.Kind, entity.RunId, new DateTimeOffset(DateTime.SpecifyKind(entity.ProcessedAtUtc, DateTimeKind.Utc)));
        }

        public int Prune(TimeSpan retention)
        {
            var cutoff = _clock.GetUtcNow().UtcDateTime - retention;
            using var context = _contextFactory.CreateDbContext();
            return context.InboxReceipts.Where(x => x.ProcessedAtUtc < cutoff).ExecuteDelete();
        }

        internal static InboxReceiptEntity NewEntity(Guid messageId, InboxReceiptKind kind, string runId, TimeProvider clock)
            => new()
            {
                MessageId = messageId,
                Kind = kind,
                RunId = runId,
                ProcessedAtUtc = clock.GetUtcNow().UtcDateTime,
            };

        // A failed insert is a duplicate only when it was a constraint violation AND the
        // receipt is there now; any other failure propagates.
        internal static bool IsDuplicate(DbUpdateException ex, IDbContextFactory<AQueenContext> contextFactory, Guid messageId)
            => ex.InnerException is SqliteException { SqliteErrorCode: SqliteConstraintError }
                && Exists(contextFactory, messageId);

        private static bool Exists(IDbContextFactory<AQueenContext> contextFactory, Guid messageId)
        {
            using var context = contextFactory.CreateDbContext();
            return context.InboxReceipts.AsNoTracking().Any(x => x.MessageId == messageId);
        }
    }
}
