using AQueen.App.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.TestBase
{
    // Reusable real-SQLite seam for provider-backed tests. Inherit this to exercise
    // EfRunIndex (and future EF repositories) against an actual SQLite provider
    // rather than EF-InMemory, so provider-translation bugs — e.g. the AB#539
    // DateTimeOffset ORDER BY that InMemory could not reproduce — are caught
    // structurally. The kept-open ":memory:" connection keeps the schema alive
    // across the short-lived contexts the factory hands out, mirroring production's
    // IDbContextFactory<AQueenContext> + UseSqlite seam.
    public abstract class SqliteIntegrationTestBase
    {
        private SqliteConnection _connection;

        // Hands out short-lived contexts that share one kept-open SQLite connection,
        // matching how the singleton EfRunIndex resolves contexts in production.
        protected IDbContextFactory<AQueenContext> Factory { get; private set; }

        [TestInitialize]
        public void SqliteSetup()
        {
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();

            var options = new DbContextOptionsBuilder<AQueenContext>()
                .UseSqlite(_connection)
                .Options;

            Factory = new SharedConnectionContextFactory(options);
            using var context = Factory.CreateDbContext();
            context.Database.EnsureCreated();
        }

        [TestCleanup]
        public void SqliteCleanup() => _connection?.Dispose();

        // A monotonic stepping clock: each read advances by one second, giving
        // registered runs strictly-increasing CreatedAt so most-recent-first
        // ordering is unambiguous in tests.
        protected static TimeProvider SteppingClockFrom(DateTimeOffset start) => new SteppingClock(start);

        private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
        {
            private DateTimeOffset _now = start;

            public override DateTimeOffset GetUtcNow()
            {
                var current = _now;
                _now = _now.AddSeconds(1);
                return current;
            }
        }

        private sealed class SharedConnectionContextFactory(DbContextOptions<AQueenContext> options)
            : IDbContextFactory<AQueenContext>
        {
            public AQueenContext CreateDbContext() => new(options);
        }
    }
}
