using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.Types.Configurations;
using Comms.Helper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#857: the Comms half of binding a run started over HTTP (topic, start ack) runs off
    // the request path. One slow Comms call must not hold every later run's announcement,
    // and a run that already ended by the time its announcement runs gets its completion
    // notice only — no topic, no "Started" ack after "finished".
    [TestClass]
    public class RunAnnouncementServiceTests
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

        private readonly IOptions<InboxConsumerOptions> _options = Options.Create(new InboxConsumerOptions { ChannelId = "approvals" });
        private readonly RecordingCommsClient _comms = new();
        private readonly RunTopicMap _topicMap = new();
        private readonly RunChannelMap _channelMap = new();
        private readonly InMemoryRunIndex _index = new(TimeProvider.System);
        private readonly InMemoryRunBindingStore _bindings = new(TimeProvider.System);
        private OwnerRunCompletionNotifier _notifier;
        private ServiceProvider _provider;

        [TestInitialize]
        public void Setup()
        {
            var services = new ServiceCollection();
            services.AddScoped<ICommsClient>(_ => _comms);
            services.AddScoped<IRunChannelBinder>(_ => Binder());
            _provider = services.BuildServiceProvider();
            _notifier = new OwnerRunCompletionNotifier(
                _provider.GetRequiredService<IServiceScopeFactory>(), _topicMap, _channelMap, _bindings, _options, NullLogger<OwnerRunCompletionNotifier>.Instance);
        }

        [TestCleanup]
        public void Cleanup() => _provider?.Dispose();

        [TestMethod]
        public async Task OneHungTopicCreate_DoesNotHoldTheNextRunsAnnouncement()
        {
            // Arrange — run 1's topic create never answers (until its 10 s bound).
            var first = _index.Register("first", "wd").RunId;
            var second = _index.Register("second", "wd").RunId;
            _comms.HangTopicForRunId = first;
            var queue = new RunAnnouncementQueue();
            using var service = new RunAnnouncementService(queue, _provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunAnnouncementService>.Instance);
            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);

            try
            {
                // Act
                queue.Enqueue(new RunAnnouncement(first, "first", "approvals"));
                queue.Enqueue(new RunAnnouncement(second, "second", "approvals"));
                var announced = await WaitUntilAsync(() => TopicRunIds().Contains(second)).ConfigureAwait(false);

                // Assert
                Assert.IsTrue(announced, "run 2's topic must not wait behind run 1's hung topic create");
                CollectionAssert.DoesNotContain(TopicRunIds(), first);
            }
            finally
            {
                await service.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        [TestMethod]
        public async Task RunEndedBeforeItsAnnouncement_GetsItsResultOnly_NoTopicAndNoStartAck()
        {
            // Arrange — recorded at start, then the executor failed it before the
            // announcement ran (its own completion notify already went out, or not).
            var runId = _index.Register("make the build green", "wd").RunId;
            var binder = Binder();
            binder.Record(runId, "make the build green", "approvals");
            _index.Fail(runId, "build exploded", AQueen.Types.Enums.RunStopReason.Error);

            // Act
            await binder.AnnounceAsync(runId, "make the build green", "approvals", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, TopicRunIds().Count, "a finished run must not get a topic");
            Assert.IsFalse(_comms.Notifications.Exists(n => n.Text.Contains("Started run", StringComparison.Ordinal)),
                "a finished run must not be acked as started");
            var notice = _comms.Notifications.Single(n => n.Text.Contains("finished", StringComparison.Ordinal));
            StringAssert.Contains(notice.Text, "finished: Failed - build exploded");
            CollectionAssert.DoesNotContain(_notifier.GetRegisteredRunIds().ToList(), runId);
            Assert.IsNull(_channelMap.Get(runId));
        }

        private RunChannelBinder Binder()
            => new(_comms, _topicMap, _channelMap, _notifier, _index, _bindings, _options, NullLogger<RunChannelBinder>.Instance);

        private List<string> TopicRunIds()
        {
            lock (_comms.CreatedTopics)
            {
                return _comms.CreatedTopics.Select(t => t.RunId).ToList();
            }
        }

        private static async Task<bool> WaitUntilAsync(Func<bool> condition)
        {
            var until = DateTime.UtcNow + Deadline;
            while (!condition())
            {
                if (DateTime.UtcNow > until)
                {
                    return false;
                }

                await Task.Delay(20).ConfigureAwait(false);
            }

            return true;
        }
    }
}
