using System.Collections.Concurrent;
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
    // AB#365: the Comms inbox consumer long-polls the owner->AQueen inbox and
    // drives runs from Telegram messages. Real DI scope factory, no mocking
    // frameworks: a hand-rolled fake ICommsClient feeds queued inbox results then
    // empties, and a fake IInboxRunStarter records started goals + hands back a
    // cancellable run handle so stop is observable.
    [TestClass]
    public class CommsInboxConsumerTests
    {
        [TestMethod]
        public async Task GoalMessage_StartsRunThroughSeam()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("run-1", "make the tests pass")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the goal text reached the engine seam.
            Assert.AreEqual(1, starter.StartedGoals.Count);
            Assert.AreEqual("make the tests pass", starter.StartedGoals[0]);
        }

        [TestMethod]
        public async Task ControlStop_CancelsTheStartedRun()
        {
            // Retrieve — same run key for the goal and the stop control.
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("run-1", "do work")),
                Poll(NextCursor: "c2", Control("run-1", "stop")),
                Poll(NextCursor: "c2"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the token the starter received for run-1 was cancelled.
            Assert.AreEqual(1, starter.IssuedTokens.Count);
            Assert.IsTrue(starter.IssuedTokens[0].IsCancellationRequested,
                "Control stop should cancel the run's token.");
            // And the owner got a stop confirmation.
            Assert.IsTrue(comms.Notifications.Exists(n => n.Text.Contains("stopped")),
                "Owner should be notified the run stopped.");
        }

        // AB#502: a stop control must cancel the EXECUTOR's per-run token (the one the
        // registry hands the run), keyed by the AQueen run id — not just free the
        // consumer's bookkeeping handle.
        [TestMethod]
        public async Task ControlStop_CancelsRegistryTokenForAQueenRunId()
        {
            // Retrieve — a real registry; pre-register the run the way the executor does.
            var starter = new RecordingRunStarter();
            var registry = new RunCancellationRegistry();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("run-1", "do work")),
                Poll(NextCursor: "c2", Control("run-1", "stop")),
                Poll(NextCursor: "c2"));
            var consumer = Build(comms, starter, cancellation: registry);

            // The executor registers the run under its AQueen id before running the
            // queen; mimic that so the consumer's Cancel has a token to fire. The goal
            // poll runs first and assigns LastReturnedRunId, but registration must
            // exist before the stop poll — register against the id the starter mints.
            var runToken = registry.Register("AQUEEN-RUN-1", CancellationToken.None);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the executor-side token for the AQueen run id was cancelled.
            Assert.AreEqual("AQUEEN-RUN-1", starter.LastReturnedRunId);
            Assert.IsTrue(runToken.IsCancellationRequested,
                "Control stop must cancel the executor's per-run token via the registry.");
        }

        [TestMethod]
        public async Task CursorAdvances_AcrossPolls()
        {
            // Retrieve — three polls, each returning a distinct NextCursor.
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "cursor-A"),
                Poll(NextCursor: "cursor-B"),
                Poll(NextCursor: "cursor-C"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — each poll fed the previous NextCursor back as `after`.
            // Poll 1 starts at empty; polls 2..4 carry the prior NextCursor. The
            // 4th poll (script exhausted) carries the last cursor then drains.
            CollectionAssert.AreEqual(
                new[] { string.Empty, "cursor-A", "cursor-B", "cursor-C" },
                comms.SeenCursors);
        }

        [TestMethod]
        public async Task ControlStatus_PostsStatusBackToOwner()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("run-1", "do work")),
                Poll(NextCursor: "c2", Control("run-1", "status")),
                Poll(NextCursor: "c2"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — a status reply naming the started AQueen run id went out.
            var startedRunId = starter.LastReturnedRunId;
            Assert.IsTrue(comms.Notifications.Exists(n => n.Text.Contains(startedRunId)),
                "Status should report the AQueen run id back to the owner.");
        }

        [TestMethod]
        public async Task AnswerMessage_ResolvesTheAwaitingRun()
        {
            // Retrieve — a recording awaiter so TryResolve is observable.
            var starter = new RecordingRunStarter();
            var awaiter = new RecordingInputAwaiter();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Answer("run-1", "use the staging env")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter, awaiter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the Answer was routed to TryResolve with the run key + text.
            Assert.AreEqual(1, awaiter.Resolved.Count);
            Assert.AreEqual("run-1", awaiter.Resolved[0].RunId);
            Assert.AreEqual("use the staging env", awaiter.Resolved[0].Answer);
        }

        [TestMethod]
        public async Task AnswerMessage_NonMatchingRunId_ResolvesViaSingleAwaiterFallback()
        {
            // Retrieve — keyed TryResolve reports no match (mirrors AskOwner's one-way
            // question: the inbound /answer's RunId doesn't match the awaiting run),
            // so the consumer must fall back to the single-awaiter path.
            var starter = new RecordingRunStarter();
            var awaiter = new RecordingInputAwaiter(keyedResolves: false);
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Answer("fresh-thread-id", "use the staging env")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter, awaiter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — keyed resolve was tried first, then the fallback resolved with
            // the answer text.
            Assert.AreEqual(1, awaiter.Resolved.Count);
            Assert.AreEqual("fresh-thread-id", awaiter.Resolved[0].RunId);
            Assert.AreEqual(1, awaiter.SingleResolved.Count);
            Assert.AreEqual("use the staging env", awaiter.SingleResolved[0]);
        }

        // AB#455: a goal-start ACKs the owner that the run began, carrying a slice
        // of the goal text — so a goal that never triggers an AskOwner question no
        // longer leaves the owner in silence.
        [TestMethod]
        public async Task GoalMessage_AcksOwner_WithGoalText()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("run-1", "make the failing build green")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — an ack went to the owner naming the goal it started on.
            var ack = comms.Notifications.Find(n => n.Text.Contains("Started run"));
            Assert.IsNotNull(ack, "Owner should be acked that the run started.");
            Assert.IsTrue(ack.Text.Contains("make the failing build green"),
                "The ack should carry the goal text.");
            Assert.AreEqual("owner", ack.ChannelId, "The ack must route to the configured owner channel.");
        }

        // AB#455: every owner-originated goal-start registers its AQueen run id with
        // the completion notifier so RunExecutionService reports the result later.
        [TestMethod]
        public async Task GoalMessage_RegistersRunForCompletionNotice()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var notifier = new RecordingRunCompletionNotifier();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("run-1", "ship the feature")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter, notifier: notifier);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the started AQueen run id + goal were registered for follow-up.
            Assert.AreEqual(1, notifier.Registered.Count);
            Assert.AreEqual(starter.LastReturnedRunId, notifier.Registered[0].RunId);
            Assert.AreEqual("ship the feature", notifier.Registered[0].Goal);
        }

        // AB#453: a goal start creates a per-run Telegram forum topic, keyed by the
        // AQueen run id (the same id the awaiter parks on), and stores the mapping so a
        // later /answer carrying that topic's thread id routes to this run.
        [TestMethod]
        public async Task GoalMessage_CreatesTopic_AndStoresMappingByAQueenRunId()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var topicMap = new RunTopicMap();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("owner-conv", "make the tests pass")),
                Poll(NextCursor: "c1"))
            { ForcedThreadId = 777 };
            var consumer = Build(comms, starter, topicMap: topicMap);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the topic was created for the AQueen run id, and the map resolves
            // both directions to that run (NOT the owner's conversation key).
            Assert.AreEqual(1, comms.CreatedTopics.Count);
            Assert.AreEqual(starter.LastReturnedRunId, comms.CreatedTopics[0].RunId,
                "The topic must be keyed by the AQueen run id the awaiter parks on.");
            Assert.AreEqual(777, topicMap.GetThreadId(starter.LastReturnedRunId));
            Assert.AreEqual(starter.LastReturnedRunId, topicMap.GetRunId(777));
        }

        // AB#453: a topic-create failure must not break the run — it degrades to the
        // single-awaiter fallback. The run still starts and the owner is still acked.
        [TestMethod]
        public async Task GoalMessage_TopicCreateFailure_StillStartsRun()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var topicMap = new RunTopicMap();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("owner-conv", "ship it")),
                Poll(NextCursor: "c1"))
            { FailTopicCreate = true };
            var consumer = Build(comms, starter, topicMap: topicMap);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the run started (goal reached the seam) and no mapping was stored,
            // but the failure did not throw or abort the goal.
            Assert.AreEqual(1, starter.StartedGoals.Count, "The run must start despite the topic failure.");
            Assert.IsNull(topicMap.GetThreadId(starter.LastReturnedRunId), "No mapping should be stored on failure.");
            Assert.IsTrue(comms.Notifications.Exists(n => n.Text.Contains("Started run")),
                "The owner should still be acked the run started.");
        }

        // AB#453 KEYSTONE: two runs awaiting input concurrently. An /answer carrying a
        // topic thread id routes to the CORRECT run by that thread, which the old
        // single-awaiter fallback could not do (it refuses to guess among multiple).
        [TestMethod]
        public async Task HandleAnswer_TwoAwaitingRuns_TopicThreadRoutesToCorrectRun()
        {
            // Retrieve — two runs mapped to distinct topics; a recording awaiter records
            // which run id the keyed resolve targeted.
            var starter = new RecordingRunStarter();
            var awaiter = new RecordingInputAwaiter();
            var topicMap = new RunTopicMap();
            topicMap.Set("AQUEEN-RUN-ALPHA", 111);
            topicMap.Set("AQUEEN-RUN-BETA", 222);
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", AnswerInTopic("owner-conv", "beta's answer", messageThreadId: 222)),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter, awaiter, topicMap: topicMap);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the answer resolved BETA (thread 222), not ALPHA, and never fell
            // back to the ambiguous single-awaiter path.
            Assert.AreEqual(1, awaiter.Resolved.Count);
            Assert.AreEqual("AQUEEN-RUN-BETA", awaiter.Resolved[0].RunId,
                "The topic thread must pin the answer to the run owning that thread.");
            Assert.AreEqual("beta's answer", awaiter.Resolved[0].Answer);
            Assert.AreEqual(0, awaiter.SingleResolved.Count, "Tier-1 topic routing must not fall through to single-awaiter.");
        }

        // AB#453: with no topic thread on the inbound answer, tier-2 direct RunId match
        // still resolves (back-compat / non-topic correlation).
        [TestMethod]
        public async Task HandleAnswer_NoThread_DirectRunIdMatch_ResolvesViaTier2()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var awaiter = new RecordingInputAwaiter();
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Answer("AQUEEN-RUN-X", "x answer")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter, awaiter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — keyed resolve was tried with the inbound RunId and succeeded; no
            // single-awaiter fallback.
            Assert.AreEqual(1, awaiter.Resolved.Count);
            Assert.AreEqual("AQUEEN-RUN-X", awaiter.Resolved[0].RunId);
            Assert.AreEqual(0, awaiter.SingleResolved.Count);
        }

        // AB#453: neither a topic thread nor a matching RunId — tier-3 single-awaiter
        // fallback resolves the lone awaiting run.
        [TestMethod]
        public async Task HandleAnswer_NoThread_NoRunIdMatch_FallsBackToSingleAwaiter_Tier3()
        {
            // Retrieve — keyed resolve reports no match so the fallback must run.
            var starter = new RecordingRunStarter();
            var awaiter = new RecordingInputAwaiter(keyedResolves: false);
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Answer("owner-conv", "lone answer")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter, awaiter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — keyed resolve was tried (tier 2) then the single-awaiter fallback
            // resolved with the answer text (tier 3).
            Assert.AreEqual(1, awaiter.Resolved.Count);
            Assert.AreEqual(1, awaiter.SingleResolved.Count);
            Assert.AreEqual("lone answer", awaiter.SingleResolved[0]);
        }

        // Builds the consumer over a real ServiceScopeFactory so the per-message
        // scope-resolve path (mirroring RunExecutionService) is exercised, not
        // bypassed.
        private static CommsInboxConsumer Build(
            ICommsClient comms,
            IInboxRunStarter starter,
            IRunInputAwaiter awaiter = null,
            IRunCompletionNotifier notifier = null,
            IRunTopicMap topicMap = null,
            IRunCancellationRegistry cancellation = null)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            services.AddScoped(_ => starter);
            services.AddScoped<IRunFacade>(_ => new StubRunFacade());
            services.AddSingleton<IRunInputAwaiter>(awaiter ?? new RecordingInputAwaiter());
            services.AddSingleton(notifier ?? new RecordingRunCompletionNotifier());
            services.AddSingleton<IRunTopicMap>(topicMap ?? new RunTopicMap());
            services.AddSingleton(cancellation ?? new RunCancellationRegistry());
            var provider = services.BuildServiceProvider();

            return new CommsInboxConsumer(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<CommsInboxConsumer>.Instance);
        }

        // Cancels the loop as soon as the fake runs out of scripted polls, so
        // PollLoopAsync returns deterministically without a timeout.
        private static CancellationToken Stop(FakeCommsClient comms) => comms.DrainToken;

        private static InboundMessage Goal(string runKey, string text)
            => new() { RunId = runKey, Kind = InboundKind.Goal, Text = text, ReceivedAtUtc = DateTimeOffset.UtcNow };

        private static InboundMessage Control(string runKey, string text)
            => new() { RunId = runKey, Kind = InboundKind.Control, Text = text, ReceivedAtUtc = DateTimeOffset.UtcNow };

        private static InboundMessage Answer(string runKey, string text)
            => new() { RunId = runKey, Kind = InboundKind.Answer, Text = text, ReceivedAtUtc = DateTimeOffset.UtcNow };

        private static InboundMessage AnswerInTopic(string runKey, string text, int messageThreadId)
            => new()
            {
                RunId = runKey,
                Kind = InboundKind.Answer,
                Text = text,
                MessageThreadId = messageThreadId,
                ReceivedAtUtc = DateTimeOffset.UtcNow,
            };

        private static InboxPollResult Poll(string NextCursor, params InboundMessage[] messages)
            => new() { Messages = messages, NextCursor = NextCursor };

        // ICommsClient fake: serves scripted poll results in order, records the
        // `after` cursor of every poll, captures Notify calls, and signals
        // DrainToken once the script is exhausted so the consumer's loop exits.
        private sealed class FakeCommsClient : ICommsClient
        {
            private readonly Queue<InboxPollResult> _scripted;
            private readonly CancellationTokenSource _drain = new();
            private int _nextThreadId = 1000;

            public FakeCommsClient(params InboxPollResult[] polls)
                => _scripted = new Queue<InboxPollResult>(polls);

            public List<string> SeenCursors { get; } = [];

            public List<NotifyMessage> Notifications { get; } = [];

            // When set, the next thread id every CreateTopicAsync hands back; otherwise
            // a fresh incrementing id per call.
            public int? ForcedThreadId { get; set; }

            // When set, CreateTopicAsync fails (drives the degrade-gracefully path).
            public bool FailTopicCreate { get; set; }

            public List<(string RunId, string Name)> CreatedTopics { get; } = [];

            public List<int> ClosedThreadIds { get; } = [];

            public CancellationToken DrainToken => _drain.Token;

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
            {
                SeenCursors.Add(after);
                if (_scripted.Count == 0)
                {
                    _drain.Cancel();
                    return Task.FromResult(new InboxPollResult { Messages = [], NextCursor = after });
                }

                return Task.FromResult(_scripted.Dequeue());
            }

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                Notifications.Add(msg);
                return Task.CompletedTask;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException("Inbox consumer never asks for approval.");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
            {
                CreatedTopics.Add((runId, name));
                if (FailTopicCreate)
                {
                    return Task.FromResult(Comms.Messages.Result<int>.Fail("topic_failed", "Telegram refused the topic."));
                }

                var threadId = ForcedThreadId ?? ++_nextThreadId;
                return Task.FromResult(Comms.Messages.Result<int>.Ok(threadId));
            }

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
            {
                ClosedThreadIds.Add(messageThreadId);
                return Task.FromResult(Comms.Messages.Result.Ok());
            }
        }

        // Records every goal start and the token it was handed, and returns a
        // distinct AQueen run id so stop/status can be correlated.
        private sealed class RecordingRunStarter : IInboxRunStarter
        {
            private int _counter;

            public List<string> StartedGoals { get; } = [];

            public List<CancellationToken> IssuedTokens { get; } = [];

            public string LastReturnedRunId { get; private set; }

            public Task<string> StartAsync(string goal, CancellationToken ct)
            {
                StartedGoals.Add(goal);
                IssuedTokens.Add(ct);
                LastReturnedRunId = $"AQUEEN-RUN-{++_counter}";
                return Task.FromResult(LastReturnedRunId);
            }
        }

        // Records every TryResolve so the Answer-wiring is observable; reports
        // resolved=true (a run was awaiting) by default. The consumer only routes the
        // call. KeyedResolves controls whether the keyed TryResolve "matches" so the
        // single-awaiter fallback path can be exercised.
        private sealed class RecordingInputAwaiter : IRunInputAwaiter
        {
            private readonly bool _keyedResolves;

            public RecordingInputAwaiter(bool keyedResolves = true) => _keyedResolves = keyedResolves;

            public List<(string RunId, string Answer)> Resolved { get; } = [];

            public List<string> SingleResolved { get; } = [];

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                => throw new NotSupportedException("The consumer never awaits; it only resolves.");

            public bool TryResolve(string runId, string answer)
            {
                Resolved.Add((runId, answer));
                return _keyedResolves;
            }

            public bool TryResolveSingle(string answer)
            {
                SingleResolved.Add(answer);
                return true;
            }
        }

        // Records every Register so the goal-start -> completion-notice wiring is
        // observable, and every NotifyCompleted so the result content can be asserted.
        private sealed class RecordingRunCompletionNotifier : IRunCompletionNotifier
        {
            public List<(string RunId, string Goal)> Registered { get; } = [];

            public List<(string RunId, string Status, string Verdict)> Completed { get; } = [];

            public void Register(string aqueenRunId, string goal) => Registered.Add((aqueenRunId, goal));

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
            {
                Completed.Add((aqueenRunId, status, verdict));
                return Task.CompletedTask;
            }
        }

        // Minimal IRunFacade: status lookups report Running so the status path has
        // a concrete value to format. Only GetRunAsync is exercised here.
        private sealed class StubRunFacade : IRunFacade
        {
            private readonly ConcurrentDictionary<string, RunStatus> _statuses = new();

            public Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request)
                => Task.FromResult(Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage
                {
                    RunId = Guid.NewGuid().ToString(),
                    Status = RunStatus.Pending,
                }));

            public Task<Result<RunMessage>> GetRunAsync(string runId)
                => Task.FromResult(Result<RunMessage>.Ok(new RunMessage
                {
                    RunId = runId,
                    Status = _statuses.GetValueOrDefault(runId, RunStatus.Running),
                }));

            public Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync()
                => Task.FromResult(Result<IReadOnlyList<RunMessage>>.Ok([]));

            public Task<Result<IReadOnlyList<AQueen.Types.Ledger.ExecutionLedgerEntry>>> GetLedgerAsync(string runId)
                => Task.FromResult(Result<IReadOnlyList<AQueen.Types.Ledger.ExecutionLedgerEntry>>.Ok([]));
        }
    }
}
