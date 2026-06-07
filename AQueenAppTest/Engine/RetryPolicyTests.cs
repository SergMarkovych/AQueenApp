using System.Net;
using AQueen.App.Engine.ModelGateway;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // RetryPolicy (docs/03-runtime-security.md §9) decides what model-gateway errors
    // are retried and the backoff schedule. It shipped with no tests.
    [TestClass]
    public class RetryPolicyTests
    {
        // ComputeBackoff is only ever called with attempt in 1..MaxAttempts (the
        // gateways loop from 1 and retry while attempt < MaxAttempts), so that is the
        // domain pinned here.
        [DataTestMethod]
        [DataRow(1, 1000)]
        [DataRow(2, 2000)]
        [DataRow(3, 4000)]
        [DataRow(4, 4000)] // index clamps to the last band
        public void ComputeBackoff_StaysWithinJitterBandOfTheSchedule(int attempt, int baseMs)
        {
            var rng = new Random(12345);
            for (var i = 0; i < 500; i++)
            {
                var ms = RetryPolicy.ComputeBackoff(attempt, rng).TotalMilliseconds;
                Assert.IsTrue(
                    ms >= baseMs * 0.75 && ms <= baseMs * 1.25,
                    $"attempt {attempt}: {ms}ms outside [{baseMs * 0.75}, {baseMs * 1.25}]");
            }
        }

        [TestMethod]
        public void ComputeBackoff_AppliesNonZeroJitter()
        {
            // Over many draws the value should actually vary (not a fixed baseMs).
            var rng = new Random(7);
            var distinct = new HashSet<double>();
            for (var i = 0; i < 50; i++)
            {
                distinct.Add(RetryPolicy.ComputeBackoff(2, rng).TotalMilliseconds);
            }
            Assert.IsTrue(distinct.Count > 1, "jitter should make successive backoffs differ");
        }

        [DataTestMethod]
        [DataRow(HttpStatusCode.TooManyRequests, true)]
        [DataRow(HttpStatusCode.InternalServerError, true)]
        [DataRow(HttpStatusCode.BadGateway, true)]
        [DataRow(HttpStatusCode.ServiceUnavailable, true)]
        [DataRow(HttpStatusCode.GatewayTimeout, true)]
        [DataRow(HttpStatusCode.BadRequest, false)]
        [DataRow(HttpStatusCode.NotFound, false)]
        [DataRow(HttpStatusCode.Unauthorized, false)]
        public void IsTransient_ClassifiesHttpStatus(HttpStatusCode code, bool expected)
            => Assert.AreEqual(expected, RetryPolicy.IsTransient(new HttpRequestException("x", null, code)));

        [TestMethod]
        public void IsTransient_TimeoutAndNullStatusAreTransient_OthersAreNot()
        {
            Assert.IsTrue(RetryPolicy.IsTransient(new TimeoutException()));
            Assert.IsTrue(RetryPolicy.IsTransient(new HttpRequestException("network", null, null)), "no status = network error");
            Assert.IsFalse(RetryPolicy.IsTransient(new InvalidOperationException()));
            Assert.IsFalse(RetryPolicy.IsTransient(new ArgumentNullException()));
        }
    }
}
