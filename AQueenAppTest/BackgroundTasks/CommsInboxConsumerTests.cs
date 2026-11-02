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
using Microsoft.Extensions.Logging;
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

        // AB#809: a goal the run facade refuses (e.g. its working dir is outside the
        // allowed roots) tells the owner WHY, not just that it could not start.
        [TestMethod]
        public async Task GoalRejectedByRunStart_NotifiesOwnerWithTheReason()
        {
            // Retrieve
            const string reason = @"workingDir is outside the allowed roots: C:\Windows (allowed: D:\Git\Repo)";
            var starter = new RecordingRunStarter
            {
                Failure = new ResultError { Code = RunErrorCodes.WorkingDirNotAllowed, Message = reason },
            };
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", Goal("run-1", "make the tests pass")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — one refusal naming the goal and the facade's reason; no run started.
            var refusal = comms.Notifications.Find(n => n.Text.StartsWith("Could not start a run for:", StringComparison.Ordinal));
            Assert.IsNotNull(refusal, "the owner must be told the goal could not start");
            StringAssert.Contains(refusal.Text, "make the tests pass");
            StringAssert.Contains(refusal.Text, reason);
            Assert.IsFalse(comms.Notifications.Exists(n => n.Text.Contains("Started run")), "a refused goal must not be acked as started");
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
            var registry = new RunCancellationRegistry(new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System));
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
            Assert.AreEqual(starter.LastReturnedRunId, topicMap.GetRunId("owner", 777));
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
            topicMap.Set("AQUEEN-RUN-ALPHA", "owner", 111);
            topicMap.Set("AQUEEN-RUN-BETA", "owner", 222);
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

        private const string ShortIdRunA = "01K2ABCDEF0000000000000000";
        private const string ShortIdRunB = "01K9ZZZZZZ0000000000000000";

        // AB#840: out of topic, "/answer <shortId> <text>" whose hint prefixes exactly one
        // run in the channel resolves THAT run with the short id stripped from the answer.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdMatchesOneRun_ResolvesItWithStrippedText()
        {
            // Retrieve
            var awaiter = new RecordingInputAwaiter();
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [ShortIdRunA, ShortIdRunB] };
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", AnswerWithShortId("owner-conv", "01k2abcd use option two", "01K2ABCD")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, awaiter.Resolved.Count, "Only the matched run's await may be resolved.");
            Assert.AreEqual(ShortIdRunA, awaiter.Resolved[0].RunId);
            Assert.AreEqual("use option two", awaiter.Resolved[0].Answer, "The short id must be stripped from the answer.");
            Assert.AreEqual(0, awaiter.SingleResolved.Count, "A short-id match must never fall back to single-awaiter.");
        }

        // AB#840: the hint names a real run that is not awaiting — never guess via single-awaiter.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdMatchesRunNotAwaiting_RepliesAndNeverFallsBackToSingle()
        {
            // Retrieve
            var awaiter = new RecordingInputAwaiter(keyedResolves: false);
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [ShortIdRunA] };
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", AnswerWithShortId("owner-conv", "01k2abcd use option two", "01K2ABCD")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, awaiter.SingleResolved.Count, "A matched short id must never fall back to single-awaiter.");
            StringAssert.Contains(comms.Notifications.Single().Text, "not waiting for an answer");
        }

        // AB#840: a hint that prefixes several runs replies with the candidates and resolves nothing.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdMatchesSeveralRuns_RepliesWithCandidates_ResolvesNothing()
        {
            // Retrieve — both runs share the first 8 chars, so the reply must list longer ids.
            const string twinA = "01K2ABCDAA0000000000000000";
            const string twinB = "01K2ABCDBB0000000000000000";
            var awaiter = new RecordingInputAwaiter();
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [twinA, twinB] };
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", AnswerWithShortId("owner-conv", "01K2AB use option two", "01K2AB")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, awaiter.Resolved.Count, "An ambiguous short id must resolve no run.");
            Assert.AreEqual(0, awaiter.SingleResolved.Count, "An ambiguous short id must not fall back to single-awaiter.");
            var reply = comms.Notifications.Single();
            StringAssert.Contains(reply.Text, "01K2ABCDA");
            StringAssert.Contains(reply.Text, "01K2ABCDB");
        }

        // AB#840: a hint naming no run in the channel is not an id; the answer takes today's
        // path (keyed RunId, then single awaiter) with its text untouched.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdMatchesNoRun_FallsBackToSingleAwaiter_TextUnstripped()
        {
            // Retrieve
            var awaiter = new RecordingInputAwaiter(keyedResolves: false);
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [ShortIdRunB] };
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", AnswerWithShortId("owner-conv", "01k2abcd use option two", "01K2ABCD")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { "01k2abcd use option two" }, awaiter.SingleResolved);
            Assert.AreEqual(0, comms.Notifications.Count, "A fallback that resolved must not also reply.");
        }

        // AB#840: the lone awaiting run is on channel B. An answer in channel A — by short
        // id or plain — must NOT resolve it (the single-awaiter fallback used to be global);
        // the same answer in channel B does. Real RunInputAwaiter, so a leak would complete
        // the parked task.
        [TestMethod]
        [DataRow(null, DisplayName = "plain answer")]
        [DataRow("01K2ABCD", DisplayName = "short id naming the channel-B run")]
        public async Task HandleAnswer_InChannelA_NeverResolvesChannelBsLoneAwaiter(string shortIdHint)
        {
            // Retrieve — run A-prefixed id bound to chan-b, parked on the real awaiter.
            var channelMap = new RunChannelMap();
            channelMap.Set(ShortIdRunA, "chan-b");
            var awaiter = BuildRealAwaiter(channelMap);
            var parked = awaiter.AwaitAnswerAsync(ShortIdRunA, "Which env?", TimeSpan.FromSeconds(30), CancellationToken.None);
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [ShortIdRunA] };
            var inA = ChannelAnswer("01k2abcd use option two", "chan-a", shortIdHint);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", inA), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier, channelMap: channelMap);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — channel B's run is still parked, and channel A was told why.
            Assert.IsFalse(parked.IsCompleted, "An answer in channel A must never resolve channel B's awaiting run.");
            var reply = comms.Notifications.Single();
            Assert.AreEqual("chan-a", reply.ChannelId);

            // Positive control — the same answer in channel B resolves its lone awaiter.
            var inB = ChannelAnswer("01k2abcd use option two", "chan-b", shortIdHint: null);
            var commsB = new FakeCommsClient(Poll(NextCursor: "c2", inB), Poll(NextCursor: "c2"));
            await Build(commsB, new RecordingRunStarter(), awaiter, notifier: notifier, channelMap: channelMap)
                .PollLoopAsync(string.Empty, Stop(commsB)).ConfigureAwait(false);
            Assert.AreEqual("01k2abcd use option two", await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
        }

        // ADR-0022 Phase 4: a compile clarify takes its answer only from the run's own owner
        // channel, and the answer's origin travels with it.
        [TestMethod]
        public async Task HandleAnswer_CompileClarify_OnTheRunsOwnChannel_ResolvesWithItsOrigin()
        {
            // Retrieve
            var channelMap = new RunChannelMap();
            channelMap.Set(ShortIdRunA, "chan-a");
            var awaiter = BuildRealAwaiter(channelMap);
            var parked = awaiter.AwaitOwnerAnswerAsync(ShortIdRunA, "Which test fails today?", TimeSpan.FromSeconds(30), CancellationToken.None);
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [ShortIdRunA] };
            var answer = ChannelAnswer("OrderTotalTests", "chan-a", null);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", answer), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier, channelMap: channelMap);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            var resolved = await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.AreEqual("OrderTotalTests", resolved.Text);
            Assert.AreEqual("chan-a", resolved.Origin?.ChannelId);
            Assert.AreEqual(answer.Id.ToString(), resolved.Origin?.InboundMessageId);
        }

        // ADR-0022 Phase 4: an unbound run's owner channel is the configured one; its compile
        // clarify is not answerable from any other chat (the ordinary-await rule of AB#840
        // does not apply), not even by naming its short id.
        [TestMethod]
        [DataRow(null, DisplayName = "plain answer")]
        [DataRow("01K2ABCD", DisplayName = "short id")]
        public async Task HandleAnswer_CompileClarifyOfAnUnboundRun_IsNotResolvedFromAnotherChat(string shortIdHint)
        {
            // Retrieve
            var channelMap = new RunChannelMap();
            var awaiter = BuildRealAwaiter(channelMap);
            var parked = awaiter.AwaitOwnerAnswerAsync(ShortIdRunA, "Which test fails today?", TimeSpan.FromSeconds(30), CancellationToken.None);
            var runIndex = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer("01k2abcd also add a test for X", "aqueen", shortIdHint)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, channelMap: channelMap, runIndex: runIndex);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(parked.IsCompleted, "a compile clarify is answered from the owner channel only");
            Assert.IsTrue(awaiter.TryResolveFromChannel(ShortIdRunA, "OrderTotalTests", new AnswerOrigin("owner", "m-1")), "the owner channel still can");
            Assert.AreEqual("owner", (await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)).Origin?.ChannelId);
        }

        // AB#840: an unbound run (HTTP-started, no channel) belongs to no project, so it is
        // in scope from ANY chat. With the shipped default ChannelId ("") and Comms always
        // stamping a channel key, a strict channel match would strand it until timeout.
        [TestMethod]
        public async Task HandleAnswer_UnboundParkedRun_IsResolvedFromAnyChat()
        {
            // Retrieve — production-default options (ChannelId = ""), no channel mapping.
            var channelMap = new RunChannelMap();
            var awaiter = BuildRealAwaiter(channelMap);
            var parked = awaiter.AwaitAnswerAsync(ShortIdRunA, "Which env?", TimeSpan.FromSeconds(30), CancellationToken.None);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer("yes", "aqueen", null)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, channelMap: channelMap,
                options: new InboxConsumerOptions { Enabled = true });

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("yes", await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
            Assert.AreEqual(0, comms.Notifications.Count, "A resolved answer must not also reply.");
        }

        // AB#840: a run bound to channel A and an unbound run are BOTH in scope for an
        // answer in A — two candidates, so it refuses to guess and lists both.
        [TestMethod]
        public async Task HandleAnswer_BoundAndUnboundAwaitingInScope_RepliesWithBoth_ResolvesNothing()
        {
            // Retrieve
            var channelMap = new RunChannelMap();
            channelMap.Set(ShortIdRunA, "chan-a");
            var awaiter = BuildRealAwaiter(channelMap);
            using var parking = new CancellationTokenSource();
            var parkedBound = awaiter.AwaitAnswerAsync(ShortIdRunA, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var parkedUnbound = awaiter.AwaitAnswerAsync(ShortIdRunB, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer("staging", "chan-a", null)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, channelMap: channelMap,
                options: new InboxConsumerOptions { Enabled = true });

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(parkedBound.IsCompleted || parkedUnbound.IsCompleted, "Two in-scope awaiters: nothing may resolve.");
            var reply = comms.Notifications.Single();
            StringAssert.Contains(reply.Text, "2 runs are waiting");
            StringAssert.Contains(reply.Text, RunText.ShortId(ShortIdRunA));
            StringAssert.Contains(reply.Text, RunText.ShortId(ShortIdRunB));

            await parking.CancelAsync().ConfigureAwait(false);
            var cancelled = false;
            try
            {
                await Task.WhenAll(parkedBound, parkedUnbound).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(cancelled, "The parked runs must end by cancellation, not by an answer.");
        }

        // AB#840: a run bound to channel A stays out of scope for channel B, so an answer
        // in B sees only the unbound run and resolves it.
        [TestMethod]
        public async Task HandleAnswer_InOtherChannel_BoundRunExcluded_UnboundRunResolved()
        {
            // Retrieve
            var channelMap = new RunChannelMap();
            channelMap.Set(ShortIdRunA, "chan-a");
            var awaiter = BuildRealAwaiter(channelMap);
            using var parking = new CancellationTokenSource();
            var parkedBound = awaiter.AwaitAnswerAsync(ShortIdRunA, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var parkedUnbound = awaiter.AwaitAnswerAsync(ShortIdRunB, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer("staging", "chan-b", null)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, channelMap: channelMap,
                options: new InboxConsumerOptions { Enabled = true });

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("staging", await parkedUnbound.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
            Assert.IsFalse(parkedBound.IsCompleted, "Channel A's run must never be resolved from channel B.");

            await parking.CancelAsync().ConfigureAwait(false);
            var cancelled = false;
            try
            {
                await parkedBound.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(cancelled, "The bound run must end by cancellation, not by an answer.");
        }

        // AB#844: an unbound (HTTP-started) run is in scope from any chat, so its short id
        // names it there too: the answer reaches it with the id stripped.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdNamesUnboundAwaitingRun_ResolvesItWithStrippedText()
        {
            // Retrieve — production-default options (ChannelId = ""), the run registered unbound.
            var channelMap = new RunChannelMap();
            var runIndex = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var unbound = runIndex.Register("ship it", Path.GetTempPath()).RunId;
            var awaiter = BuildRealAwaiter(channelMap);
            var parked = awaiter.AwaitAnswerAsync(unbound, "Which env?", TimeSpan.FromSeconds(30), CancellationToken.None);
            var shortId = RunText.ShortId(unbound);
            var answer = ChannelAnswer($"{shortId.ToLowerInvariant()} staging", "chan-a", shortId);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", answer), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, channelMap: channelMap,
                options: new InboxConsumerOptions { Enabled = true }, runIndex: runIndex);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("staging", await parked.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false), "The short id must be stripped.");
            Assert.AreEqual(0, comms.Notifications.Count, "A resolved answer must not also reply.");
        }

        // AB#844: a short id prefixing a run bound to this channel AND an unbound awaiting run
        // is ambiguous: the owner gets both candidates and neither run is answered.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdMatchesBoundAndUnboundRun_RepliesWithCandidates_ResolvesNothing()
        {
            // Retrieve — the bound run's id shares the unbound run's first 12 characters, then
            // diverges ('U' is not a Crockford base-32 digit, so no ULID has it).
            var channelMap = new RunChannelMap();
            var runIndex = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var unbound = runIndex.Register("ship it", Path.GetTempPath()).RunId;
            var hint = unbound[..12];
            var bound = hint + new string('U', unbound.Length - hint.Length);
            channelMap.Set(bound, "chan-a");
            var awaiter = BuildRealAwaiter(channelMap);
            using var parking = new CancellationTokenSource();
            var parkedBound = awaiter.AwaitAnswerAsync(bound, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var parkedUnbound = awaiter.AwaitAnswerAsync(unbound, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [bound] };
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer($"{hint} staging", "chan-a", hint)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier, channelMap: channelMap,
                options: new InboxConsumerOptions { Enabled = true }, runIndex: runIndex);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(parkedBound.IsCompleted || parkedUnbound.IsCompleted, "An ambiguous short id must resolve no run.");
            var reply = comms.Notifications.Single();
            StringAssert.Contains(reply.Text, $"2 runs match {hint}");
            StringAssert.Contains(reply.Text, bound[..13]);
            StringAssert.Contains(reply.Text, unbound[..13]);

            await parking.CancelAsync().ConfigureAwait(false);
            var cancelled = false;
            try
            {
                await Task.WhenAll(parkedBound, parkedUnbound).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(cancelled, "The parked runs must end by cancellation, not by an answer.");
        }

        // AB#844: widening the short-id set to unbound runs keeps bound runs channel-scoped:
        // a run bound to channel B, awaiting and prefixed by the same short id, is not a
        // candidate in channel A, so the unbound run is the unique match.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdInOtherChannel_BoundRunExcluded_UnboundRunResolvedStripped()
        {
            // Retrieve — both runs live in the run index; only one is bound (to chan-b).
            var channelMap = new RunChannelMap();
            var runIndex = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var unbound = runIndex.Register("ship it", Path.GetTempPath()).RunId;
            // Comms only reports a hint of 6+ characters. Ids registered moments apart share
            // their timestamp prefix; a retry covers the rare tick across a 6-char boundary.
            string bound;
            var shared = 0;
            do
            {
                bound = runIndex.Register("ship that", Path.GetTempPath(), "chan-b").RunId;
                shared = 0;
                while (shared < unbound.Length && unbound[shared] == bound[shared])
                {
                    shared++;
                }
            }
            while (shared < 6);

            channelMap.Set(bound, "chan-b");
            var hint = unbound[..shared];
            var awaiter = BuildRealAwaiter(channelMap);
            using var parking = new CancellationTokenSource();
            var parkedBound = awaiter.AwaitAnswerAsync(bound, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var parkedUnbound = awaiter.AwaitAnswerAsync(unbound, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [bound] };
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer($"{hint} staging", "chan-a", hint)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier, channelMap: channelMap,
                options: new InboxConsumerOptions { Enabled = true }, runIndex: runIndex);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("staging", await parkedUnbound.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
            Assert.IsFalse(parkedBound.IsCompleted, "Channel B's run must never be named from channel A.");

            await parking.CancelAsync().ConfigureAwait(false);
            var cancelled = false;
            try
            {
                await parkedBound.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(cancelled, "The bound run must end by cancellation, not by an answer.");
        }

        // AB#844: "unbound" is decided by the durable binding, not the in-memory channel map.
        // A Paused run bound to "comms" whose map entry was never restored (a failed startup
        // pass) must not be resumable by its short id from another chat.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdNamesBoundPausedRunWithNoMapEntry_FromOtherChat_DoesNotResumeIt()
        {
            // Retrieve — bound in the store, absent from the (empty) channel map.
            var runIndex = new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var runId = runIndex.Register("ship it", Path.GetTempPath(), "comms").RunId;
            Assert.IsTrue(runIndex.MarkRunning(runId));
            var now = DateTimeOffset.UtcNow;
            Assert.IsTrue(runIndex.MarkPaused(runId, new AQueen.App.Data.Runs.RunPause(1, "Which env?", now, now.AddDays(7), "tree-1")));
            var bindings = new AQueen.App.Data.Runs.InMemoryRunBindingStore(TimeProvider.System);
            bindings.Bind(runId, "comms");
            var shortId = RunText.ShortId(runId);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer($"{shortId} staging", "aqueen", shortId)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), BuildRealAwaiter(new RunChannelMap()), channelMap: new RunChannelMap(),
                options: new InboxConsumerOptions { Enabled = true }, runIndex: runIndex, bindingStore: bindings);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(AQueen.Messages.RunStatus.Paused, runIndex.Get(runId).Status, "A run bound to another chat must not be resumed from this one.");
        }

        // AB#840: two runs awaiting on the answer's channel — the scoped fallback refuses
        // to guess and lists them; a third awaiting on another channel is not counted.
        [TestMethod]
        public async Task HandleAnswer_NoThread_TwoAwaitingInChannel_RepliesWithCandidates_ResolvesNothing()
        {
            // Retrieve
            var channelMap = new RunChannelMap();
            channelMap.Set(ShortIdRunA, "chan-a");
            channelMap.Set(ShortIdRunB, "chan-a");
            channelMap.Set("01K5OTHER00000000000000000", "chan-b");
            var awaiter = BuildRealAwaiter(channelMap);
            using var parking = new CancellationTokenSource();
            var parkedA = awaiter.AwaitAnswerAsync(ShortIdRunA, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var parkedB = awaiter.AwaitAnswerAsync(ShortIdRunB, "q?", TimeSpan.FromSeconds(30), parking.Token);
            var parkedOther = awaiter.AwaitAnswerAsync("01K5OTHER00000000000000000", "q?", TimeSpan.FromSeconds(30), parking.Token);
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", ChannelAnswer("staging", "chan-a", null)), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, channelMap: channelMap);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(parkedA.IsCompleted || parkedB.IsCompleted || parkedOther.IsCompleted, "An ambiguous answer must resolve nothing.");
            var reply = comms.Notifications.Single();
            StringAssert.Contains(reply.Text, "2 runs are waiting");
            StringAssert.Contains(reply.Text, RunText.ShortId(ShortIdRunA));
            StringAssert.Contains(reply.Text, RunText.ShortId(ShortIdRunB));
            Assert.IsFalse(reply.Text.Contains("01K5OTHER", StringComparison.Ordinal), "Another channel's run is not a candidate.");

            // Release the parked runs; each ends cancelled, never answered.
            await parking.CancelAsync().ConfigureAwait(false);
            var cancelled = false;
            try
            {
                await Task.WhenAll(parkedA, parkedB, parkedOther).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            Assert.IsTrue(cancelled, "The parked runs must end by cancellation, not by an answer.");
        }

        // AB#840: no run matches AND the fallback resolves nothing — the owner is told.
        [TestMethod]
        public async Task HandleAnswer_NoThread_ShortIdMatchesNoRun_AndNothingAwaits_RepliesNoRunMatches()
        {
            // Retrieve
            var awaiter = new RecordingInputAwaiter(keyedResolves: false, singleResolves: false);
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", AnswerWithShortId("owner-conv", "01k2abcd use option two", "01K2ABCD")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(comms.Notifications.Single().Text, "No run matches 01K2ABCD");
        }

        // AB#840: "/answer 123456 is the PIN" — an id-shaped answer with no such run reaches
        // the lone awaiter whole; the hint never costs the owner part of the answer.
        [TestMethod]
        public async Task HandleAnswer_NoThread_PinShapedAnswerWithNoSuchRun_ReachesSingleAwaiterVerbatim()
        {
            // Retrieve
            var awaiter = new RecordingInputAwaiter(keyedResolves: false);
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [ShortIdRunA] };
            var comms = new FakeCommsClient(
                Poll(NextCursor: "c1", AnswerWithShortId("owner-conv", "123456 is the PIN", "123456")),
                Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { "123456 is the PIN" }, awaiter.SingleResolved);
            Assert.IsFalse(awaiter.Resolved.Exists(r => r.RunId == ShortIdRunA), "The PIN must not be read as run A's id.");
            Assert.AreEqual(0, comms.Notifications.Count);
        }

        // AB#840: inside a topic the thread pins the run; a short-id hint (which Comms never
        // sets there) is ignored and the text is not stripped.
        [TestMethod]
        public async Task HandleAnswer_InTopic_WithShortIdHint_RoutesByTopic_TextUnstripped()
        {
            // Retrieve — the hint names run A, the topic names run B.
            var awaiter = new RecordingInputAwaiter();
            var notifier = new RecordingRunCompletionNotifier { ActiveRunIds = [ShortIdRunA, ShortIdRunB] };
            var topicMap = new RunTopicMap();
            topicMap.Set(ShortIdRunB, "owner", 222);
            var inTopic = new InboundMessage
            {
                RunId = "222",
                Kind = InboundKind.Answer,
                Text = "01k2abcd use option two",
                MessageThreadId = 222,
                RunShortId = "01K2ABCD",
                ReceivedAtUtc = DateTimeOffset.UtcNow,
            };
            var comms = new FakeCommsClient(Poll(NextCursor: "c1", inTopic), Poll(NextCursor: "c1"));
            var consumer = Build(comms, new RecordingRunStarter(), awaiter, notifier: notifier, topicMap: topicMap);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, awaiter.Resolved.Count);
            Assert.AreEqual(ShortIdRunB, awaiter.Resolved[0].RunId, "The topic, not the hint, pins an in-topic answer.");
            Assert.AreEqual("01k2abcd use option two", awaiter.Resolved[0].Answer);
            Assert.AreEqual(0, comms.Notifications.Count);
        }

        // AB#728: a goal on a MAPPED channel starts the run in that channel's project
        // working dir, and every outbound (ack + per-run topic) is stamped with that
        // same channel — "the channel a message arrives on = the project".
        [TestMethod]
        public async Task GoalOnMappedChannel_StartsRunInChannelProject_AndStampsOutboundChannel()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv-1", "ship it", channelId: "comms")),
                Poll("c1"));
            var consumer = Build(comms, starter, options: RoutingOptions());

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the run started in the comms project dir, and the ack + topic both
            // routed to the comms channel (NOT the configured fallback ChannelId).
            Assert.AreEqual(1, starter.StartedWorkingDirs.Count);
            Assert.AreEqual(@"D:\Git\Comms", starter.StartedWorkingDirs[0]);
            var ack = comms.Notifications.Find(n => n.Text.Contains("Started run"));
            Assert.IsNotNull(ack, "Owner should be acked the run started.");
            Assert.AreEqual("comms", ack.ChannelId, "The ack must route to the message's channel.");
            Assert.AreEqual(1, comms.CreatedTopics.Count);
            Assert.AreEqual("comms", comms.CreatedTopics[0].ChannelId, "The per-run topic must be created in the run's channel.");
        }

        // AB#728: the second mapped channel routes to its own project dir, proving the
        // map (not a hardcoded single dir) drives the routing.
        [TestMethod]
        public async Task GoalOnSecondMappedChannel_StartsRunInItsOwnProject()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv-2", "do work", channelId: "aqueen")),
                Poll("c1"));
            var consumer = Build(comms, starter, options: RoutingOptions());

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(@"D:\Git\AQueenApp", starter.StartedWorkingDirs[0]);
            var ack = comms.Notifications.Find(n => n.Text.Contains("Started run"));
            Assert.AreEqual("aqueen", ack.ChannelId);
        }

        // AB#728: a goal on a channel NOT in the map falls back to DefaultWorkingDir
        // (back-compat), while the reply still goes to the channel it arrived on.
        [TestMethod]
        public async Task GoalOnUnmappedChannel_FallsBackToDefaultWorkingDir()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv-3", "explore", channelId: "unknown")),
                Poll("c1"));
            var consumer = Build(comms, starter, options: RoutingOptions());

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — unmapped channel uses the default dir; reply still on its channel.
            Assert.AreEqual(@"D:\Git\Default", starter.StartedWorkingDirs[0]);
            var ack = comms.Notifications.Find(n => n.Text.Contains("Started run"));
            Assert.AreEqual("unknown", ack.ChannelId);
        }

        // AB#728 back-compat: with NO project map and a channel-less message (single-
        // channel deployment), the run uses DefaultWorkingDir and replies on the single
        // configured ChannelId — byte-for-byte the pre-AB#728 behavior.
        [TestMethod]
        public async Task GoalWithNoMapAndNoChannel_UsesDefaultDir_AndConfiguredChannel()
        {
            // Retrieve — default options: no ProjectChannels, single ChannelId "owner".
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv-4", "legacy goal")),
                Poll("c1"));
            var consumer = Build(comms, starter, options: new InboxConsumerOptions
            {
                Enabled = true,
                ChannelId = "owner",
                DefaultWorkingDir = @"D:\Git\Default",
            });

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(@"D:\Git\Default", starter.StartedWorkingDirs[0]);
            var ack = comms.Notifications.Find(n => n.Text.Contains("Started run"));
            Assert.AreEqual("owner", ack.ChannelId, "Channel-less message must reply on the configured single channel.");
        }

        // AB#728: with a project map configured, a goal on a channel NOT in the map logs
        // a Warning so a key mismatch/misconfig is operator-visible (the run still falls
        // back to DefaultWorkingDir).
        [TestMethod]
        public async Task GoalOnUnmappedChannel_WithMapConfigured_LogsWarning()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var logger = new RecordingLogger<CommsInboxConsumer>();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv", "explore", channelId: "unknown")),
                Poll("c1"));
            var consumer = Build(comms, starter, options: RoutingOptions(), logger: logger);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — a Warning naming the unmapped channel fired.
            Assert.IsTrue(
                logger.Entries.Exists(e => e.Level == LogLevel.Warning
                    && e.Message.Contains("not in ProjectChannels")
                    && e.Message.Contains("unknown")),
                "An unmapped inbound channel must log a Warning so a misconfig is operator-visible.");
        }

        // AB#728: a MAPPED channel must NOT warn (it routed correctly).
        [TestMethod]
        public async Task GoalOnMappedChannel_DoesNotWarnAboutMapping()
        {
            var starter = new RecordingRunStarter();
            var logger = new RecordingLogger<CommsInboxConsumer>();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv", "ship it", channelId: "comms")),
                Poll("c1"));
            var consumer = Build(comms, starter, options: RoutingOptions(), logger: logger);

            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            Assert.IsFalse(
                logger.Entries.Exists(e => e.Message.Contains("not in ProjectChannels")),
                "A mapped channel must not log a mapping-miss warning.");
        }

        // AB#728: single-channel mode (no map configured) must NOT warn, even though
        // Comms always stamps a non-empty channel key — otherwise every message is noise.
        [TestMethod]
        public async Task GoalWithNoMapConfigured_DoesNotWarnAboutMapping()
        {
            var starter = new RecordingRunStarter();
            var logger = new RecordingLogger<CommsInboxConsumer>();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv", "legacy", channelId: "anything")),
                Poll("c1"));
            var consumer = Build(comms, starter, logger: logger, options: new InboxConsumerOptions
            {
                Enabled = true,
                ChannelId = "owner",
                DefaultWorkingDir = @"D:\Git\Default",
            });

            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            Assert.IsFalse(
                logger.Entries.Exists(e => e.Message.Contains("not in ProjectChannels")),
                "Single-channel mode (no map) must not warn on every inbound message.");
        }

        // AB#729: a goal start binds the AQueen run id to its channel in the registry so
        // later outbound sites (notifier / awaiter / approval gate) can recover it.
        [TestMethod]
        public async Task GoalOnMappedChannel_BindsRunToChannelInRegistry()
        {
            // Retrieve — a real registry so the binding is observable post-run.
            var starter = new RecordingRunStarter();
            var channelMap = new RunChannelMap();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("conv-5", "bind me", channelId: "comms")),
                Poll("c1"));
            var consumer = Build(comms, starter, channelMap: channelMap, options: RoutingOptions());

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert — the started AQueen run id resolves to its channel.
            Assert.AreEqual("comms", channelMap.Get(starter.LastReturnedRunId));
        }

        // ADR-0021 D2: the goal's Comms message id reaches the run start, which records it
        // with the run.
        [TestMethod]
        public async Task GoalMessage_HandsItsMessageIdToTheStarter()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var goal = Goal("run-1", "make the tests pass");
            var comms = new FakeCommsClient(Poll("c1", goal), Poll("c1"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new Guid?[] { goal.Id }, starter.StartedMessageIds);
        }

        // ADR-0021 D2: an empty id cannot key a receipt (every such message would look like
        // a replay of the first), so it is processed every time, undeduplicated.
        [TestMethod]
        public async Task GoalsWithoutAMessageId_AreEachStarted()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var comms = new FakeCommsClient(
                Poll("c1", Goal("run-1", "first") with { Id = Guid.Empty }, Goal("run-2", "second") with { Id = Guid.Empty }),
                Poll("c1"));
            var consumer = Build(comms, starter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            CollectionAssert.AreEqual(new[] { "first", "second" }, starter.StartedGoals);
            CollectionAssert.AreEqual(new Guid?[] { null, null }, starter.StartedMessageIds);
        }

        // ADR-0021 D2: an answer's receipt is written before it is applied, so the same
        // message delivered twice resolves the run once.
        [TestMethod]
        public async Task AnswerDeliveredTwice_IsAppliedOnce()
        {
            // Retrieve
            var starter = new RecordingRunStarter();
            var awaiter = new RecordingInputAwaiter();
            var answer = Answer("run-1", "use the staging env");
            var comms = new FakeCommsClient(Poll("c1", answer), Poll("c2", answer), Poll("c2"));
            var consumer = Build(comms, starter, awaiter);

            // Capture
            await consumer.PollLoopAsync(string.Empty, Stop(comms)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, awaiter.Resolved.Count);
        }

        // The owner-defined v1 project map: channel "comms" -> D:\Git\Comms, channel
        // "aqueen" -> D:\Git\AQueenApp; everything else -> DefaultWorkingDir.
        private static InboxConsumerOptions RoutingOptions()
            => new()
            {
                Enabled = true,
                ChannelId = "fallback",
                DefaultWorkingDir = @"D:\Git\Default",
                ProjectChannels = new(StringComparer.Ordinal)
                {
                    ["comms"] = @"D:\Git\Comms",
                    ["aqueen"] = @"D:\Git\AQueenApp",
                },
            };

        // Builds the consumer over a real ServiceScopeFactory so the per-message
        // scope-resolve path (mirroring RunExecutionService) is exercised, not
        // bypassed.
        private static CommsInboxConsumer Build(
            ICommsClient comms,
            IInboxRunStarter starter,
            IRunInputAwaiter awaiter = null,
            IRunCompletionNotifier notifier = null,
            IRunTopicMap topicMap = null,
            IRunCancellationRegistry cancellation = null,
            IRunChannelMap channelMap = null,
            InboxConsumerOptions options = null,
            ILogger<CommsInboxConsumer> logger = null,
            AQueen.App.Data.Runs.InMemoryRunIndex runIndex = null,
            AQueen.App.Data.Runs.IRunBindingStore bindingStore = null)
        {
            var consumerOptions = Options.Create(options ?? new InboxConsumerOptions { Enabled = true, ChannelId = "owner" });
            runIndex ??= new AQueen.App.Data.Runs.InMemoryRunIndex(TimeProvider.System);
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            services.AddScoped(_ => starter);
            services.AddScoped<IRunFacade>(_ => new StubRunFacade());
            services.AddSingleton<IRunInputAwaiter>(awaiter ?? new RecordingInputAwaiter());
            services.AddSingleton(notifier ?? new RecordingRunCompletionNotifier());
            services.AddSingleton<IRunTopicMap>(topicMap ?? new RunTopicMap());
            services.AddSingleton(cancellation ?? new RunCancellationRegistry(runIndex));
            services.AddSingleton<IRunChannelMap>(channelMap ?? new RunChannelMap());
            // AB#806: the goal path binds through the shared binder (real, same scope).
            services.AddSingleton(consumerOptions);
            services.AddLogging();
            services.AddSingleton<AQueen.App.Data.Runs.IRunIndex>(runIndex);
            services.AddSingleton<IRunPauseService>(AQueen.Tests.TestBase.PauseServices.For(runIndex));
            services.AddSingleton(bindingStore ?? new AQueen.App.Data.Runs.InMemoryRunBindingStore(TimeProvider.System));
            services.AddSingleton<AQueen.App.Data.Runs.IInboxReceiptStore>(new AQueen.App.Data.Runs.InMemoryInboxReceiptStore(TimeProvider.System));
            services.AddScoped<IRunChannelBinder, RunChannelBinder>();
            var provider = services.BuildServiceProvider();

            return new CommsInboxConsumer(
                provider.GetRequiredService<IServiceScopeFactory>(),
                consumerOptions,
                logger ?? NullLogger<CommsInboxConsumer>.Instance);
        }

        // Captures log entries so a test can assert an operator-visible warning fired.
        private sealed class RecordingLogger<T> : ILogger<T>
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = [];

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
                Func<TState, Exception, string> formatter)
                => Entries.Add((logLevel, formatter(state, exception)));
        }

        // Cancels the loop as soon as the fake runs out of scripted polls, so
        // PollLoopAsync returns deterministically without a timeout.
        private static CancellationToken Stop(FakeCommsClient comms) => comms.DrainToken;

        private static InboundMessage Goal(string runKey, string text, string channelId = null)
            => new() { RunId = runKey, Kind = InboundKind.Goal, Text = text, ChannelId = channelId, ReceivedAtUtc = DateTimeOffset.UtcNow };

        private static InboundMessage Control(string runKey, string text, string channelId = null)
            => new() { RunId = runKey, Kind = InboundKind.Control, Text = text, ChannelId = channelId, ReceivedAtUtc = DateTimeOffset.UtcNow };

        private static InboundMessage Answer(string runKey, string text)
            => new() { RunId = runKey, Kind = InboundKind.Answer, Text = text, ReceivedAtUtc = DateTimeOffset.UtcNow };

        private static InboundMessage AnswerWithShortId(string runKey, string text, string runShortId)
            => new() { RunId = runKey, Kind = InboundKind.Answer, Text = text, RunShortId = runShortId, ReceivedAtUtc = DateTimeOffset.UtcNow };

        private static InboundMessage ChannelAnswer(string text, string channelId, string shortIdHint)
            => new()
            {
                Id = Guid.NewGuid(),
                RunId = Guid.NewGuid().ToString("N"),
                Kind = InboundKind.Answer,
                Text = text,
                ChannelId = channelId,
                RunShortId = shortIdHint,
                ReceivedAtUtc = DateTimeOffset.UtcNow,
            };

        // The real awaiter, sharing the consumer's channel map so a run's question channel
        // and the answer's channel scope agree.
        private static RunInputAwaiter BuildRealAwaiter(IRunChannelMap channelMap)
        {
            var services = new ServiceCollection();
            services.AddScoped<ICommsClient>(_ => new FakeCommsClient());
            var provider = services.BuildServiceProvider();
            return new RunInputAwaiter(
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                new RunTopicMap(),
                channelMap,
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<RunInputAwaiter>.Instance);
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

            public List<(string RunId, string Name, string ChannelId)> CreatedTopics { get; } = [];

            public List<int> ClosedThreadIds { get; } = [];

            public CancellationToken DrainToken => _drain.Token;

            // The consumer polls ALL channels via the 2-arg overload (admin key); each
            // returned InboundMessage carries its own ChannelId.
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

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => PollInboxAsync(after, ct);

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                Notifications.Add(msg);
                return Task.CompletedTask;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException("Inbox consumer never asks for approval.");

            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => CreateTopicAsync(runId, name, null, ct);

            // AB#728: the consumer creates the topic in the run's channel; record it so a
            // routing test can assert the topic landed in the right channel.
            public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
            {
                CreatedTopics.Add((runId, name, channelId));
                if (FailTopicCreate)
                {
                    return Task.FromResult(Comms.Messages.Result<int>.Fail("topic_failed", "Telegram refused the topic."));
                }

                var threadId = ForcedThreadId ?? ++_nextThreadId;
                return Task.FromResult(Comms.Messages.Result<int>.Ok(threadId));
            }

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => CloseTopicAsync(messageThreadId, null, ct);

            public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
            {
                ClosedThreadIds.Add(messageThreadId);
                return Task.FromResult(Comms.Messages.Result.Ok());
            }
        }

        // Records every goal start and the token it was handed, and returns a
        // distinct AQueen run id so stop/status can be correlated. With a Failure
        // set it refuses every start with that error instead (AB#809).
        private sealed class RecordingRunStarter : IInboxRunStarter
        {
            private int _counter;

            public ResultError Failure { get; init; }

            public List<string> StartedGoals { get; } = [];

            public List<string> StartedWorkingDirs { get; } = [];

            public List<string> StartedChannelIds { get; } = [];

            public List<Guid?> StartedMessageIds { get; } = [];

            public List<CancellationToken> IssuedTokens { get; } = [];

            public string LastReturnedRunId { get; private set; }

            public Task<Result<string>> StartAsync(string goal, string workingDir, string channelId, Guid? inboxMessageId, CancellationToken ct)
            {
                StartedGoals.Add(goal);
                StartedWorkingDirs.Add(workingDir);
                StartedChannelIds.Add(channelId);
                StartedMessageIds.Add(inboxMessageId);
                IssuedTokens.Add(ct);
                if (Failure is not null)
                {
                    return Task.FromResult(Result<string>.Fail(Failure.Code, Failure.Message));
                }

                LastReturnedRunId = $"AQUEEN-RUN-{++_counter}";
                return Task.FromResult(Result<string>.Ok(LastReturnedRunId));
            }
        }

        // Records every TryResolve so the Answer-wiring is observable; reports
        // resolved=true (a run was awaiting) by default. The consumer only routes the
        // call. KeyedResolves controls whether the keyed TryResolve "matches" so the
        // single-awaiter fallback path can be exercised.
        private sealed class RecordingInputAwaiter : IRunInputAwaiter
        {
            private readonly bool _keyedResolves;
            private readonly bool _singleResolves;

            public RecordingInputAwaiter(bool keyedResolves = true, bool singleResolves = true)
            {
                _keyedResolves = keyedResolves;
                _singleResolves = singleResolves;
            }

            public List<(string RunId, string Answer)> Resolved { get; } = [];

            public List<string> SingleResolved { get; } = [];

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
                => throw new NotSupportedException("The consumer never awaits; it only resolves.");

            public bool TryResolve(string runId, string answer)
            {
                Resolved.Add((runId, answer));
                return _keyedResolves;
            }

            // Records the single-awaiter fallback. The fake tracks no parked runs, so
            // cross-channel scoping is proven against the real RunInputAwaiter instead.
            public bool TryResolveSingle(string answer, Func<string, bool> inScope, out string runId, out IReadOnlyList<string> awaitingRunIds)
            {
                SingleResolved.Add(answer);
                runId = null;
                awaitingRunIds = [];
                return _singleResolves;
            }

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }

        // Records every Register so the goal-start -> completion-notice wiring is
        // observable, and every NotifyCompleted so the result content can be asserted.
        private sealed class RecordingRunCompletionNotifier : IRunCompletionNotifier
        {
            public List<(string RunId, string Goal)> Registered { get; } = [];

            public List<(string RunId, string Status, string Verdict)> Completed { get; } = [];

            // The active owner-bound run set the consumer scopes /control and short-id
            // /answer to. Empty by default, so tests that never set it are unaffected.
            public IReadOnlyCollection<string> ActiveRunIds { get; init; } = [];

            public void Register(string aqueenRunId, string goal) => Registered.Add((aqueenRunId, goal));

            public IReadOnlyCollection<string> GetRegisteredRunIds() => ActiveRunIds;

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

            public Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request, AQueen.Types.Enums.RunSource source = AQueen.Types.Enums.RunSource.Api, Guid? inboxMessageId = null, string idempotencyKey = null)
                => Task.FromResult(Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage
                {
                    RunId = Guid.NewGuid().ToString(),
                    Status = RunStatus.Pending,
                }));

            public Task<Result<RunMessage>> GetRunByIdempotencyKeyAsync(string idempotencyKey)
                => throw new NotSupportedException("Unused here.");

            public Task<Result<RunMessage>> GetRunAsync(string runId)
                => Task.FromResult(Result<RunMessage>.Ok(new RunMessage
                {
                    RunId = runId,
                    Status = _statuses.GetValueOrDefault(runId, RunStatus.Running),
                }));

            public Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync(string projectId = null, bool activeOnly = false, AQueen.Types.Acceptance.AcceptanceVerdict? verdict = null)
                => Task.FromResult(Result<IReadOnlyList<RunMessage>>.Ok([]));

            public Task<string> GetChannelIdAsync(string runId) => Task.FromResult<string>(null);

            public Task<Result<IReadOnlyList<AQueen.Types.Ledger.ExecutionLedgerEntry>>> GetLedgerAsync(string runId, CancellationToken ct = default)
                => Task.FromResult(Result<IReadOnlyList<AQueen.Types.Ledger.ExecutionLedgerEntry>>.Ok([]));

            public Task<Result<RunAcceptedMessage>> CancelAsync(string runId)
                => throw new NotSupportedException("The consumer cancels via IRunCancellationRegistry, not the facade.");

            public Task<Result> AnswerAsync(string runId, string answer)
                => throw new NotSupportedException("The consumer answers via IRunInputAwaiter, not the facade.");

            public Task<Result<RunContractMessage>> GetContractAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("The consumer never reads run detail.");

            public Task<Result<RunAcceptanceMessage>> GetAcceptanceAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("The consumer never reads run detail.");

            public Task<Result<RunAgentsMessage>> GetAgentsAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("The consumer never reads run detail.");

            public Task<Result<AQueen.Types.Ledger.FeatureProofRecord>> GetFeatureProofAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("Unused here.");

            public Task<Result<RunDiffMessage>> GetDiffAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("The consumer never reads run detail.");

            public Task<Result<RunProgressMessage>> GetProgressAsync(string runId, CancellationToken ct = default)
                => throw new NotSupportedException("The consumer never reads run detail.");
        }
    }
}
