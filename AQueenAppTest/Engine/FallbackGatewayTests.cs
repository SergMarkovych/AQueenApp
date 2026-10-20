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
        public async Task NonTransient4xx_SurfacesImmediately_NoBreakerTrip_NoFailover()
        {
            // p1 throws a non-transient 400 on the first call, then would succeed.
            var p1 = new StubGateway(n => n == 1
                ? throw new HttpRequestException("400", null, HttpStatusCode.BadRequest)
                : Ok("primary"));
            var p2 = new StubGateway(_ => Ok("secondary"));
            // Threshold 1: had the 400 been (wrongly) recorded as a breaker failure, the
            // breaker would be Open and the second call would skip p1 for "secondary".
            var sut = Build([("primary", p1), ("secondary", p2)], threshold: 1);

            var ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(
                () => sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(HttpStatusCode.BadRequest, ex.StatusCode);
            Assert.AreEqual(1, p1.CallCount);
            Assert.AreEqual(0, p2.CallCount, "non-transient client error must not fail over");

            var second = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("primary", second.ModelId, "breaker stayed Closed => p1 is retried, not skipped");
            Assert.AreEqual(2, p1.CallCount);
            Assert.AreEqual(0, p2.CallCount);
        }

        [TestMethod]
        public async Task ProviderConfigError401_FailsOverToBackup()
        {
            // 401 Unauthorized is provider-specific (e.g. an expired primary key), NOT
            // request-poison: a healthy backup should serve it. The primary throws 401 on
            // every call; the chain must trip its breaker and fail over to the backup.
            var p1 = new StubGateway(_ => throw new HttpRequestException("401", null, HttpStatusCode.Unauthorized));
            var p2 = new StubGateway(_ => Ok("secondary"));
            var sut = Build([("primary", p1), ("secondary", p2)], threshold: 1);

            var response = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("secondary", response.ModelId, "401 must fail over to a healthy backup");
            Assert.AreEqual(1, p1.CallCount);
            Assert.AreEqual(1, p2.CallCount);
        }

        [TestMethod]
        public async Task CancelDuringHalfOpenProbe_DoesNotBrickBreaker()
        {
            var clock = new TestClock(Start);
            var p1 = new ProbeGateway(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));
            var p2 = new StubGateway(_ => Ok("secondary"));
            // Threshold 1: the first transient throw opens p1's breaker immediately.
            var sut = Build([("primary", p1), ("secondary", p2)], OptionsValue(threshold: 1), clock);

            // 1) Trip p1's breaker (transient 503) -> Open; fail over to p2.
            var first = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual("secondary", first.ModelId);

            // 2) Cooldown elapses -> next call admits one HalfOpen probe on p1.
            clock.Advance(TimeSpan.FromSeconds(60));

            // 3) The probe blocks; cancel the caller token while it is in flight.
            using var cts = new CancellationTokenSource();
            var probe = sut.CallAsync(ModelRequestFactory.Minimal(), cts.Token);
            await p1.Entered.ConfigureAwait(false);
            await cts.CancelAsync().ConfigureAwait(false);

#pragma warning disable VSTHRD003 // deliberately awaiting the probe call started above
            // Task.Delay surfaces TaskCanceledException (a derived OCE) => assignable, not exact.
            await Assert.ThrowsAsync<OperationCanceledException>(() => probe).ConfigureAwait(false);
#pragma warning restore VSTHRD003

            // 4) Another cooldown: the breaker must re-probe p1 (recovered, not bricked).
            clock.Advance(TimeSpan.FromSeconds(60));
            var recovered = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("primary", recovered.ModelId, "cancelled probe must not brick the breaker");
            Assert.AreEqual(3, p1.CallCount);
        }

        [TestMethod]
        public async Task StaleClosedCallPoison_DuringHalfOpenProbe_DoesNotAdmitSecondProbe()
        {
            var clock = new TestClock(Start);
            var callA = new TaskCompletionSource<ModelResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callC = new TaskCompletionSource<ModelResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var p1 = new ScriptedGateway(n => n switch
            {
                1 => callA.Task,
                2 => Task.FromException<ModelResponse>(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable)),
                3 => callC.Task,
                _ => Task.FromResult(Ok("primary")),
            });
            var p2 = new StubGateway(_ => Ok("secondary"));
            var sut = Build([("primary", p1), ("secondary", p2)], OptionsValue(threshold: 1), clock);

            var a = sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None);

            var b = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual("secondary", b.ModelId, "B trips p1's breaker while A is still in flight");

            clock.Advance(TimeSpan.FromSeconds(60));
            var c = sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None);
            Assert.AreEqual(3, p1.CallCount, "C is admitted as the half-open probe");

            callA.TrySetException(new HttpRequestException("400", null, HttpStatusCode.BadRequest));
