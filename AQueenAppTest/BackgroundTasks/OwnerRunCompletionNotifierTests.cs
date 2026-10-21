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
            topicMap.Set("01ABCDEF2222GGGG", "owner", 5150);
            var notifier = Build(comms, topicMap);
            notifier.Register("01ABCDEF2222GGGG", "do work");

            // Capture
            await notifier.NotifyCompletedAsync("01ABCDEF2222GGGG", "Succeeded", null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — the topic was closed by its thread id, and both directions of the
            // mapping are gone.
            CollectionAssert.AreEqual(new[] { 5150 }, comms.ClosedThreadIds);
            Assert.IsNull(topicMap.GetThreadId("01ABCDEF2222GGGG"), "Forward mapping must be cleared.");
            Assert.IsNull(topicMap.GetRunId("owner", 5150), "Reverse mapping must be cleared.");
        }

        // AB#729: a run bound to a channel reports its completion AND closes its topic on
        // that channel — not the configured fallback. An unmapped run still uses the
        // fallback (covered by the other tests above, which use a default channel map).
        [TestMethod]
        public async Task RegisteredRun_BoundToChannel_NotifiesAndClosesOnThatChannel()
        {
            // Retrieve — a run with a topic AND a channel binding.
            var comms = new FakeCommsClient();
            var topicMap = new RunTopicMap();
            topicMap.Set("01ABCDEF2222GGGG", "comms", 9001);
            var channelMap = new RunChannelMap();
            channelMap.Set("01ABCDEF2222GGGG", "comms");
            var notifier = Build(comms, topicMap, channelMap);
            notifier.Register("01ABCDEF2222GGGG", "do work");

            // Capture
            await notifier.NotifyCompletedAsync("01ABCDEF2222GGGG", "Succeeded", null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert — result + topic-close both routed to the run's channel, and the
            // channel binding is dropped at the terminal seam.
            Assert.AreEqual("comms", comms.Notifications[0].ChannelId, "Result must route to the run's channel.");
            CollectionAssert.AreEqual(new[] { "comms" }, comms.ClosedChannelIds);
            Assert.IsNull(channelMap.Get("01ABCDEF2222GGGG"), "The channel binding must be cleared at completion.");
        }

        // ADR-0021: a failure to record the delivered notice must not skip the topic
        // close or leave the run in the maps.
        [TestMethod]
        public async Task MarkNotifiedThrows_StillClosesTheTopic_AndClearsTheMaps()
        {
            // Arrange
            var comms = new FakeCommsClient();
            var topicMap = new RunTopicMap();
            topicMap.Set("01ABCDEF2222GGGG", "comms", 9001);
            var channelMap = new RunChannelMap();
            channelMap.Set("01ABCDEF2222GGGG", "comms");
            var store = new ThrowingMarkStore();
            store.Bind("01ABCDEF2222GGGG", "comms");
            var notifier = Build(comms, topicMap, channelMap, store);
            notifier.Register("01ABCDEF2222GGGG", "do work");

            // Act
            await notifier.NotifyCompletedAsync("01ABCDEF2222GGGG", "Succeeded", null, CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, comms.Notifications.Count);
            CollectionAssert.AreEqual(new[] { 9001 }, comms.ClosedThreadIds);
            Assert.IsNull(topicMap.GetThreadId("01ABCDEF2222GGGG"));
            Assert.IsNull(channelMap.Get("01ABCDEF2222GGGG"));
            Assert.IsNotNull(store.Get("01ABCDEF2222GGGG").TopicClosedAt);
        }

        private static OwnerRunCompletionNotifier Build(
            ICommsClient comms, IRunTopicMap topicMap = null, IRunChannelMap channelMap = null, AQueen.App.Data.Runs.IRunBindingStore store = null)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            var provider = services.BuildServiceProvider();

            return new OwnerRunCompletionNotifier(
                provider.GetRequiredService<IServiceScopeFactory>(),
                topicMap ?? new RunTopicMap(),
                channelMap ?? new RunChannelMap(),
                store ?? new AQueen.App.Data.Runs.InMemoryRunBindingStore(TimeProvider.System),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<OwnerRunCompletionNotifier>.Instance);
        }

        // Delegates to the in-memory store but fails to record a delivered notice.
        private sealed class ThrowingMarkStore : AQueen.App.Data.Runs.IRunBindingStore
        {
            private readonly AQueen.App.Data.Runs.InMemoryRunBindingStore _inner = new(TimeProvider.System);

            public void Bind(string runId, string channelId) => _inner.Bind(runId, channelId);

            public void SetTopic(string runId, int threadId) => _inner.SetTopic(runId, threadId);

            public bool MarkCompletionNotified(string runId) => throw new InvalidOperationException("Simulated database failure.");

            public void MarkTopicClosed(string runId) => _inner.MarkTopicClosed(runId);

            public void MarkPauseNotified(string runId) => _inner.MarkPauseNotified(runId);

            public AQueen.App.Data.Runs.RunBinding Get(string runId) => _inner.Get(runId);

            public IReadOnlyList<AQueen.App.Data.Runs.RunBinding> GetAwaitingCompletionNotice() => _inner.GetAwaitingCompletionNotice();
        }

        // Minimal ICommsClient fake: captures Notify + CloseTopic calls; poll/ask/create
        // are unused here.
        private sealed class FakeCommsClient : ICommsClient
        {
            public List<NotifyMessage> Notifications { get; } = [];

            public List<int> ClosedThreadIds { get; } = [];

            public List<string> ClosedChannelIds { get; } = [];

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => throw new NotSupportedException("The completion notifier never polls.");

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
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

            public Task<Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The completion notifier never creates topics.");

            public Task<Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => CloseTopicAsync(messageThreadId, null, ct);

            // AB#728: the notifier closes the topic in the run's channel; capture it so a
            // routing test can assert the close landed in the right channel.
            public Task<Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
            {
                ClosedThreadIds.Add(messageThreadId);
                ClosedChannelIds.Add(channelId);
                return Task.FromResult(Result.Ok());
            }
        }
    }
}
