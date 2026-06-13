using System.Linq;
using AQueen.App.Data;
using AQueen.App.Data.Runs;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // Regression guard for the SQLite DateTimeOffset ORDER BY failure (AB#539):
    // GetAll ordered on CreatedAt (DateTimeOffset) in SQL, which the SQLite
    // provider cannot translate, so GET /api/runs and the AB#537 startup scan
    // both threw at runtime. The in-memory EF provider used by other tests does
    // not reproduce this, so this exercises EfRunIndex against a real SQLite db.
    [TestClass]
    public class EfRunIndexSqliteTests
    {
        private SqliteConnection _connection;
        private IDbContextFactory<AQueenContext> _factory;

        [TestInitialize]
        public void Setup()
        {
            // A kept-open in-memory connection keeps the schema alive across the
            // short-lived contexts the factory hands out, mirroring production's
            // IDbContextFactory<AQueenContext> + UseSqlite seam.
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();

            var options = new DbContextOptionsBuilder<AQueenContext>()
                .UseSqlite(_connection)
                .Options;

            _factory = new SharedConnectionContextFactory(options);
            using var context = _factory.CreateDbContext();
            context.Database.EnsureCreated();
        }

        [TestCleanup]
        public void Cleanup() => _connection?.Dispose();

        [TestMethod]
        public void GetAll_AgainstSqlite_ReturnsRunsMostRecentFirstWithoutThrowing()
        {
            var clock = new SteppingClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
            var index = new EfRunIndex(_factory, clock);

            var oldest = index.Register("oldest goal", "wd");
            var middle = index.Register("middle goal", "wd");
            var newest = index.Register("newest goal", "wd");

            var all = index.GetAll();

            Assert.AreEqual(3, all.Count);
            CollectionAssert.AreEqual(
                new[] { newest.RunId, middle.RunId, oldest.RunId },
                all.Select(r => r.RunId).ToList(),
                "GetAll must return runs most-recent-first by CreatedAt.");
        }

        // Each call advances by one second, giving the three runs strictly
        // increasing CreatedAt values so most-recent-first ordering is unambiguous.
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