#pragma warning disable VSTHRD003 // deliberately awaiting the stale call started above
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => a).ConfigureAwait(false);
#pragma warning restore VSTHRD003

            var d = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual("secondary", d.ModelId, "D must fail over while C's probe is in flight");
            Assert.AreEqual(3, p1.CallCount, "no second concurrent probe reaches p1");

            callC.TrySetResult(Ok("primary"));
#pragma warning disable VSTHRD003 // deliberately awaiting the probe call started above
            Assert.AreEqual("primary", (await c.ConfigureAwait(false)).ModelId);
#pragma warning restore VSTHRD003
            var e = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual("primary", e.ModelId, "C's successful probe closes the breaker");
        }

        [TestMethod]
        public async Task ConcurrentCallsAgainstCap_ReserveBoundsOvershootToOneCall()
        {
            var release = new TaskCompletionSource();
            // p1 costs 0.010 per call; cap 0.015 (above one call, below two). The reserved
            // estimate 0.020 makes a second concurrent reservation exceed the cap.
            var p1 = new BlockingGateway(release.Task, Ok("primary", costUsd: 0.010m));
            var p2 = new StubGateway(_ => Ok("secondary"));
            var options = OptionsValue();
            options.EstimatedCostPerCallUsd = 0.020m;
            options.ProviderBudgets["primary"] = new ProviderBudget { MaxCostUsd = 0.015m };
            var sut = Build([("primary", p1), ("secondary", p2)], options);

            // A reserves against p1 and blocks inside it (reservation in flight).
            var callA = sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None);
            await p1.Entered.ConfigureAwait(false);

            // B races the budget gate: A's reservation makes committed+reserved exceed the
            // cap, so B must fail over to p2 instead of also spending against p1.
            var respB = await sut.CallAsync(ModelRequestFactory.Minimal(), CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual("secondary", respB.ModelId);
            Assert.AreEqual(1, p2.CallCount);

            release.TrySetResult();
#pragma warning disable VSTHRD003 // deliberately awaiting the concurrent call started above
            var respA = await callA.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            Assert.AreEqual("primary", respA.ModelId);
            Assert.AreEqual(1, p1.CallCount, "the second concurrent call must not reach p1");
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
            GatewayResilienceOptions options,
            TimeProvider clock = null)
        {
            var chain = new List<GatewayProvider>(providers.Length);
            foreach (var p in providers)
            {
                chain.Add(new GatewayProvider(p.Name, p.Gateway));
            }
            return new FallbackGateway(chain, Options.Create(options), clock ?? new TestClock(Start));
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

        private sealed class ScriptedGateway : IModelGateway
        {
            private readonly Func<int, Task<ModelResponse>> _respond;

            public ScriptedGateway(Func<int, Task<ModelResponse>> respond) => _respond = respond;

            public int CallCount { get; private set; }

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                CallCount++;
                return _respond(CallCount);
            }
        }

        private sealed class TestClock : TimeProvider
        {
            private DateTimeOffset _now;

            public TestClock(DateTimeOffset start) => _now = start;

            public void Advance(TimeSpan by) => _now += by;

            public override DateTimeOffset GetUtcNow() => _now;
        }

        // Scripts a per-call sequence for the half-open-probe cancellation test: call 1
        // opens the breaker, call 2 (the admitted probe) blocks until the caller token
        // is cancelled and surfaces the OCE, call 3+ succeeds — proving recovery.
        private sealed class ProbeGateway : IModelGateway
        {
            private readonly HttpRequestException _openError;
            private readonly TaskCompletionSource _entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ProbeGateway(HttpRequestException openError) => _openError = openError;

            public Task Entered => _entered.Task;
            public int CallCount { get; private set; }

            public async Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                CallCount++;
                switch (CallCount)
                {
                    case 1:
                        throw _openError;
                    case 2:
                        _entered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                        throw new InvalidOperationException("unreachable: probe was not cancelled");
                    default:
                        return Ok("primary");
                }
            }
        }

        // Signals when it has been entered and blocks on a caller-controlled release, so
        // a test can hold one call inside the provider (reservation in flight, not yet
        // committed) while a second concurrent call races the budget gate.
        private sealed class BlockingGateway : IModelGateway
        {
            private readonly TaskCompletionSource _entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task _release;
            private readonly ModelResponse _response;

            public BlockingGateway(Task release, ModelResponse response)
            {
                _release = release;
                _response = response;
            }

            public Task Entered => _entered.Task;
            public int CallCount { get; private set; }

            public async Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                CallCount++;
                _entered.TrySetResult();
#pragma warning disable VSTHRD003 // caller-controlled release gate; awaited deliberately
                await _release.ConfigureAwait(false);
#pragma warning restore VSTHRD003
                return _response;
            }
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
