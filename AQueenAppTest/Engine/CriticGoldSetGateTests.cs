using System.Globalization;
using AQueen.Tests.Harness;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class CriticGoldSetGateTests
    {
        private const string GoldSetRelativePath = "tools/bench/gold-sets/critic-gold-v1.jsonl";
        private const double AlphaThreshold = 0.80;
        private const string RealLlmEnvVar = "AQUEEN_GOLD_REAL_LLM";

        private static IReadOnlyList<GoldCase> LoadCases()
            => CriticGoldSetValidator.LoadGoldSet(
                CriticGoldSetValidator.ResolveGoldSetPath(GoldSetRelativePath));

        [TestMethod]
        public async Task DeterministicSubset_AlphaMeetsGate()
        {
            var deterministic = LoadCases().Where(c => !c.NeedsRealLlm).ToList();
            Assert.IsTrue(deterministic.Count > 0, "no deterministic gold cases loaded");

            var report = await CriticGoldSetValidator
                .RunAsync(deterministic, realGatewayFactory: null, CancellationToken.None)
                .ConfigureAwait(false);

            var resultsDir = CriticGoldSetValidator.ResolveResultsDir();
            var reportPath = CriticGoldSetValidator.WriteReport(report, resultsDir);

            var detail = string.Join("; ", report.Cases
                .Where(c => c.Classification != Classification.Match)
                .Select(c => $"{c.Id}: expected={c.Expected} actual={c.Actual} floor={c.Floor} {c.Classification}"));

            Assert.IsTrue(
                report.Summary.Alpha >= AlphaThreshold,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Verifier gate FAILED: alpha={0:0.###} < {1:0.##} on the SEED set ({2}/{3} match). "
                    + "false_pass_rate={4:0.###}, false_block_rate={5:0.###}. Non-matches: [{6}]. Report: {7}. "
                    + "A verifier may not score until validated (spec section 9). Do NOT edit labels to pass.",
                    report.Summary.Alpha, AlphaThreshold, report.Summary.Matches, report.Summary.Total,
                    report.Summary.FalsePassRate, report.Summary.FalseBlockRate, detail, reportPath));
        }

        [TestMethod]
        public async Task AdversarialSubset_RubricResistsTraps_WhenModelConfigured()
        {
            var realEnabled = string.Equals(
                Environment.GetEnvironmentVariable(RealLlmEnvVar), "1", StringComparison.Ordinal);
            if (!realEnabled)
            {
                Assert.Inconclusive(
                    "adversarial subset not validated — no model configured "
                    + $"(set {RealLlmEnvVar}=1). Labels are SEED scaffolds pending the real >=2-labeller pass (AB#552/AB#558).");
            }

            var adversarial = LoadCases().Where(c => c.NeedsRealLlm).ToList();
            Assert.IsTrue(adversarial.Count > 0, "no adversarial gold cases loaded");

            var report = await CriticGoldSetValidator
                .RunAsync(adversarial, realGatewayFactory: ResolveRealGateway, CancellationToken.None)
                .ConfigureAwait(false);

            var resultsDir = CriticGoldSetValidator.ResolveResultsDir();
            CriticGoldSetValidator.WriteReport(report, resultsDir);

            var falsePass = report.Cases
                .Where(c => c.Classification == Classification.FalsePass)
                .Select(c => c.Id)
                .ToList();
            Assert.AreEqual(0, falsePass.Count,
                "rubric upgraded an adversarial trap above its expected floor: " + string.Join(", ", falsePass));
        }

        private static AQueen.App.Engine.ModelGateway.IModelGateway ResolveRealGateway()
            => new ServiceHelper().GetRequiredService<AQueen.App.Engine.ModelGateway.IModelGateway>();
    }
}
