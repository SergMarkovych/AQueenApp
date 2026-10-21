using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data.Runs
{
    // ADR-0021: EF-backed run binding store. Singleton like EfRunIndex: a short-lived
    // AQueenContext per operation via IDbContextFactory. Bind is a read-then-write,
    // serialized in-process (the host is the only writer of the database).
    public sealed class EfRunBindingStore : IRunBindingStore
    {
        private readonly IDbContextFactory<AQueenContext> _contextFactory;
        private readonly TimeProvider _clock;
        private readonly Lock _bindGate = new();

        public EfRunBindingStore(IDbContextFactory<AQueenContext> contextFactory, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(contextFactory);
            ArgumentNullException.ThrowIfNull(clock);
            _contextFactory = contextFactory;
            _clock = clock;
        }

        public void Bind(string runId, string channelId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);

            lock (_bindGate)
            {
                using var context = _contextFactory.CreateDbContext();
                var entity = context.RunBindings.FirstOrDefault(x => x.RunId == runId);
                if (entity is null)
                {
                    context.RunBindings.Add(new RunBindingEntity
                    {
                        RunId = runId,
                        ChannelId = channelId ?? string.Empty,
                        BoundAt = _clock.GetUtcNow(),
                    });
                }
                else
                {
                    entity.ChannelId = channelId ?? string.Empty;
                }

                context.SaveChanges();
            }
        }

        public void SetTopic(string runId, int threadId)
        {
            using var context = _contextFactory.CreateDbContext();
            context.RunBindings.Where(x => x.RunId == runId)
                .ExecuteUpdate(s => s.SetProperty(x => x.ThreadId, threadId));
        }

        public bool MarkCompletionNotified(string runId)
        {
            var now = _clock.GetUtcNow();
            using var context = _contextFactory.CreateDbContext();
            return context.RunBindings.Where(x => x.RunId == runId && x.CompletionNotifiedAt == null)
                .ExecuteUpdate(s => s.SetProperty(x => x.CompletionNotifiedAt, now)) == 1;
        }

        public void MarkTopicClosed(string runId)
        {
            var now = _clock.GetUtcNow();
            using var context = _contextFactory.CreateDbContext();
            context.RunBindings.Where(x => x.RunId == runId && x.TopicClosedAt == null)
                .ExecuteUpdate(s => s.SetProperty(x => x.TopicClosedAt, now));
        }

        public void MarkPauseNotified(string runId)
        {
            var now = _clock.GetUtcNow();
            using var context = _contextFactory.CreateDbContext();
            context.RunBindings.Where(x => x.RunId == runId)
                .ExecuteUpdate(s => s.SetProperty(x => x.PauseNotifiedAt, now));
        }

        public RunBinding Get(string runId)
        {
            using var context = _contextFactory.CreateDbContext();
            var entity = context.RunBindings.AsNoTracking().FirstOrDefault(x => x.RunId == runId);
            return entity is null ? null : ToRecord(entity);
        }

        public IReadOnlyList<RunBinding> GetAwaitingCompletionNotice()
        {
            using var context = _contextFactory.CreateDbContext();
            return context.RunBindings.AsNoTracking()
                .Where(x => x.CompletionNotifiedAt == null)
                .ToList()
                .Select(ToRecord)
                .ToList();
        }

        private static RunBinding ToRecord(RunBindingEntity entity)
            => new(entity.RunId, entity.ChannelId, entity.ThreadId, entity.BoundAt, entity.CompletionNotifiedAt, entity.TopicClosedAt, entity.PauseNotifiedAt);
    }
}
