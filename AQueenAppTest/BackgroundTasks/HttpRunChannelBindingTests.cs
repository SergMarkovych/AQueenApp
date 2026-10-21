using AQueen.App.BackgroundTasks;
using AQueen.App.Controllers;
using AQueen.App.Data.Runs;
using AQueen.Dto;
using AQueen.Types.Configurations;
using Comms.Helper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#806: POST /api/runs carrying a ChannelId binds the run to that Telegram channel
    // through the same IRunChannelBinder a /goal uses — channel map, run topic,
    // completion registration, start ack — so UI/API runs report back. Without a
    // ChannelId the run is unbound, as before. Real binder, maps, index and notifier;
    // the facade and Comms are hand-rolled doubles.
    [TestClass]
    public class HttpRunChannelBindingTests
    {
        private const string RunId = "01HTTPRUN0000000000000000A";

        [TestMethod]
        public async Task StartRun_WithChannelId_BindsChannelTopicAndCompletionNotifier()
        {
            // Retrieve
            var fixture = new Fixture();
            var controller = fixture.BuildController();

            // Capture
            var response = await controller.StartRun(new RunRequestDto
            {
                Goal = "make the build green",
                WorkingDir = "D:/Git/Repo",
                ChannelId = "approvals",
            }).ConfigureAwait(false);

            // Assert — accepted, then bound exactly like a /goal run.
            Assert.IsInstanceOfType<AcceptedAtActionResult>(response);
            CollectionAssert.Contains(fixture.Notifier.GetRegisteredRunIds().ToList(), RunId,
                "The run must be registered for completion reporting.");
            Assert.AreEqual("approvals", fixture.ChannelMap.Get(RunId));
            var topic = fixture.Comms.CreatedTopics.Single();
            Assert.AreEqual(RunId, topic.RunId);
            Assert.AreEqual("approvals", topic.ChannelId);
            Assert.IsNotNull(fixture.TopicMap.GetThreadId(RunId), "The created topic must be mapped to the run.");
            var ack = fixture.Comms.Notifications.Single();
            StringAssert.Contains(ack.Text, "Started run 01HTTPRU on: make the build green");
            Assert.AreEqual("approvals", ack.ChannelId);
        }

        [TestMethod]
        public async Task StartRun_WithoutChannelId_LeavesTheRunUnbound()
        {
            // Retrieve
            var fixture = new Fixture();
            var controller = fixture.BuildController();

            // Capture
            var response = await controller.StartRun(new RunRequestDto
            {
                Goal = "make the build green",
                WorkingDir = "D:/Git/Repo",
            }).ConfigureAwait(false);

            // Assert — accepted, nothing registered, no topic, no Telegram traffic.
            Assert.IsInstanceOfType<AcceptedAtActionResult>(response);
            Assert.AreEqual(0, fixture.Notifier.GetRegisteredRunIds().Count);
            Assert.IsNull(fixture.ChannelMap.Get(RunId));
            Assert.IsNull(fixture.TopicMap.GetThreadId(RunId));
            Assert.AreEqual(0, fixture.Comms.CreatedTopics.Count);
            Assert.AreEqual(0, fixture.Comms.Notifications.Count);
        }

        [TestMethod]
        public async Task StartRun_ForProjectWithAChannel_BindsTheChannelTheRunWasRegisteredWith()
        {
            // Retrieve — AB#821: the request names no channel; the facade registered the
            // run with its project's channel, and that is the one the run is bound to.
            var fixture = new Fixture();
            var facade = new TelegramStubRunFacade { NextRunId = RunId };
            facade.SeedChannel(RunId, "project-channel");
            var controller = fixture.BuildController(facade: facade);

            // Capture
            var response = await controller.StartRun(new RunRequestDto
            {
                Goal = "make the build green",
                ProjectId = "01HV0M5W2K7Z3PXY7ZB9C0NTR1",
            }).ConfigureAwait(false);

            // Assert
            Assert.IsInstanceOfType<AcceptedAtActionResult>(response);
            Assert.AreEqual("project-channel", fixture.ChannelMap.Get(RunId));
            Assert.AreEqual("project-channel", fixture.Comms.CreatedTopics.Single().ChannelId);
        }

        [TestMethod]
        public async Task StartRun_RunAlreadyTerminalWhenBound_GetsCompletionNotice_AndNothingStaysRegistered()
        {
            // Retrieve — the executor finished the run (Failed) before the binder ran, so
            // its own completion notify found nothing registered and reported nothing.
            var fixture = new Fixture();
            var runId = fixture.Index.Register("make the build green", "D:/Git/Repo").RunId;
            fixture.Index.Fail(runId, "build exploded");
            var controller = fixture.BuildController(runId);

            // Capture
            var response = await controller.StartRun(new RunRequestDto
            {
                Goal = "make the build green",
                WorkingDir = "D:/Git/Repo",
                ChannelId = "approvals",
            }).ConfigureAwait(false);

            // Assert — the owner got the result, and no binding is left behind.
            Assert.IsInstanceOfType<AcceptedAtActionResult>(response);
            var notice = fixture.Comms.Notifications.Single(n => n.Text.Contains("finished", StringComparison.Ordinal));
            StringAssert.Contains(notice.Text, "finished: Failed - build exploded");
            Assert.AreEqual("approvals", notice.ChannelId);
            CollectionAssert.DoesNotContain(fixture.Notifier.GetRegisteredRunIds().ToList(), runId,
                "A run already terminal when bound must not be left registered.");
            Assert.IsNull(fixture.TopicMap.GetThreadId(runId), "The run's topic mapping must be dropped.");
            Assert.IsNull(fixture.ChannelMap.Get(runId), "The run's channel binding must be dropped.");
        }

        private sealed class Fixture
        {
            private readonly IOptions<InboxConsumerOptions> _options =
                Options.Create(new InboxConsumerOptions { ChannelId = "approvals" });

            public Fixture()
            {
                var services = new ServiceCollection();
                services.AddScoped<ICommsClient>(_ => Comms);
                Notifier = new OwnerRunCompletionNotifier(
                    services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                    TopicMap,
                    ChannelMap,
                    Bindings,
                    _options,
                    NullLogger<OwnerRunCompletionNotifier>.Instance);
            }

            public RecordingCommsClient Comms { get; } = new();

            public RunTopicMap TopicMap { get; } = new();

            public RunChannelMap ChannelMap { get; } = new();

            public InMemoryRunIndex Index { get; } = new(TimeProvider.System);

            public InMemoryRunBindingStore Bindings { get; } = new(TimeProvider.System);

            public OwnerRunCompletionNotifier Notifier { get; }

            public RunsController BuildController(string runId = RunId, TelegramStubRunFacade facade = null)
                => new(
                    facade ?? new TelegramStubRunFacade { NextRunId = runId },
                    new RunChannelBinder(
                        Comms,
                        TopicMap,
                        ChannelMap,
                        Notifier,
                        Index,
                        Bindings,
                        _options,
                        NullLogger<RunChannelBinder>.Instance));
        }
    }
}
