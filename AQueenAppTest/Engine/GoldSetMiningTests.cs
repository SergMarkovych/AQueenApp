using AQueen.Tests.Harness;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // Mines the on-disk run trees (runs/<runId>/) into a large gold-set validation
    // report so the alpha Wilson CI lower bound can clear the 0.80 gate at n >> 7
    // (AB#697 — scaling leg of AB#579). Gated behind AQUEEN_MINE_GOLD=1 (mirrors the
    // RealLlm gating in GoldLabellerWiringTests) because it reads the real Debug
    // run tree, which only exists after the app/bench has produced runs.
    [TestClass]
    public class GoldSetMiningTests
    {
        private const string MineEnvVar = "AQUEEN_MINE_GOLD";
        private const string RunsRootEnvVar = "AQUEEN_RUNS_ROOT";
        private const string DefaultRunsRelative = "AQueenApp/bin/Debug/net10.0/runs";
        private const int PerStratumCap = 200;

        [TestMethod]
        public async Task MineRunTrees_ProducesLargeStratifiedReport()
        {
            var enabled = string.Equals(
                Environment.GetEnvironmentVariable(MineEnvVar), "1", StringComparison.Ordinal);
            if (!enabled)
            {
                Assert.Inconclusive($"gold mine not run — set {MineEnvVar}=1 with a populated Debug run tree.");
            }

            var runsRoot = ResolveRunsRoot();
            Assert.IsTrue(Directory.Exists(runsRoot), $"runs root not found: {runsRoot}");

            var scenarios = GoldSetMiner.MineCases(runsRoot, PerStratumCap, out var stats);

            Console.WriteLine(
                $"mined n={scenarios.Count} (success={stats.SuccessCount}, failure={stats.FailureCount}, " +
                $"stopped={stats.StoppedCount}); loaded={stats.Loaded}, skipped(undeserializable)={stats.Skipped}");

            // Every mined case's expected MUST equal the mechanical floor — the seed
            // label is the floor, never the run's own recorded verdict.
            foreach (var s in scenarios)
            {
                var floor = AQueen.App.Engine.Repair.Critic.ComputeFloor(s.RunResult, s.Criteria);
                Assert.AreEqual(s.Expected, floor, $"case {s.Id} seed label must equal floor");
            }

            var report = await CriticGoldSetValidator
                .RunScenariosAsync(scenarios, CancellationToken.None)
                .ConfigureAwait(false);

            var reportPath = CriticGoldSetValidator.WriteReport(report, CriticGoldSetValidator.ResolveResultsDir());
            Console.WriteLine($"report written: {reportPath}");
            Console.WriteLine(
                $"alpha={report.Summary.Alpha}, false_pass={report.Summary.FalsePassRate}, " +
                $"false_block={report.Summary.FalseBlockRate}, n={report.Summary.Total}");

            Assert.IsTrue(report.Summary.Total >= 100,
                $"mined n must be >= 100 to scale past the seed set; got {report.Summary.Total}");

            var trapTypes = report.Summary.ByTrapType.Select(t => t.TrapType).Distinct().Count();
            Assert.IsTrue(trapTypes >= 2, $"report must span >= 2 trap types; got {trapTypes}");
        }

        // Prefer the explicit override; else walk up from the test base dir to the
        // repo root that holds AQueenApp/bin/Debug/net10.0/runs (same upward-walk
        // strategy as CriticGoldSetValidator.ResolveGoldSetPath).
        private static string ResolveRunsRoot()
        {
            var overridePath = Environment.GetEnvironmentVariable(RunsRootEnvVar);
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                return overridePath;
            }

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, DefaultRunsRelative);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
            return Path.Combine(AppContext.BaseDirectory, DefaultRunsRelative);
        }
    }
}
