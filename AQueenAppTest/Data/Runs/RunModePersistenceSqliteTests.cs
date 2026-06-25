using AQueen.App.Data.Runs;
using AQueen.Tests.TestBase;
using AQueen.Types.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // AB#555: the run-mode selection must survive the round trip through the EF
    // run index so the background executor can read it back and branch. Exercised
    // against real SQLite (not EF-InMemory) because the column is mapped with an
    // enum->string conversion and a nullable default-on-read, both of which the
    // in-memory provider can mask.
    [TestClass]
    public class RunModePersistenceSqliteTests : SqliteIntegrationTestBase
    {
        [TestMethod]
        public void Register_APrime_RoundTripsAsAPrime()
        {
            var index = new EfRunIndex(Factory, SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));

            var registered = index.Register("goal", "wd", domain: null, mode: RunMode.APrime);
            var readBack = index.Get(registered.RunId);

            Assert.IsNotNull(readBack);
            Assert.AreEqual(RunMode.APrime, readBack.Mode, "APrime must persist and read back unchanged.");
        }

        [TestMethod]
        public void Register_Governed_RoundTripsAsGoverned()
        {
            var index = new EfRunIndex(Factory, SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));

            var registered = index.Register("goal", "wd", domain: null, mode: RunMode.Governed);
            var readBack = index.Get(registered.RunId);

            Assert.IsNotNull(readBack);
            Assert.AreEqual(RunMode.Governed, readBack.Mode);
        }

        [TestMethod]
        public void Register_DefaultMode_IsGoverned()
        {
            var index = new EfRunIndex(Factory, SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));

            var registered = index.Register("goal", "wd");
            var readBack = index.Get(registered.RunId);

            Assert.IsNotNull(readBack);
            Assert.AreEqual(RunMode.Governed, readBack.Mode, "An unspecified mode must default to Governed (back-compat).");
        }

        [TestMethod]
        public void LegacyRowWithNullMode_ReadsBackAsGoverned()
        {
            // The migration's reason to exist: a row written BEFORE the Mode column
            // existed reads back as NULL, which the index must coalesce to Governed.
            // Force a real NULL row (Register always writes a value) and read it back.
            var index = new EfRunIndex(Factory, SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z")));
            var registered = index.Register("goal", "wd", domain: null, mode: RunMode.APrime);

            using (var ctx = Factory.CreateDbContext())
            {
                var affected = ctx.Database.ExecuteSqlRaw(
                    "UPDATE Run SET Mode = NULL WHERE RunId = {0}", registered.RunId);
                Assert.AreEqual(1, affected, "the NULL-Mode setup must touch exactly the one row.");
            }

            var readBack = index.Get(registered.RunId);
            Assert.IsNotNull(readBack);
            Assert.AreEqual(RunMode.Governed, readBack.Mode,
                "A NULL Mode (pre-migration row) must read back as Governed.");
        }
    }
}
