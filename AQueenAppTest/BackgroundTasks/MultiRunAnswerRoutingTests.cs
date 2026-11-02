using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Run;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Configurations;
using Comms.Dto;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#453 END-TO-END: the in-process complement to the live Telegram smoke. Two
    // runs park concurrently on the REAL RunInputAwaiter; two /answer messages carrying
    // distinct topic thread ids are fed through the REAL CommsInboxConsumer.HandleAnswer
    // 3-tier resolve and the REAL RunTopicMap. A wrong route would never resolve a
    // parked TCS, so the awaiting task would time out — proving correct tier-1 routing
    // by the fact that BOTH parked tasks complete with their own answer, concurrently,
    // with no single-awaiter fallback.
    [TestClass]
    public class MultiRunAnswerRoutingTests
    {
        private const string RunIdA = "AQUEEN-RUN-ALPHA";
        private const string RunIdB = "AQUEEN-RUN-BETA";
        private const int ThreadIdA = 100;
        private const int ThreadIdB = 200;

        [TestMethod]
        public async Task TwoConcurrentRuns_ThreadedAnswers_RouteToCorrectRun_ViaRealAwaiterAndTopicMap()
        {
            // Retrieve — REAL topic map + REAL awaiter shared across both seams. The
            // awaiter sends its questions through awaiterComms; the consumer polls its
            // inbound answers from consumerComms. Both resolve their own scoped
            // ICommsClient, mirroring production lifetimes.
            var topicMap = new RunTopicMap();
            var awaiterComms = new QuestionSinkCommsClient();
            var awaiter = BuildAwaiter(awaiterComms, topicMap);

            // Mirror HandleGoalAsync after CreateTopicAsync: map each run to its topic
            // BEFORE parking, so the question threads into the topic and the inbound
            // thread id can chain thread -> run -> awaiter.
            topicMap.Set(RunIdA, "owner", ThreadIdA);
            topicMap.Set(RunIdB, "owner", ThreadIdB);

            // Capture — park BOTH runs as background tasks (do not await yet). Each parks
            // on the real TCS and sends its question.
            var awaitTimeout = TimeSpan.FromSeconds(30);
            var awaitingA = awaiter.AwaitAnswerAsync(RunIdA, "Which env for A?", awaitTimeout, CancellationToken.None);
            var awaitingB = awaiter.AwaitAnswerAsync(RunIdB, "Which env for B?", awaitTimeout, CancellationToken.None);

            // Both genuinely parked: each must have sent its question before answers arrive,
            // so the single-awaiter fallback would see TWO awaiting runs (and refuse to guess).
            await WaitUntilAsync(() => awaiterComms.Questions.Count == 2).ConfigureAwait(false);
            Assert.IsFalse(awaitingA.IsCompleted, "Run A must still be parked before its answer arrives.");
            Assert.IsFalse(awaitingB.IsCompleted, "Run B must still be parked before its answer arrives.");

            // Drive the REAL consumer's poll loop with two threaded Answer messages. The
            // consumer resolves the SAME real awaiter + real topic map from DI per scope.
            var consumerComms = new InboxPollCommsClient(
                Poll("c1",
                    AnswerInTopic(runKey: "owner-conv", text: "answer-A", messageThreadId: ThreadIdA),
                    AnswerInTopic(runKey: "owner-conv", text: "answer-B", messageThreadId: ThreadIdB)),
                Poll("c1"));
            var consumer = BuildConsumer(consumerComms, awaiter, topicMap);
            await consumer.PollLoopAsync(string.Empty, consumerComms.DrainToken).ConfigureAwait(false);

            // Assert — each threaded answer resolved its OWN run, concurrently, within the
            // bounded timeout. A mis-route would leave a parked task unresolved -> timeout.
            var answerA = await awaitingA.ConfigureAwait(false);
            var answerB = await awaitingB.ConfigureAwait(false);

            Assert.AreEqual("answer-A", answerA, "Thread 100 must resolve run ALPHA via tier-1 topic routing.");
            Assert.AreEqual("answer-B", answerB, "Thread 200 must resolve run BETA via tier-1 topic routing.");
        }

        // Real ServiceScopeFactory so the awaiter's per-send scoped ICommsClient resolve
        // is exercised (matches RunInputAwaiterTests.Build).
        private static IRunInputAwaiter BuildAwaiter(ICommsClient comms, IRunTopicMap topicMap)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            var provider = services.BuildServiceProvider();

            return new RunInputAwaiter(
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                topicMap,
                new RunChannelMap(),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<RunInputAwaiter>.Instance);
        }

        // The consumer resolves IRunInputAwaiter + IRunTopicMap from DI; register the REAL
        // shared instances so HandleAnswer resolves the genuinely-parked awaiter (a wrong
        // route would fail to complete the parked TCS), not a fake that always returns true.
        private static CommsInboxConsumer BuildConsumer(
            InboxPollCommsClient comms,
            IRunInputAwaiter awaiter,
            IRunTopicMap topicMap)
        {
            var services = new ServiceCollection();
            services.AddScoped<ICommsClient>(_ => comms);
            services.AddScoped<IInboxRunStarter>(_ => new UnusedRunStarter());
            services.AddScoped<IRunFacade>(_ => new UnusedRunFacade());
            services.AddSingleton(awaiter);
            services.AddSingleton<IRunCompletionNotifier>(new UnusedCompletionNotifier());
            services.AddSingleton(topicMap);
            services.AddSingleton<IRunChannelMap>(new RunChannelMap());
            services.AddSingleton<IRunPauseService>(AQueen.Tests.TestBase.PauseServices.For(new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System)));
            services.AddSingleton<AQueen.App.Data.Runs.IInboxReceiptStore>(new AQueen.App.Data.Runs.InMemoryInboxReceiptStore(TimeProvider.System));
            var provider = services.BuildServiceProvider();

            return new CommsInboxConsumer(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<CommsInboxConsumer>.Instance);
        }

        private static InboundMessage AnswerInTopic(string runKey, string text, int messageThreadId)
            => new()
            {
                RunId = runKey,
                Kind = InboundKind.Answer,
                Text = text,
                MessageThreadId = messageThreadId,
                ReceivedAtUtc = DateTimeOffset.UtcNow,
            };

        private static InboxPollResult Poll(string nextCursor, params InboundMessage[] messages)
            => new() { Messages = messages, NextCursor = nextCursor };

        private static async Task WaitUntilAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!predicate() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5).ConfigureAwait(false);
            }

            Assert.IsTrue(predicate(), "Condition was not met within the wait budget.");
        }

        // Records the questions the awaiter sends; never polls. Mirrors the awaiter-side
        // fake in RunInputAwaiterTests.
        private sealed class QuestionSinkCommsClient : ICommsClient
        {
            public List<NotifyMessage> Questions { get; } = [];

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                lock (Questions)
                {
                    Questions.Add(msg);
                }

                return Task.CompletedTask;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never asks for approval.");

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never polls.");

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never polls.");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never creates topics.");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never creates topics.");

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never closes topics.");

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never closes topics.");
        }

        // Serves scripted inbound polls in order, then drains so PollLoopAsync exits
        // deterministically. Mirrors the consumer-side fake in CommsInboxConsumerTests.
        private sealed class InboxPollCommsClient : ICommsClient
        {
            private readonly Queue<InboxPollResult> _scripted;
            private readonly CancellationTokenSource _drain = new();

            public InboxPollCommsClient(params InboxPollResult[] polls)
                => _scripted = new Queue<InboxPollResult>(polls);

            public CancellationToken DrainToken => _drain.Token;

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
            {
                if (_scripted.Count == 0)
                {
                    _drain.Cancel();
                    return Task.FromResult(new InboxPollResult { Messages = [], NextCursor = after });
                }

                return Task.FromResult(_scripted.Dequeue());
            }

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => PollInboxAsync(after, ct);

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct) => Task.CompletedTask;

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException("The consumer never asks for approval.");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException("No topics created in the answer path.");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException("No topics created in the answer path.");

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => throw new NotSupportedException("No topics closed in the answer path.");

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
                => throw new NotSupportedException("No topics closed in the answer path.");
        }

        // The Answer path never starts runs, looks up status, or notifies completion;
        // these throw so an accidental call surfaces instead of passing silently.
        private sealed class UnusedRunStarter : IInboxRunStarter
        {
            public Task<Result<string>> StartAsync(string goal, string workingDir, string channelId, Guid? inboxMessageId, CancellationToken ct)
                => throw new NotSupportedException("The answer path never starts a run.");
        }

        private sealed class UnusedRunFacade : IRunFacade
        {
            public Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request, AQueen.Types.Enums.RunSource source = AQueen.Types.Enums.RunSource.Api, Guid? inboxMessageId = null, string idempotencyKey = null)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<RunMessage>> GetRunByIdempotencyKeyAsync(string idempotencyKey)
                => throw new NotSupportedException("Unused here.");

            public Task<Result<RunMessage>> GetRunAsync(string runId)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync(string projectId = null, bool activeOnly = false, AQueen.Types.Acceptance.AcceptanceVerdict? verdict = null)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<string> GetChannelIdAsync(string runId)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<IReadOnlyList<AQueen.Types.Ledger.ExecutionLedgerEntry>>> GetLedgerAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<RunAcceptedMessage>> CancelAsync(string runId)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result> AnswerAsync(string runId, string answer)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<RunContractMessage>> GetContractAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<RunAcceptanceMessage>> GetAcceptanceAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<RunAgentsMessage>> GetAgentsAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<AQueen.Types.Ledger.FeatureProofRecord>> GetFeatureProofAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused here.");

            public Task<Result<RunDiffMessage>> GetDiffAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused in the answer path.");

            public Task<Result<RunProgressMessage>> GetProgressAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused in the answer path.");
        }

        private sealed class UnusedCompletionNotifier : IRunCompletionNotifier
        {
            public void Register(string aqueenRunId, string goal)
                => throw new NotSupportedException("The answer path never registers a run.");

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
                => throw new NotSupportedException("The answer path never notifies completion.");
        }
    }
}
