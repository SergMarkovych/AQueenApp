using System.Net;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types.Enums;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class AnthropicModelGatewayTests
    {
        private static AnthropicModelGateway Build(FakeAnthropicClient client, CollectingAuditor auditor)
        {
            return new AnthropicModelGateway(
                secrets: new FixedSecretProvider("ANTHROPIC_API_KEY", "fake-key"),
                client: client,
                pricing: new ModelPricingTable(),
                auditor: auditor,
                clock: TimeProvider.System,
                jitter: new Random(Seed: 42));
        }

        [TestMethod]
        public async Task HappyPath_ReturnsResponseWithCallIdAttemptAndCost()
        {
            var fake = new FakeAnthropicClient().EnqueueSuccess(
                inputTokens: 1000, outputTokens: 500, cacheReadTokens: 200);
            var auditor = new CollectingAuditor();
            var sut = Build(fake, auditor);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, response.Attempt);
            Assert.AreEqual("claude-sonnet-4-6", response.ModelId);
            Assert.AreEqual(StopReason.EndTurn, response.StopReason);
            Assert.AreEqual(1000, response.Usage.InputTokens);
            Assert.AreEqual(500, response.Usage.OutputTokens);
            Assert.AreEqual(200, response.Usage.CacheReadTokens);

            // Cost = 1000*$3/M + 500*$15/M + 200*$0.30/M = 0.003 + 0.0075 + 0.00006.
            Assert.AreEqual("USD", response.Usage.Cost.Currency);
            Assert.AreEqual("0.010560", response.Usage.Cost.Amount);

            Assert.AreEqual(1, auditor.Rows.Count);
            Assert.AreEqual("success", auditor.Rows[0].Outcome);
            Assert.AreEqual(1, auditor.Rows[0].Attempt);
            Assert.IsNotNull(auditor.Rows[0].ResponseHash);
            Assert.IsNull(auditor.Rows[0].ErrorClass);
        }

        // AB#822: every attempt row names the provider and the SDK's endpoint host.
        [TestMethod]
        public async Task AuditRows_RecordAnthropicProviderAndApiHost_OnRetryAndSuccess()
        {
            // Arrange
            var fake = new FakeAnthropicClient()
                .EnqueueThrow(new HttpRequestException("503", inner: null, statusCode: HttpStatusCode.ServiceUnavailable))
                .EnqueueSuccess();
            var auditor = new CollectingAuditor();
            var sut = Build(fake, auditor);

            // Act
            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, auditor.Rows.Count);
            Assert.IsTrue(auditor.Rows.All(r => r.Provider == "anthropic"));
            Assert.IsTrue(auditor.Rows.All(r => r.Host == "api.anthropic.com"));
        }

        [TestMethod]
        public async Task TransientErrorThenSuccess_RetriesAndAuditsBoth()
        {
            var fake = new FakeAnthropicClient()
                .EnqueueThrow(new HttpRequestException("503", inner: null, statusCode: HttpStatusCode.ServiceUnavailable))
                .EnqueueSuccess();
            var auditor = new CollectingAuditor();
            var sut = Build(fake, auditor);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(2, response.Attempt);
            Assert.AreEqual(2, fake.CallCount);
            Assert.AreEqual(2, auditor.Rows.Count);
            Assert.AreEqual("retried", auditor.Rows[0].Outcome);
            Assert.AreEqual("HttpRequestException", auditor.Rows[0].ErrorClass);
            Assert.AreEqual("success", auditor.Rows[1].Outcome);
            Assert.IsNull(auditor.Rows[1].ErrorClass);
        }

        [TestMethod]
        public async Task NonTransientError_FailsImmediatelyAndAuditsOnce()
        {
            var fake = new FakeAnthropicClient()
                .EnqueueThrow(new HttpRequestException("400", inner: null, statusCode: HttpStatusCode.BadRequest));
            var auditor = new CollectingAuditor();
            var sut = Build(fake, auditor);

            await Assert.ThrowsExactlyAsync<HttpRequestException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, fake.CallCount);
            Assert.AreEqual(1, auditor.Rows.Count);
            Assert.AreEqual("failed", auditor.Rows[0].Outcome);
            Assert.AreEqual("HttpRequestException", auditor.Rows[0].ErrorClass);
        }

        [TestMethod]
        public async Task AllTransientFailures_ExhaustsRetriesAndThrows()
        {
            var fake = new FakeAnthropicClient()
                .EnqueueThrow(new HttpRequestException("503-a", null, HttpStatusCode.ServiceUnavailable))
                .EnqueueThrow(new HttpRequestException("503-b", null, HttpStatusCode.ServiceUnavailable))
                .EnqueueThrow(new HttpRequestException("503-c", null, HttpStatusCode.ServiceUnavailable));
            var auditor = new CollectingAuditor();
            var sut = Build(fake, auditor);

            await Assert.ThrowsExactlyAsync<HttpRequestException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(3, fake.CallCount);
            Assert.AreEqual(3, auditor.Rows.Count);
            Assert.AreEqual("retried", auditor.Rows[0].Outcome);
            Assert.AreEqual("retried", auditor.Rows[1].Outcome);
            Assert.AreEqual("failed", auditor.Rows[2].Outcome);
        }

        [TestMethod]
        public async Task UnknownModelProfileRef_ThrowsInvalidOperation()
        {
            var fake = new FakeAnthropicClient().EnqueueSuccess();
            var sut = Build(fake, new CollectingAuditor());

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal("no-such-profile"), CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(0, fake.CallCount);  // never reached the client
        }

        [TestMethod]
        public async Task AuditRow_ContainsHashesNotBodies()
        {
            var fake = new FakeAnthropicClient().EnqueueSuccess(responseText: "secret stuff");
            var auditor = new CollectingAuditor();
            var sut = Build(fake, auditor);

            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            var row = auditor.Rows[0];
            Assert.IsNotNull(row.RequestHash);
            Assert.IsNotNull(row.ResponseHash);
            Assert.AreEqual(64, row.RequestHash.Length);   // SHA-256 hex
            Assert.AreEqual(64, row.ResponseHash.Length);

            var auditJson = JsonSerializer.Serialize(row, AQueenJson.Options);
            Assert.IsFalse(auditJson.Contains("secret stuff", StringComparison.Ordinal),
                "The audit row must store hashes, not response bodies.");
        }
    }

    [TestClass]
    public class ModelPricingTableTests
    {
        [TestMethod]
        public void Resolve_UnknownProfile_Throws()
        {
            var sut = new ModelPricingTable();
            Assert.ThrowsExactly<InvalidOperationException>(() => sut.Resolve("not-a-real-model"));
        }

        [TestMethod]
        public void ComputeCost_OneMillionInputTokens_ReturnsInputPriceRoundedSixDecimal()
        {
            var sut = new ModelPricingTable();
            var cost = sut.ComputeCost("claude-sonnet-4-6", 1_000_000, 0, 0, 0);
            Assert.AreEqual("USD", cost.Currency);
            Assert.AreEqual("3.000000", cost.Amount);
        }

        [TestMethod]
        public void ComputeCost_MixedTokens_SumsCorrectly()
        {
            var sut = new ModelPricingTable();
            // 1000 in * 3/M + 500 out * 15/M + 200 cRead * 0.30/M + 100 cCrt * 3.75/M
            // = 0.003 + 0.0075 + 0.00006 + 0.000375 = 0.010935
            var cost = sut.ComputeCost("claude-sonnet-4-6", 1000, 500, 200, 100);
            Assert.AreEqual("0.010935", cost.Amount);
        }
    }
}
