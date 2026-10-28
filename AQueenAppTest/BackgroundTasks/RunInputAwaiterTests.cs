using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Exceptions;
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
    // AB#438: the run-input awaiter is the pause/resume rendezvous. A run parks on
    // AwaitAnswerAsync (sending the question to the owner via Comms); the inbox
    // consumer resolves it with TryResolve when the owner's /answer arrives.
    // Real DI scope factory + a hand-rolled fake ICommsClient (no mocking frameworks).
    // TimeProvider.System is used throughout (the suite's convention); the timeout
    // test uses a short real timeout so it stays deterministic without a fake-clock
    // NuGet dependency.
    [TestClass]
    public class RunInputAwaiterTests
    {
        [TestMethod]
        public async Task AwaitAnswerAsync_SendsQuestionToOwnerViaNotify()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);
            const string question = "Which environment should I deploy to?";

            // Capture — park the await, then resolve it so the call completes.
            var awaiting = awaiter.AwaitAnswerAsync("run-1", question, TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            awaiter.TryResolve("run-1", "staging");
            await awaiting.ConfigureAwait(false);

            // Assert — the owner received the exact question text.
            Assert.AreEqual(1, comms.Notifications.Count);
            Assert.AreEqual(question, comms.Notifications[0].Text);
        }

        [TestMethod]
        public async Task TryResolve_CompletesPendingAwait_WithTheAnswer()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-7", "Pick a colour?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            var resolved = awaiter.TryResolve("run-7", "blue");
            var answer = await awaiting.ConfigureAwait(false);

            // Assert — the awaiting task returned exactly what TryResolve supplied.
            Assert.IsTrue(resolved, "TryResolve should report it completed a pending await.");
            Assert.AreEqual("blue", answer);
        }

        [TestMethod]
        public async Task Timeout_FaultsTheAwait_AndCleansUpTheSlot()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);
            var timeout = TimeSpan.FromMilliseconds(50);

            // Capture + Assert — safe-pause: it throws TimeoutException (never a
            // guessed answer) when no answer arrives within the timeout.
            await Assert.ThrowsExactlyAsync<TimeoutException>(
                () => awaiter.AwaitAnswerAsync("run-9", "Anything?", timeout, CancellationToken.None))
                .ConfigureAwait(false);

            // And the slot was released: a late TryResolve finds nothing to resolve.
            Assert.IsFalse(awaiter.TryResolve("run-9", "too-late"),
                "After timeout the awaiter slot must be removed (no stale TCS).");
        }

        [TestMethod]
        public void TryResolve_UnknownRunId_ReturnsFalse()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture + Assert — nothing parked for this id, so it's a no-op.
            Assert.IsFalse(awaiter.TryResolve("never-awaited", "x"));
        }

        [TestMethod]
        public async Task TryResolveSingle_LoneAwaiter_ResolvesItWithTheAnswer()
        {
            // Retrieve — AB#451: exactly one run is parked awaiting input.
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-solo", "Which env?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            var resolved = awaiter.TryResolveSingle("staging", AnyRun, out var runId, out _);
            var answer = await awaiting.ConfigureAwait(false);

            // Assert — the lone awaiter completed with exactly the supplied answer.
            Assert.IsTrue(resolved, "TryResolveSingle should resolve the only awaiting run.");
            Assert.AreEqual("run-solo", runId);
            Assert.AreEqual("staging", answer);
        }

        // AB#840: only in-scope runs count. Two are parked, one is in scope, so the
        // fallback resolves that one and leaves the out-of-scope run parked.
        [TestMethod]
        public async Task TryResolveSingle_OneOfTwoAwaitersInScope_ResolvesOnlyTheInScopeRun()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);
            var inScope = awaiter.AwaitAnswerAsync("run-here", "Q here?", TimeSpan.FromMinutes(5), CancellationToken.None);
            var outOfScope = awaiter.AwaitAnswerAsync("run-there", "Q there?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 2).ConfigureAwait(false);

            // Capture
            var resolved = awaiter.TryResolveSingle("staging", id => id == "run-here", out var runId, out var awaitingRunIds);

            // Assert
            Assert.IsTrue(resolved);
            Assert.AreEqual("run-here", runId);
            CollectionAssert.AreEqual(new[] { "run-here" }, awaitingRunIds.ToList());
            Assert.AreEqual("staging", await inScope.ConfigureAwait(false));
            Assert.IsFalse(outOfScope.IsCompleted, "The out-of-scope run must remain awaiting.");

            // Cleanup
            awaiter.TryResolve("run-there", "x");
            await outOfScope.ConfigureAwait(false);
        }

        [TestMethod]
        public void TryResolveSingle_ZeroAwaiters_ReturnsFalse()
        {
            // Retrieve — nothing is parked.
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture + Assert — no awaiting run, so the fallback is a no-op.
            Assert.IsFalse(awaiter.TryResolveSingle("orphan-answer", AnyRun, out var runId, out var awaitingRunIds));
            Assert.IsNull(runId);
            Assert.AreEqual(0, awaitingRunIds.Count);
        }

        [TestMethod]
        public async Task TryResolveSingle_TwoAwaiters_ReturnsFalse_AndResolvesNothing()
        {
            // Retrieve — two runs awaiting input: the answer is ambiguous.
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture
            var awaitingA = awaiter.AwaitAnswerAsync("run-A", "Q for A?", TimeSpan.FromMinutes(5), CancellationToken.None);
            var awaitingB = awaiter.AwaitAnswerAsync("run-B", "Q for B?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 2).ConfigureAwait(false);
            var resolved = awaiter.TryResolveSingle("ambiguous", AnyRun, out _, out var awaitingRunIds);

            // Assert — false, and neither await completed (both still pending).
            Assert.IsFalse(resolved, "TryResolveSingle must refuse to guess when two runs are awaiting.");
            Assert.AreEqual(2, awaitingRunIds.Count, "Both awaiting runs are reported so the caller can list them.");
            Assert.IsFalse(awaitingA.IsCompleted, "Run A must remain awaiting.");
            Assert.IsFalse(awaitingB.IsCompleted, "Run B must remain awaiting.");

            // Cleanup — resolve both by key so the parked awaits don't dangle.
            awaiter.TryResolve("run-A", "a");
            awaiter.TryResolve("run-B", "b");
            await Task.WhenAll(awaitingA, awaitingB).ConfigureAwait(false);
        }

        // AB#453: when the run has a forum topic, the question is threaded into it so
        // the owner's reply carries that thread id back.
        [TestMethod]
        public async Task AwaitAnswerAsync_WithTopic_ThreadsQuestionIntoTheTopic()
        {
            // Retrieve — a run with a known topic thread.
            var comms = new FakeCommsClient();
            var topicMap = new RunTopicMap();
            topicMap.Set("run-topic", "owner", 4242);
            var awaiter = Build(comms, topicMap);

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-topic", "Which env?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            awaiter.TryResolve("run-topic", "staging");
            await awaiting.ConfigureAwait(false);

            // Assert — the question went out threaded into the run's topic.
            Assert.AreEqual(4242, comms.Notifications[0].MessageThreadId,
                "The question must be threaded into the run's forum topic.");
        }

        // AB#729: when the run is bound to a channel, its question goes out on THAT
        // channel; an unbound run falls back to the configured single ChannelId.
        [TestMethod]
        public async Task AwaitAnswerAsync_BoundChannel_AsksOnThatChannel()
        {
            // Retrieve — a run bound to channel "comms".
            var comms = new FakeCommsClient();
            var channelMap = new RunChannelMap();
            channelMap.Set("run-chan", "comms");
            var awaiter = Build(comms, topicMap: null, channelMap: channelMap);

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-chan", "Which env?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            awaiter.TryResolve("run-chan", "staging");
            await awaiting.ConfigureAwait(false);

            // Assert — the question routed to the run's channel, not the "owner" fallback.
            Assert.AreEqual("comms", comms.Notifications[0].ChannelId);
        }

        // AB#729: an unbound run falls back to the configured single ChannelId.
        [TestMethod]
        public async Task AwaitAnswerAsync_UnboundChannel_AsksOnConfiguredChannel()
        {
            // Retrieve — no channel binding for this run.
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-unbound", "Which env?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            awaiter.TryResolve("run-unbound", "staging");
            await awaiting.ConfigureAwait(false);

            // Assert — falls back to the configured "owner" channel.
            Assert.AreEqual("owner", comms.Notifications[0].ChannelId);
        }

        // AB#453: a run with no topic threads to null (the group root) — harmless.
        [TestMethod]
        public async Task AwaitAnswerAsync_NoTopic_SendsWithNullThreadId()
        {
            // Retrieve — no topic registered for this run.
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-no-topic", "Which env?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            awaiter.TryResolve("run-no-topic", "staging");
            await awaiting.ConfigureAwait(false);

            // Assert — no thread id, so it routes to the group root.
            Assert.IsNull(comms.Notifications[0].MessageThreadId,
                "With no topic the question must carry a null thread id.");
        }

        // AB#518: a Comms outage when sending the question (NotifyAsync throws, e.g.
        // HttpRequestException "connection refused" because the Comms service is down)
        // must NOT crash the run — that exception once propagated out of the run and
        // crashed RunExecutionService, leaving the run failed with no outcome.json.
        // It must ALSO fail-fast: an undelivered question has zero chance of an answer,
        // so AwaitAnswerAsync must reach the safe-pause signal (TimeoutException) PROMPTLY
        // rather than park the serial executor for the whole answer timeout. The timeout
        // here is deliberately large (1 hour) so a pass proves the fail-fast path, not a
        // race against an expiring timer.
        [TestMethod]
        public async Task AwaitAnswerAsync_CommsOutageOnSend_FailFastsToSafePause_WellUnderTimeout()
        {
            // Retrieve — a Comms client that throws on every NotifyAsync (service down).
            var comms = new ThrowingCommsClient(
                new HttpRequestException("Connection refused (localhost:5080)"));
            var awaiter = Build(comms);

            // Capture — a 1-hour timeout; the run must NOT park on it. The send fails,
            // so the await must reach safe-pause immediately. Measure the elapsed time.
            var hourTimeout = TimeSpan.FromHours(1);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ex = await Assert.ThrowsExactlyAsync<QuestionUndeliveredException>(
                () => awaiter.AwaitAnswerAsync("run-outage", "Which env?", hourTimeout, CancellationToken.None))
                .ConfigureAwait(false);
            sw.Stop();

            // Assert — safe-paused promptly (well under the configured 1h timeout),
            // proving it fail-fasted on the failed send instead of parking the executor.
            Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(5),
                $"Expected a prompt fail-fast safe-pause; took {sw.Elapsed.TotalSeconds:0.#}s.");
            Assert.IsTrue(ex.Message.Contains("could not be delivered", StringComparison.Ordinal),
                "The safe-pause must be attributed to the undelivered question.");
            Assert.IsInstanceOfType<TimeoutException>(ex, "AB#866: still the one safe-pause signal every await handles.");

            // And the slot was released: a late TryResolve finds nothing to resolve.
            Assert.IsFalse(awaiter.TryResolve("run-outage", "too-late"),
                "After a fail-fast safe-pause the awaiter slot must be removed.");
        }

        // AB#805: the question is visible to the web UI while its Telegram delivery is
        // still in flight. If the owner answers in the UI and the delivery then fails,
        // the run must take the real answer, not safe-pause.
        [TestMethod]
        public async Task AwaitAnswerAsync_AnsweredInUiWhileSendFails_ReturnsTheAnswer()
        {
            // Retrieve — the send fails, but only after the UI resolved the parked slot.
            IRunInputAwaiter awaiter = null;
            var comms = new ThrowingCommsClient(new HttpRequestException("Connection refused"))
            {
                BeforeThrow = () => awaiter.TryResolve("run-ui", "staging"),
            };
            awaiter = Build(comms);

            // Capture
            var answer = await awaiter.AwaitAnswerAsync("run-ui", "Which env?", TimeSpan.FromHours(1), CancellationToken.None)
                .ConfigureAwait(false);

            // Assert
            Assert.AreEqual("staging", answer, "An answer that arrived during a failed send must be returned.");
            Assert.IsFalse(awaiter.TryGetPendingQuestion("run-ui", out _), "The slot must be released.");
        }

        // ICommsClient fake that throws on NotifyAsync to simulate a Comms outage.
        // BeforeThrow runs first, to model something happening while the send is in flight.
        private sealed class ThrowingCommsClient(Exception toThrow) : ICommsClient
        {
            public Action BeforeThrow { get; init; }

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                BeforeThrow?.Invoke();
                throw toThrow;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => throw new NotSupportedException();

            public Task<Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
                => throw new NotSupportedException();
        }

        [TestMethod]
        public async Task TryGetPendingQuestion_WhileParked_ReturnsTheQuestion()
        {
            // Retrieve — AB#805: the web UI reads what a parked run is waiting on.
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-q", "Which env?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            var found = awaiter.TryGetPendingQuestion("run-q", out var question);
            awaiter.TryResolve("run-q", "staging");
            await awaiting.ConfigureAwait(false);

            // Assert — the exact question text is exposed while the run is parked.
            Assert.IsTrue(found, "A parked run must report its pending question.");
            Assert.AreEqual("Which env?", question);
        }

        [TestMethod]
        public async Task TryGetPendingQuestion_AfterResolve_IsCleared()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture — read immediately after TryResolve (before the awaiter's finally
            // has necessarily released the slot) and again once the await completed.
            var awaiting = awaiter.AwaitAnswerAsync("run-r", "Which env?", TimeSpan.FromMinutes(5), CancellationToken.None);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            awaiter.TryResolve("run-r", "staging");
            var foundRightAfterResolve = awaiter.TryGetPendingQuestion("run-r", out var questionRightAfterResolve);
            await awaiting.ConfigureAwait(false);
            var foundAfterAwait = awaiter.TryGetPendingQuestion("run-r", out var questionAfterAwait);

            // Assert — an answered question is never reported as still pending.
            Assert.IsFalse(foundRightAfterResolve, "An answered question must not stay pending.");
            Assert.IsNull(questionRightAfterResolve);
            Assert.IsFalse(foundAfterAwait, "The slot must be released once the await completes.");
            Assert.IsNull(questionAfterAwait);
        }

        [TestMethod]
        public async Task TryGetPendingQuestion_AfterTimeout_IsCleared()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture
            await Assert.ThrowsExactlyAsync<TimeoutException>(
                () => awaiter.AwaitAnswerAsync("run-t", "Anything?", TimeSpan.FromMilliseconds(50), CancellationToken.None))
                .ConfigureAwait(false);
            var found = awaiter.TryGetPendingQuestion("run-t", out var question);

            // Assert — a timed-out question is gone, never left dangling for the UI.
            Assert.IsFalse(found, "A timed-out question must be cleared.");
            Assert.IsNull(question);
        }

        [TestMethod]
        public async Task TryGetPendingQuestion_AfterCancellation_IsCleared()
        {
            // Retrieve
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);
            using var cts = new CancellationTokenSource();

            // Capture
            var awaiting = awaiter.AwaitAnswerAsync("run-c", "Anything?", TimeSpan.FromMinutes(5), cts.Token);
            await WaitUntilAsync(() => comms.Notifications.Count == 1).ConfigureAwait(false);
            await cts.CancelAsync().ConfigureAwait(false);
