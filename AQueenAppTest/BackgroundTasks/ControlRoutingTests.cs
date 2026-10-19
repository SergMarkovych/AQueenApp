using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#806: /control resolves its target run the way /answer does. Comms stamps an
    // in-topic message with RunId = the thread id and an out-of-topic one with a fresh
    // GUID — never the /goal-time key — so the old lookup by RunId found nothing. Real
    // consumer, real topic map, real cancellation registry and real completion notifier
    // (the active-run source); only Comms and the facade are hand-rolled doubles.
    [TestClass]
    public class ControlRoutingTests
    {
        private const string RunAlpha = "01ALPHA0000000000000000000";
        private const string RunBeta = "01BETA00000000000000000000";

        [TestMethod]
        public async Task ControlStopInsideTopic_StopsTheRunOwningThatThread()
        {
            // Retrieve — two active Telegram-bound runs, each with its own topic.
            var fixture = new Fixture();
            var alphaToken = fixture.Bind(RunAlpha, threadId: 111);
            var betaToken = fixture.Bind(RunBeta, threadId: 222);
            var comms = new RecordingCommsClient(
                RecordingCommsClient.Poll("c1", Control(runId: "222", "stop", threadId: 222)));
            var consumer = fixture.BuildConsumer(comms);

            // Capture
            await consumer.PollLoopAsync(string.Empty, comms.DrainToken).ConfigureAwait(false);

            // Assert — the thread pinned BETA; ALPHA is untouched; the reply sits in the topic.
            Assert.IsTrue(betaToken.IsCancellationRequested, "The run owning thread 222 must be stopped.");
            Assert.IsFalse(alphaToken.IsCancellationRequested, "The other active run must not be stopped.");
            var reply = comms.Notifications.Single();
            Assert.AreEqual($"Run {RunBeta} stopped.", reply.Text);
            Assert.AreEqual(222, reply.MessageThreadId, "The reply must land in the topic the control came from.");
        }

        [TestMethod]
        public async Task ControlStopOutsideTopic_WithSingleActiveRun_StopsThatRun()
        {
            // Retrieve — one active run; the control carries a fresh Comms GUID run id.
            var fixture = new Fixture();
            var alphaToken = fixture.Bind(RunAlpha, threadId: null);
            var comms = new RecordingCommsClient(
                RecordingCommsClient.Poll("c1", Control(runId: Guid.NewGuid().ToString("N"), "stop", threadId: null)));
            var consumer = fixture.BuildConsumer(comms);

            // Capture
            await consumer.PollLoopAsync(string.Empty, comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(alphaToken.IsCancellationRequested, "The lone active run must be the stop target.");
            Assert.AreEqual($"Run {RunAlpha} stopped.", comms.Notifications.Single().Text);
        }

        [TestMethod]
        public async Task ControlStopOutsideTopic_WithTwoActiveRuns_StopsNothingAndListsThem()
        {
            // Retrieve — two active runs and a control that pins neither.
            var fixture = new Fixture();
            var alphaToken = fixture.Bind(RunAlpha, threadId: 111, goal: "fix the parser");
            var betaToken = fixture.Bind(RunBeta, threadId: 222, goal: "bump the docs");
            var comms = new RecordingCommsClient(
                RecordingCommsClient.Poll("c1", Control(runId: Guid.NewGuid().ToString("N"), "stop", threadId: null)));
            var consumer = fixture.BuildConsumer(comms);

            // Capture
            await consumer.PollLoopAsync(string.Empty, comms.DrainToken).ConfigureAwait(false);

            // Assert — nothing stopped; one reply naming both runs.
            Assert.IsFalse(alphaToken.IsCancellationRequested, "An ambiguous control must not stop ALPHA.");
            Assert.IsFalse(betaToken.IsCancellationRequested, "An ambiguous control must not stop BETA.");
            var reply = comms.Notifications.Single().Text;
            StringAssert.Contains(reply, "nothing was stopped");
            StringAssert.Contains(reply, "01ALPHA0: fix the parser");
            StringAssert.Contains(reply, "01BETA00: bump the docs");
        }

        [TestMethod]
        public async Task ControlStatusInsideTopic_ReportsTheRunOwningThatThread()
        {
            // Retrieve
            var fixture = new Fixture();
            fixture.Bind(RunAlpha, threadId: 111, goal: "fix the parser");
            fixture.Bind(RunBeta, threadId: 222, goal: "bump the docs");
            var comms = new RecordingCommsClient(
                RecordingCommsClient.Poll("c1", Control(runId: "111", "status", threadId: 111)));
            var consumer = fixture.BuildConsumer(comms);

            // Capture
            await consumer.PollLoopAsync(string.Empty, comms.DrainToken).ConfigureAwait(false);

            // Assert
            Assert.AreEqual($"Run {RunAlpha}: Running on: fix the parser.", comms.Notifications.Single().Text);
        }

        private static InboundMessage Control(string runId, string text, int? threadId)
            => new()
            {
                RunId = runId,
                Kind = InboundKind.Control,
                Text = text,
                MessageThreadId = threadId,
                ChannelId = "approvals",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
            };

        // Owns the shared singletons a bound run lives in, and builds the consumer over
        // a real scope factory that resolves them.
        private sealed class Fixture
        {
            private readonly IOptions<InboxConsumerOptions> _options =
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "approvals" });

            public RunTopicMap TopicMap { get; } = new();

            public RunChannelMap ChannelMap { get; } = new();

            public RunCancellationRegistry Registry { get; } = new();

            public TelegramStubRunFacade Facade { get; } = new();

            public OwnerRunCompletionNotifier Notifier { get; private set; }

            // Mirrors a bound, executing run: registered for completion (active), mapped
            // to its topic, and holding the executor-side per-run token.
            public CancellationToken Bind(string runId, int? threadId, string goal = "do work")
            {
                Notifier ??= new OwnerRunCompletionNotifier(
                    new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                    TopicMap,
                    ChannelMap,
                    _options,
                    NullLogger<OwnerRunCompletionNotifier>.Instance);
                Notifier.Register(runId, goal);
                Facade.SeedGoal(runId, goal);
                if (threadId is int tid)
                {
                    TopicMap.Set(runId, tid);
                }

                return Registry.Register(runId, CancellationToken.None);
            }

            public CommsInboxConsumer BuildConsumer(RecordingCommsClient comms)
            {
                var services = new ServiceCollection();
                services.AddScoped<Comms.Helper.ICommsClient>(_ => comms);
                services.AddScoped<IRunFacade>(_ => Facade);
                services.AddSingleton<IRunCompletionNotifier>(Notifier);
                services.AddSingleton<IRunTopicMap>(TopicMap);
                services.AddSingleton<IRunChannelMap>(ChannelMap);
                services.AddSingleton<IRunCancellationRegistry>(Registry);
                var provider = services.BuildServiceProvider();

                return new CommsInboxConsumer(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    _options,
                    NullLogger<CommsInboxConsumer>.Instance);
            }
        }
    }
}
