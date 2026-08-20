using System.Collections.Generic;
using System.Globalization;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ProviderBudgetLedger (AB#755): atomic reserve-then-commit budget gate. Reserving
    // bounds concurrent overshoot to one estimate; committing books the real cost and a
    // non-USD / unparseable amount is counted rather than silently booked as free.
    [TestClass]
    public class ProviderBudgetLedgerTests
    {
        [TestMethod]
        public void TryReserve_RejectsSecondReservation_WhenReservedEstimateReachesCap()
        {
            // Cap 0.015 is below one estimate (0.020): once one call is reserved, a second
            // concurrent reservation must be rejected — the atomic fix for check-then-act.
            var ledger = new ProviderBudgetLedger(
                new Dictionary<string, ProviderBudget> { ["p"] = new() { MaxCostUsd = 0.015m } },
                estimatePerCall: 0.020m);

            Assert.IsTrue(ledger.TryReserve("p"), "first reservation fits under the cap");
            Assert.IsFalse(ledger.TryReserve("p"), "committed+reserved has reached the cap");
        }

        [TestMethod]
        public void ReleaseReservation_ReturnsHeadroom_SoNextCallCanReserve()
        {
            var ledger = new ProviderBudgetLedger(
                new Dictionary<string, ProviderBudget> { ["p"] = new() { MaxCostUsd = 0.015m } },
                estimatePerCall: 0.020m);

            Assert.IsTrue(ledger.TryReserve("p"));
            Assert.IsFalse(ledger.TryReserve("p"));

            ledger.ReleaseReservation("p");

            Assert.IsTrue(ledger.TryReserve("p"), "released reservation frees the headroom");
        }

        [TestMethod]
        public void Record_NullUsage_DoesNotThrow_AndReleasesReservation()
        {
            // A successful response with null usage must never be discarded by a
            // ledger-booking throw; it books nothing and releases the reservation.
            var ledger = new ProviderBudgetLedger(
                new Dictionary<string, ProviderBudget> { ["p"] = new() { MaxCostUsd = 1m } },
                estimatePerCall: 0.05m);

            Assert.IsTrue(ledger.TryReserve("p"));
            ledger.Record("p", null);

            Assert.AreEqual(0, ledger.CostParseFailures);
            Assert.IsTrue(ledger.TryReserve("p"), "reservation was released, headroom remains");
        }

        [TestMethod]
        public void Record_NonUsdCurrency_CountsParseFailure_AndBooksZero()
        {
            var ledger = new ProviderBudgetLedger(
                new Dictionary<string, ProviderBudget> { ["p"] = new() { MaxCostUsd = 0.001m } },
                estimatePerCall: 0.0001m);

            Assert.IsTrue(ledger.TryReserve("p"));
            ledger.Record("p", Usage(new Money("EUR", "100.00")));

            Assert.AreEqual(1, ledger.CostParseFailures);
            // Booked zero (EUR ignored) => the tiny cap is not tripped by the release path.
            Assert.IsTrue(ledger.TryReserve("p"));
        }

        [TestMethod]
        public void Record_UnparseableAmount_CountsParseFailure()
        {
            var ledger = new ProviderBudgetLedger(
                new Dictionary<string, ProviderBudget> { ["p"] = new() { MaxCostUsd = 1m } },
                estimatePerCall: 0.05m);

            Assert.IsTrue(ledger.TryReserve("p"));
            ledger.Record("p", Usage(new Money("USD", "not-a-number")));

            Assert.AreEqual(1, ledger.CostParseFailures);
        }

        [TestMethod]
        public void Record_ValidUsd_BooksCost_NoParseFailure()
        {
            var ledger = new ProviderBudgetLedger(
                new Dictionary<string, ProviderBudget> { ["p"] = new() { MaxCostUsd = 0.015m } },
                estimatePerCall: 0.001m);

            Assert.IsTrue(ledger.TryReserve("p"));
            ledger.Record("p", Usage(new Money("USD", 0.020m.ToString("0.000000", CultureInfo.InvariantCulture))));

            Assert.AreEqual(0, ledger.CostParseFailures);
            Assert.IsFalse(ledger.TryReserve("p"), "booked 0.020 > cap 0.015 => exhausted");
        }

        private static ModelUsage Usage(Money cost)
            => new(InputTokens: 0, OutputTokens: 0, CacheReadTokens: 0, CacheCreationTokens: 0, Cost: cost);
    }
}