#pragma warning disable VSTHRD003 // deliberately awaiting the AwaitAnswerAsync started above
            await Assert.ThrowsAsync<OperationCanceledException>(() => awaiting).ConfigureAwait(false);
#pragma warning restore VSTHRD003
            var found = awaiter.TryGetPendingQuestion("run-c", out var question);

            // Assert
            Assert.IsFalse(found, "A cancelled await must clear its question.");
            Assert.IsNull(question);
        }

        [TestMethod]
        public void TryGetPendingQuestion_UnknownRunId_ReturnsFalse()
        {
            // Retrieve
            var awaiter = Build(new FakeCommsClient());

            // Capture + Assert
            Assert.IsFalse(awaiter.TryGetPendingQuestion("never-awaited", out var question));
            Assert.IsNull(question);
        }

        // Real ServiceScopeFactory so the awaiter's per-send scope-resolve of the
        // scoped ICommsClient is exercised, not bypassed.
        // Scope that admits every run: exercises the single-awaiter count on its own.
        private static bool AnyRun(string runId) => true;

        private static IRunInputAwaiter Build(ICommsClient comms, IRunTopicMap topicMap = null, IRunChannelMap channelMap = null)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            var provider = services.BuildServiceProvider();

            return new RunInputAwaiter(
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                topicMap ?? new RunTopicMap(),
                channelMap ?? new RunChannelMap(),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<RunInputAwaiter>.Instance);
        }

        // Spins until the predicate holds or a generous wall-clock budget elapses.
        // Used only to observe the question reaching the fake before resolving.
        private static async Task WaitUntilAsync(Func<bool> predicate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!predicate() && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5).ConfigureAwait(false);
            }

            Assert.IsTrue(predicate(), "Condition was not met within the wait budget.");
        }

        // ICommsClient fake: records NotifyAsync calls; the inbox/approval surfaces
        // are unused here.
        private sealed class FakeCommsClient : ICommsClient
        {
            public List<NotifyMessage> Notifications { get; } = [];

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
            {
                Notifications.Add(msg);
                return Task.CompletedTask;
            }

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never asks for yes/no approval.");

            public Task<InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never polls the inbox.");

            public Task<InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never polls the inbox.");

            public Task<Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never creates topics.");

            public Task<Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never creates topics.");

            public Task<Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never closes topics.");

            public Task<Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The awaiter never closes topics.");
        }
    }
}
