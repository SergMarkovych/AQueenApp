using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Comms.Dto;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#806: RunProgressReporter pings a Telegram-bound run's topic only when its
    // ledger advanced, reads the ledger through IRunFacade, and never lets a notify
    // failure escape. Ticks are driven directly via ReportOnceAsync (no timer, no sleep).
    [TestClass]
    public class RunProgressReporterTests
    {
        private const string RunId = "01ALPHA0000000000000000000";

        [TestMethod]
        public async Task ReportOnce_PostsOnlyWhenTheStepNumberAdvanced()
        {
            // Retrieve — a bound run in topic 333 with two ledger steps.
            var fixture = new Fixture();
            fixture.BindRun(RunId, threadId: 333);
            fixture.Facade.AppendStep(RunId, Step(1, ActionKind.ReadFile, "src/X.cs", VerificationStatus.Pass));
            fixture.Facade.AppendStep(RunId, Step(2, ActionKind.ReplaceInFile, "src/X.cs", VerificationStatus.Fail));
            var reporter = fixture.BuildReporter();

            // Capture — tick, tick again with no new step, then a third tick after step 3.
            await reporter.ReportOnceAsync(CancellationToken.None).ConfigureAwait(false);
            await reporter.ReportOnceAsync(CancellationToken.None).ConfigureAwait(false);
            var afterIdleTick = fixture.Comms.Notifications.Count;
            fixture.Facade.AppendStep(RunId, Step(3, ActionKind.RunTests, null, VerificationStatus.Pass));
            await reporter.ReportOnceAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — one ping per advance, in the run's topic and channel.
            Assert.AreEqual(1, afterIdleTick, "An unchanged ledger must not ping again.");
            Assert.AreEqual(2, fixture.Comms.Notifications.Count);
            var first = fixture.Comms.Notifications[0];
            Assert.AreEqual("step 2: replace_in_file src/X.cs - verification Fail", first.Text);
            Assert.AreEqual(333, first.MessageThreadId);
            Assert.AreEqual("approvals", first.ChannelId);
            Assert.AreEqual("step 3: run_tests - verification Pass", fixture.Comms.Notifications[1].Text);
        }

        [TestMethod]
        public async Task ReportOnce_RunWithoutTopic_PrefixesTheShortRunId()
        {
            // Retrieve
            var fixture = new Fixture();
            fixture.BindRun(RunId, threadId: null);
            fixture.Facade.AppendStep(RunId, Step(1, ActionKind.EditFile, "README.md", VerificationStatus.Partial));
            var reporter = fixture.BuildReporter();

            // Capture
            await reporter.ReportOnceAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            var ping = fixture.Comms.Notifications.Single();
            Assert.AreEqual("Run 01ALPHA0 step 1: edit_file README.md - verification Partial", ping.Text);
            Assert.IsNull(ping.MessageThreadId);
        }

        [TestMethod]
        public async Task ReportOnce_NotifyFailure_IsSwallowed_AndRetriedNextTick()
        {
            // Retrieve — Comms throws on the first notify only.
            var fixture = new Fixture(failFirstNotify: true);
            fixture.BindRun(RunId, threadId: 333);
            fixture.Facade.AppendStep(RunId, Step(1, ActionKind.ReadFile, "a.txt", VerificationStatus.Pass));
            var reporter = fixture.BuildReporter();

            // Capture — the failing tick must not throw; the next tick re-sends the step.
            await reporter.ReportOnceAsync(CancellationToken.None).ConfigureAwait(false);
            await reporter.ReportOnceAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, fixture.Comms.Notifications.Count, "The undelivered step must be retried once.");
            Assert.AreEqual("step 1: read_file a.txt - verification Pass", fixture.Comms.Notifications[0].Text);
        }

        [TestMethod]
        public async Task ReportOnce_RunWhoseChannelMappingWasCleared_IsSkipped()
        {
            // Retrieve — still in the active snapshot, but its completion already cleared
            // the channel/topic mappings (the run is effectively over).
            var fixture = new Fixture();
            fixture.BindRun(RunId, threadId: 333);
            fixture.ChannelMap.Remove(RunId);
            fixture.TopicMap.Remove(RunId);
            fixture.Facade.AppendStep(RunId, Step(1, ActionKind.ReadFile, "a.txt", VerificationStatus.Pass));
            var reporter = fixture.BuildReporter();

            // Capture
            await reporter.ReportOnceAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — no stray ping outside any topic, and the ledger was not even read.
            Assert.AreEqual(0, fixture.Comms.Notifications.Count, "A run with no channel mapping must not be pinged.");
            Assert.AreEqual(0, fixture.Facade.LedgerReads);
        }

        [TestMethod]
        public async Task Execute_IntervalZero_IsDisabled_AndNeverPosts()
        {
            // Retrieve — a bound run with a step, but progress pings switched off.
            var fixture = new Fixture(progressIntervalSeconds: 0);
            fixture.BindRun(RunId, threadId: 333);
            fixture.Facade.AppendStep(RunId, Step(1, ActionKind.ReadFile, "a.txt", VerificationStatus.Pass));
            var reporter = fixture.BuildReporter();

            // Capture
            // ExecuteAsync may run off the StartAsync call (.NET 10 BackgroundService), so
            // wait on ExecuteTask with a bound: an enabled loop would never complete.
            await reporter.StartAsync(CancellationToken.None).ConfigureAwait(false);
            var executeCompleted = await Task.WhenAny(reporter.ExecuteTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false)
                == reporter.ExecuteTask;
            await reporter.StopAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — the service returned on its own without reading or posting.
            Assert.IsTrue(executeCompleted, "Interval 0 must disable the reporter loop.");
            Assert.AreEqual(0, fixture.Facade.LedgerReads);
            Assert.AreEqual(0, fixture.Comms.Notifications.Count);
        }

        private static ExecutionLedgerEntry Step(int number, ActionKind kind, string path, VerificationStatus status)
            => new(
                Ulid.New(), Ulid.New(), Ulid.New(), Ulid.New(), number, "ide-ant",
                ObservedState: null,
                Interpretation: null,
                ChosenAction: new AgentAction(
                    kind,
                    path is null ? JsonSerializer.SerializeToElement(new { }) : JsonSerializer.SerializeToElement(new { path })),
                RejectedActions: [],
                ExpectedResult: null,
                ActualResult: null,
                VerificationResult: new Verification(status, "details", []),
                Confidence: 0.9m,
                Usage: null,
                StartedAt: DateTimeOffset.UtcNow,
                FinishedAt: DateTimeOffset.UtcNow);

        private sealed class Fixture
        {
            private readonly IOptions<InboxConsumerOptions> _options;
            private readonly ServiceProvider _provider;

            public Fixture(int progressIntervalSeconds = 60, bool failFirstNotify = false)
            {
                _options = Options.Create(new InboxConsumerOptions
                {
                    Enabled = true,
                    ChannelId = "approvals",
                    ProgressIntervalSeconds = progressIntervalSeconds,
                });
                Comms = new FlakyCommsClient(failFirstNotify);

                var services = new ServiceCollection();
                services.AddScoped<ICommsClient>(_ => Comms);
                services.AddScoped<IRunFacade>(_ => Facade);
                _provider = services.BuildServiceProvider();
                Notifier = new OwnerRunCompletionNotifier(
                    _provider.GetRequiredService<IServiceScopeFactory>(),
                    TopicMap,
                    ChannelMap,
                    new AQueen.App.Data.Runs.InMemoryRunBindingStore(TimeProvider.System),
                    _options,
                    NullLogger<OwnerRunCompletionNotifier>.Instance);
            }

            public FlakyCommsClient Comms { get; }

            public TelegramStubRunFacade Facade { get; } = new();

            public RunTopicMap TopicMap { get; } = new();

            public RunChannelMap ChannelMap { get; } = new();

            public OwnerRunCompletionNotifier Notifier { get; }

            public void BindRun(string runId, int? threadId)
            {
                Notifier.Register(runId, "do work");
                ChannelMap.Set(runId, "approvals");
                if (threadId is int tid)
                {
                    TopicMap.Set(runId, "approvals", tid);
                }
            }

            public RunProgressReporter BuildReporter()
            {
                var services = new ServiceCollection();
                services.AddScoped<ICommsClient>(_ => Comms);
                services.AddScoped<IRunFacade>(_ => Facade);
                services.AddSingleton<IRunCompletionNotifier>(Notifier);
                var provider = services.BuildServiceProvider();

                return new RunProgressReporter(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    TopicMap,
                    ChannelMap,
                    _options,
                    TimeProvider.System,
                    NullLogger<RunProgressReporter>.Instance);
            }
        }

        // Records notifications; optionally throws on the first one to prove a Comms
        // failure never escapes the reporter.
        private sealed class FlakyCommsClient(bool failFirstNotify) : ICommsClient
        {
            private bool _failNext = failFirstNotify;

            public List<NotifyMessage> Notifications { get; } = [];

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                if (_failNext)
                {
                    _failNext = false;
                    throw new HttpRequestException("Comms unreachable.");
                }

                Notifications.Add(msg);
                return Task.CompletedTask;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
                => throw new NotSupportedException();
        }
    }
}
