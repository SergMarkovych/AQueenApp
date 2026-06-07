using AQueen.App.BackgroundTasks;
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
            var resolved = awaiter.TryResolveSingle("staging");
            var answer = await awaiting.ConfigureAwait(false);

            // Assert — the lone awaiter completed with exactly the supplied answer.
            Assert.IsTrue(resolved, "TryResolveSingle should resolve the only awaiting run.");
            Assert.AreEqual("staging", answer);
        }

        [TestMethod]
        public void TryResolveSingle_ZeroAwaiters_ReturnsFalse()
        {
            // Retrieve — nothing is parked.
            var comms = new FakeCommsClient();
            var awaiter = Build(comms);

            // Capture + Assert — no awaiting run, so the fallback is a no-op.
            Assert.IsFalse(awaiter.TryResolveSingle("orphan-answer"));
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
            var resolved = awaiter.TryResolveSingle("ambiguous");

            // Assert — false, and neither await completed (both still pending).
            Assert.IsFalse(resolved, "TryResolveSingle must refuse to guess when two runs are awaiting.");
            Assert.IsFalse(awaitingA.IsCompleted, "Run A must remain awaiting.");
            Assert.IsFalse(awaitingB.IsCompleted, "Run B must remain awaiting.");

            // Cleanup — resolve both by key so the parked awaits don't dangle.
            awaiter.TryResolve("run-A", "a");
            awaiter.TryResolve("run-B", "b");
            await Task.WhenAll(awaitingA, awaitingB).ConfigureAwait(false);
        }

        // Real ServiceScopeFactory so the awaiter's per-send scope-resolve of the
        // scoped ICommsClient is exercised, not bypassed.
        private static IRunInputAwaiter Build(ICommsClient comms)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            var provider = services.BuildServiceProvider();

            return new RunInputAwaiter(
                provider.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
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
        }
    }
}
