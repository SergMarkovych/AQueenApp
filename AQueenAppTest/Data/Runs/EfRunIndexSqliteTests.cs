using System.Linq;
using AQueen.App.Data.Runs;
using AQueen.Tests.TestBase;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // Regression guard for the SQLite DateTimeOffset ORDER BY failure (AB#539):
    // GetAll ordered on CreatedAt (DateTimeOffset) in SQL, which the SQLite
    // provider cannot translate, so GET /api/runs and the AB#537 startup scan
    // both threw at runtime. The in-memory EF provider used by other tests does
    // not reproduce this, so this exercises EfRunIndex against a real SQLite db
    // via SqliteIntegrationTestBase.
    [TestClass]
    public class EfRunIndexSqliteTests : SqliteIntegrationTestBase
    {
        [TestMethod]
        public void GetAll_AgainstSqlite_ReturnsRunsMostRecentFirstWithoutThrowing()
        {
            var clock = SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
            var index = new EfRunIndex(Factory, clock);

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
    }
}
