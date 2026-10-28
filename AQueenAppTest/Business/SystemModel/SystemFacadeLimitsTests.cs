using System.Globalization;
using AQueen.App.Business.SystemModel;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.SystemModel
{
    // AB#857: GET /api/system/limits — the limits a run started now is sealed with, shown in
    // the New task dialog before Start, and a typical cost only when there is enough history.
    [TestClass]
    public class SystemFacadeLimitsTests
    {
        private readonly InMemoryRunIndex _index = new(new SteppingClock());

        [TestMethod]
        public void GetLimits_AreTheConfiguredBudgetsAndTheContractStepAndTokenLimits()
        {
            // Arrange
            var sut = Build(new ContractBudgetOptions { CostBudgetUsd = 5m, TimeoutMinutes = 15 });

            // Act
            var limits = sut.GetLimits().Value;

            // Assert
            Assert.AreEqual(new Money("USD", "5.00"), limits.CostBudget);
            Assert.AreEqual(TimeSpan.FromMinutes(15), limits.Timeout.Value);
            CollectionAssert.AreEquivalent(new[] { RunMode.Governed, RunMode.APrime }, limits.Modes.Select(m => m.Mode).ToList());
            Assert.IsTrue(limits.Modes.All(m => m.MaxSteps == 30 && m.TokenBudget == 200_000));
        }

        [TestMethod]
        public void GetLimits_TypicalCost_IsTheMedianOfTheModesLast20FinishedRuns()
        {
            // Arrange — 25 governed runs costing 0.01..0.25, newest the most expensive; the
            // last 20 are 0.06..0.25, median 0.155. Baseline runs do not count.
            for (var i = 1; i <= 25; i++)
            {
                Finish(RunMode.Governed, i / 100m);
            }

            Finish(RunMode.APrime, 9m);
            var sut = Build(new ContractBudgetOptions());

            // Act
            var governed = sut.GetLimits().Value.Modes.Single(m => m.Mode == RunMode.Governed);

            // Assert
            Assert.AreEqual(20, governed.TypicalCostSampleSize);
            Assert.AreEqual(0.155m, decimal.Parse(governed.TypicalCost.Value.Amount, CultureInfo.InvariantCulture));
        }

        [TestMethod]
        public void GetLimits_TooFewFinishedRuns_OmitsTheTypicalCost()
        {
            // Arrange
            for (var i = 0; i < SystemFacade.TypicalCostMinimumSample - 1; i++)
            {
                Finish(RunMode.Governed, 0.05m);
            }

            _index.Register("still running", "wd");
            var sut = Build(new ContractBudgetOptions());

            // Act
            var governed = sut.GetLimits().Value.Modes.Single(m => m.Mode == RunMode.Governed);

            // Assert
            Assert.IsNull(governed.TypicalCost);
            Assert.AreEqual(0, governed.TypicalCostSampleSize);
        }

        // The stepping clock makes each run finish after the one before.
        private void Finish(RunMode mode, decimal usd)
        {
            var runId = _index.Register("goal", "wd", mode: mode).RunId;
            _index.Complete(runId, new Outcome(
                RunId: Ulid.Parse(runId),
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                Result: OutcomeResult.Success,
                TotalSteps: 1,
                TotalDurationMs: 1000,
                TotalUsage: new ModelUsage(1, 1, 0, 0, new Money("USD", usd.ToString(CultureInfo.InvariantCulture))),
                SuccessCriteria: [],
                CriticVerdict: CriticVerdict.Pass,
                CriticNotes: "ok",
                FailureHandling: null));
        }

        private SystemFacade Build(ContractBudgetOptions budgets)
            => new(
                Options.Create(new ModelGatewayOptions()),
                Options.Create(new GatewayResilienceOptions()),
                Options.Create(new OllamaSettings()),
                Options.Create(new LlamaCppSettings()),
                Options.Create(new ClaudeCliSettings()),
                Options.Create(new ClaudeCliDelegateSettings()),
                Options.Create(new EscalationSettings()),
                new ModelPricingTable(),
                new HostStartTime(TimeProvider.System),
                Options.Create(budgets),
                _index);

        private sealed class SteppingClock : TimeProvider
        {
            private DateTimeOffset _now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

            public override DateTimeOffset GetUtcNow() => _now = _now.AddSeconds(1);
        }
    }
}
