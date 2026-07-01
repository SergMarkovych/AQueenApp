using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // FallbackGateway (AB#755): ordered failover across per-provider gateways with a
    // circuit breaker and per-provider budget, terminating in a typed
    // AllProvidersUnavailableException. Deterministic via TestClock + stub gateways.
    [TestClass]
    public class FallbackGatewayTests
    {
        private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        [TestMethod]
        public async Task FirstProviderSucceeds_ReturnsWithoutTouchingSecond()
        {
            var p1 = new StubGateway(_ => Ok("primary"));
            var p2 = new StubGateway(_ => Ok("secondary"));
            var sut = Build([("primary", p1), ("secondary", p2)]);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("primary", response.ModelId);
            Assert.AreEqual(1, p1.CallCount);
            Assert.AreEqual(0, p2.CallCount);
        }

        [TestMethod]
        public async Task NonTransientThrowOnFirst_FailsOverToSecond()
        {
            var p1 = new StubGateway(_ => throw new HttpRequestException("400", null, HttpStatusCode.BadRequest));
            var p2 = new StubGateway(_ => Ok("secondary"));
            var sut = Build([("primary", p1), ("secondary", p2)]);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("secondary", response.ModelId);
            Assert.AreEqual(1, p1.CallCount);
            Assert.AreEqual(1, p2.CallCount);
        }

        [TestMethod]
        public async Task AllProvidersFail_ThrowsWithPerProviderReasons()
        {
            var p1 = new StubGateway(_ => throw new HttpRequestException("500", null, HttpStatusCode.InternalServerError));
            var p2 = new StubGateway(_ => throw new InvalidOperationException("boom"));
            var sut = Build([("primary", p1), ("secondary", p2)]);

            var ex = await Assert.ThrowsExactlyAsync<AllProvidersUnavailableException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(2, ex.Failures.Count);
            Assert.AreEqual("primary", ex.Failures[0].ProviderName);
            Assert.AreEqual("HttpRequestException", ex.Failures[0].ErrorClass);
            Assert.AreEqual("secondary", ex.Failures[1].ProviderName);
            Assert.AreEqual("InvalidOperationException", ex.Failures[1].ErrorClass);
        }

        [TestMethod]
        public async Task OpenBreaker_SkipsProviderFast_OnSubsequentCall()
        {
            var p1 = new StubGateway(_ => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));
            var p2 = new StubGateway(_ => Ok("secondary"));
            // Threshold 1: one failure opens the breaker for the first provider.
            var sut = Build([("primary", p1), ("secondary", p2)], threshold: 1);

            var first = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);
            var second = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("secondary", first.ModelId);
            Assert.AreEqual("secondary", second.ModelId);
            Assert.AreEqual(1, p1.CallCount);   // second call skipped it while the breaker was open
            Assert.AreEqual(2, p2.CallCount);
        }

        [TestMethod]
        public async Task BudgetExhausted_FailsOverToNextProvider()
        {
            var p1 = new StubGateway(_ => Ok("primary", costUsd: 0.010000m));
            var p2 = new StubGateway(_ => Ok("secondary"));
            var options = OptionsValue();
            options.ProviderBudgets["primary"] = new ProviderBudget { MaxCostUsd = 0.005m };
            var sut = Build([("primary", p1), ("secondary", p2)], options);

            var first = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);
            var second = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("primary", first.ModelId);     // first call is within budget
            Assert.AreEqual("secondary", second.ModelId);  // recorded spend now exceeds the cap
            Assert.AreEqual(1, p1.CallCount);              // never called again once exhausted
            Assert.AreEqual(1, p2.CallCount);
        }

        [TestMethod]
        public async Task AllBudgetsExhausted_ThrowsWithBudgetReasons()
        {
            var p1 = new StubGateway(_ => Ok("primary", costUsd: 0.010000m));
            var options = OptionsValue();
            options.ProviderBudgets["primary"] = new ProviderBudget { MaxCostUsd = 0.005m };
            var sut = Build([("primary", p1)], options);

            await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            var ex = await Assert.ThrowsExactlyAsync<AllProvidersUnavailableException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, ex.Failures.Count);
            Assert.AreEqual("budget-exhausted", ex.Failures[0].Reason);
            Assert.IsNull(ex.Failures[0].ErrorClass);
        }

        [TestMethod]
        public async Task PreCanceledToken_ThrowsAndCallsNoProvider()
        {
            var p1 = new StubGateway(_ => Ok("primary"));
            var sut = Build([("primary", p1)]);
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync().ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), cts.Token)).ConfigureAwait(false);

            Assert.AreEqual(0, p1.CallCount);
        }

        [TestMethod]
        public async Task RetryExhaustionInProvider_CountsAsOneBreakerFailure()
        {
            // Real AnthropicModelGateway carries RetryPolicy (3 attempts). Three
            // transient throws exhaust its retries and surface ONE throw to the
            // FallbackGateway, which must count that as exactly one breaker failure.
            var fakeClient = new FakeAnthropicClient()
                .EnqueueThrow(new HttpRequestException("503-a", null, HttpStatusCode.ServiceUnavailable))
                .EnqueueThrow(new HttpRequestException("503-b", null, HttpStatusCode.ServiceUnavailable))
                .EnqueueThrow(new HttpRequestException("503-c", null, HttpStatusCode.ServiceUnavailable));
            var primary = new AnthropicModelGateway(
                secrets: new FixedSecretProvider("ANTHROPIC_API_KEY", "fake-key"),
                client: fakeClient,
                pricing: new ModelPricingTable(),
                auditor: new CollectingAuditor(),
                clock: TimeProvider.System,
                jitter: new Random(Seed: 42));
            var backup = new StubGateway(_ => Ok("backup"));

            // Threshold 1: the single retry-exhausted throw must open the breaker.
            var sut = Build([("anthropic", primary), ("backup", backup)], threshold: 1);

            var first = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);
            var second = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("backup", first.ModelId);
            Assert.AreEqual("backup", second.ModelId);
            Assert.AreEqual(3, fakeClient.CallCount);   // one full retry cycle, then fast-skipped
            Assert.AreEqual(2, backup.CallCount);
        }

        private static FallbackGateway Build(
            (string Name, IModelGateway Gateway)[] providers,
            GatewayResilienceOptions options)
        {
            var chain = new List<GatewayProvider>(providers.Length);
            foreach (var p in providers)
            {
                chain.Add(new GatewayProvider(p.Name, p.Gateway));
            }
            return new FallbackGateway(chain, Options.Create(options), new TestClock(Start));
        }

        private static FallbackGateway Build(
            (string Name, IModelGateway Gateway)[] providers, int threshold = 5)
            => Build(providers, OptionsValue(threshold));

        private static GatewayResilienceOptions OptionsValue(int threshold = 5)
            => new() { FailureThreshold = threshold, CooldownSeconds = 60 };

        private static ModelResponse Ok(string modelId, decimal costUsd = 0m, int tokens = 0)
            => new(
                CallId: Ulid.New(),
                ModelId: modelId,
                Content: [new TextBlock("ok")],
                StopReason: StopReason.EndTurn,
                Usage: new ModelUsage(
                    InputTokens: tokens,
                    OutputTokens: 0,
                    CacheReadTokens: 0,
                    CacheCreationTokens: 0,
                    Cost: new Money("USD", costUsd.ToString("0.000000", CultureInfo.InvariantCulture))),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private sealed class StubGateway : IModelGateway
        {
            private readonly Func<int, ModelResponse> _respond;

            public StubGateway(Func<int, ModelResponse> respond) => _respond = respond;

            public int CallCount { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                CallCount++;
                return Task.FromResult(_respond(CallCount));
            }
        }

        private sealed class TestClock : TimeProvider
        {
            private DateTimeOffset _now;

            public TestClock(DateTimeOffset start) => _now = start;

            public override DateTimeOffset GetUtcNow() => _now;
        }
    }

    // DI regression (AB#755): with no fallback chain the container resolves the exact
    // legacy single-provider gateway; with a chain it resolves the FallbackGateway
    // composite and the keyed per-provider gateways.
    [TestClass]
    public class GatewayResilienceRegistrationTests
    {
        [TestMethod]
        public void NoFallbackChain_ResolvesLegacySingleProviderGateway()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ModelGateway:Provider"] = "anthropic",
                })
                .Build();

            using var provider = BuildEngineProvider(configuration);

            var gateway = provider.GetRequiredService<IModelGateway>();

            Assert.IsInstanceOfType<AnthropicModelGateway>(gateway);
        }

        [TestMethod]
        public void FallbackChainConfigured_ResolvesFallbackGateway()
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ModelGateway:Provider"] = "anthropic",
                    ["GatewayResilience:FallbackChain:0"] = "anthropic",
                    ["GatewayResilience:FallbackChain:1"] = "ollama",
                })
                .Build();

            using var provider = BuildEngineProvider(configuration);

            var gateway = provider.GetRequiredService<IModelGateway>();

            Assert.IsInstanceOfType<FallbackGateway>(gateway);
        }

        private static ServiceProvider BuildEngineProvider(IConfiguration configuration)
        {
            var services = new ServiceCollection();
            services.AddSingleton(configuration);
            services.AddLogging();
            services.AddConfigurations(configuration);
            services.AddApplicationServices();
            services.AddAgentEngine(configuration);
            return services.BuildServiceProvider();
        }
    }
}
