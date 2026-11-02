using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data.Host
{
    // AB#888: EF-backed host metadata. Singleton like EfRunIndex: a short-lived AQueenContext per
    // operation via IDbContextFactory. The Key primary key is the write-once guard: the insert is
    // INSERT OR IGNORE, so two hosts starting together cannot both write, and nothing is updated.
    public sealed class EfHostMetadataStore : IHostMetadataStore
    {
        private readonly IDbContextFactory<AQueenContext> _contextFactory;
        private readonly TimeProvider _clock;

        public EfHostMetadataStore(IDbContextFactory<AQueenContext> contextFactory, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(contextFactory);
            ArgumentNullException.ThrowIfNull(clock);
            _contextFactory = contextFactory;
            _clock = clock;
        }

        public string GetOrAdd(string key, string value)
        {
            ArgumentException.ThrowIfNullOrEmpty(key);
            ArgumentException.ThrowIfNullOrEmpty(value);
            using var context = _contextFactory.CreateDbContext();
            var writtenAt = _clock.GetUtcNow().UtcDateTime;
            context.Database.ExecuteSql(
                $"INSERT OR IGNORE INTO \"HostMetadata\" (\"Key\", \"Value\", \"WrittenAtUtc\") VALUES ({key}, {value}, {writtenAt})");
            return context.HostMetadata.AsNoTracking().Where(x => x.Key == key).Select(x => x.Value).Single();
        }
    }
}
