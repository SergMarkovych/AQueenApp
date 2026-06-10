using AQueen.App.BackgroundTasks;
using AQueen.Types.Configurations;
using Comms.Dto;
using Comms.Helper;
using Comms.Messages;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#455: the owner-feedback seam that reports a run's terminal outcome back to
    // the owner. Real DI scope factory (the notifier resolves ICommsClient lazily
    // per-notify), hand-rolled fake ICommsClient, content assertions on the
    // NotifyMessage. Only runs REGISTERED as owner-originated produce a notify.
    [TestClass]
    public class OwnerRunCompletionNotifierTests
    {
        [TestMethod]
        public async Task RegisteredRun_OnComplete_NotifiesOwner_WithStatus()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var notifier = Build(comms);
            notifier.Register("01ABCDEF2222GGGG", "make the failing tests pass");

            // Capture
            await notifier.NotifyCompletedAsync("01ABCDEF2222GGGG", "Succeeded", verdict: null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — the owner got a result naming the run and its terminal status,
            // routed to the configured channel.
            Assert.AreEqual(1, comms.Notifications.Count);
            var msg = comms.Notifications[0];
            Assert.IsTrue(msg.Text.Contains("finished"), "Result should announce the run finished.");
            Assert.IsTrue(msg.Text.Contains("Succeeded"), "Result should carry the terminal status.");
            Assert.AreEqual("owner", msg.ChannelId, "Result must route to the configured owner channel.");
        }

        [TestMethod]
        public async Task RegisteredRun_OnComplete_AppendsVerdict_WhenPresent()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var notifier = Build(comms);
            notifier.Register("01ABCDEF2222GGGG", "ship it");

            // Capture
            await notifier
                .NotifyCompletedAsync("01ABCDEF2222GGGG", "Failed", "criteria 2/3 unmet", CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — the short verdict rides along with the status.
            Assert.AreEqual(1, comms.Notifications.Count);
            Assert.IsTrue(comms.Notifications[0].Text.Contains("Failed"));
            Assert.IsTrue(comms.Notifications[0].Text.Contains("criteria 2/3 unmet"),
                "Result should append the verdict/summary when present.");
        }

        [TestMethod]
        public async Task UnregisteredRun_OnComplete_DoesNotNotify()
        {
            // Retrieve — an HTTP-started run is never registered with the notifier.
            var comms = new FakeCommsClient();
            var notifier = Build(comms);

            // Capture
            await notifier.NotifyCompletedAsync("http-run-id", "Succeeded", verdict: null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — no owner to notify, so nothing went out.
            Assert.AreEqual(0, comms.Notifications.Count,
                "A run that was never registered as owner-originated must not notify.");
        }

        [TestMethod]
        public async Task RegisteredRun_NotifiesOnce_ThenIsCleared()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var notifier = Build(comms);
            notifier.Register("01ABCDEF2222GGGG", "do work");

            // Capture — same run reported twice (e.g. a defensive double-call).
            await notifier.NotifyCompletedAsync("01ABCDEF2222GGGG", "Succeeded", null, CancellationToken.None)
                .ConfigureAwait(false);
            await notifier.NotifyCompletedAsync("01ABCDEF2222GGGG", "Succeeded", null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — announced exactly once; the second call is a no-op.
            Assert.AreEqual(1, comms.Notifications.Count, "A run should be announced exactly once.");
        }

        // AB#453: when a run with a forum topic completes, the notifier closes that
        // topic and drops the correlation so a later /answer can't be misrouted to it.
        [TestMethod]
        public async Task RegisteredRun_WithTopic_OnComplete_ClosesTopic_AndClearsMapping()
        {
            // Retrieve — a run with a known topic thread.
            var comms = new FakeCommsClient();
            var topicMap = new RunTopicMap();
            topicMap.Set("01ABCDEF2222GGGG", 5150);
            var notifier = Build(comms, topicMap);
            notifier.Register("01ABCDEF2222GGGG", "do work");

            // Capture
            await notifier.NotifyCompletedAsync("01ABCDEF2222GGGG", "Succeeded", null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — the topic was closed by its thread id, and both directions of the
            // mapping are gone.
            CollectionAssert.AreEqual(new[] { 5150 }, comms.ClosedThreadIds);
            Assert.IsNull(topicMap.GetThreadId("01ABCDEF2222GGGG"), "Forward mapping must be cleared.");
            Assert.IsNull(topicMap.GetRunId(5150), "Reverse mapping must be cleared.");
        }

        private static OwnerRunCompletionNotifier Build(ICommsClient comms, IRunTopicMap topicMap = null)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            var provider = services.BuildServiceProvider();

            return new OwnerRunCompletionNotifier(
                provider.GetRequiredService<IServiceScopeFactory>(),
                topicMap ?? new RunTopicMap(),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<OwnerRunCompletionNotifier>.Instance);
        }

        // Minimal ICommsClient fake: captures Notify + CloseTopic calls; poll/ask/create
        // are unused here.
        private sealed class FakeCommsClient : ICommsClient
        {
            public List<NotifyMessage> Notifications { get; } = [];

            public List<int> ClosedThreadIds { get; } = [];

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => throw new NotSupportedException("The completion notifier never polls.");

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                Notifications.Add(msg);
                return Task.CompletedTask;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException("The completion notifier never asks for approval.");

            public Task<Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException("The completion notifier never creates topics.");

            public Task<Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
            {
                ClosedThreadIds.Add(messageThreadId);
                return Task.FromResult(Result.Ok());
            }
        }
    }
}
