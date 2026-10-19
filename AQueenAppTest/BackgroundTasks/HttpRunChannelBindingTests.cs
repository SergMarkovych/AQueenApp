using AQueen.App.BackgroundTasks;
using AQueen.App.Controllers;
using AQueen.Dto;
using AQueen.Types.Configurations;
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
    // ChannelId the run is unbound, as before. Real binder, maps and notifier; the
    // facade and Comms are hand-rolled doubles.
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

        private sealed class Fixture
        {
            private readonly IOptions<InboxConsumerOptions> _options =
                Options.Create(new InboxConsumerOptions { ChannelId = "approvals" });

            public Fixture()
                => Notifier = new OwnerRunCompletionNotifier(
                    new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                    TopicMap,
                    ChannelMap,
                    _options,
                    NullLogger<OwnerRunCompletionNotifier>.Instance);

            public RecordingCommsClient Comms { get; } = new();

            public RunTopicMap TopicMap { get; } = new();

            public RunChannelMap ChannelMap { get; } = new();

            public OwnerRunCompletionNotifier Notifier { get; }

            public RunsController BuildController()
                => new(
                    new TelegramStubRunFacade { NextRunId = RunId },
                    new RunChannelBinder(
                        Comms,
                        TopicMap,
                        ChannelMap,
                        Notifier,
                        _options,
                        NullLogger<RunChannelBinder>.Instance));
        }
    }
}
