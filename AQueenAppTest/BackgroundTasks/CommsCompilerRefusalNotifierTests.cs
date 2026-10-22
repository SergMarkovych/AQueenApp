using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Tests.Engine;
using Comms.Dto;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // ADR-0022 owner decision 7: the governance_weakening review notice reaches the owner for any
    // run origin and says the run stays refused. Plus the control-plane marker every step reader
    // filters on.
    [TestClass]
    public class CommsCompilerRefusalNotifierTests
    {
        [TestMethod]
        public async Task UnmappedRun_GetsTheNoticeOnTheOwnerChannel_WithTheReasonCode()
        {
            // Retrieve
            var comms = new CompilerLiveTests.RecordingComms();
            var notifier = Build(comms);

            // Capture
            var delivered = await notifier.NotifyRefusalAsync("run-1", CompileRefusalCode.GovernanceWeakening, "intent asks to weaken governance (matched 'skip the tests')", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(delivered);
            var sent = comms.Sent.Single();
            Assert.AreEqual("owner", sent.ChannelId, "an HTTP run has no channel of its own, so the owner channel gets it");
            StringAssert.Contains(sent.Text, "governance_weakening");
            StringAssert.Contains(sent.Text, "stays refused");
            StringAssert.Contains(sent.Text, "no reply reopens it");
        }

        [TestMethod]
        public async Task MappedRun_GetsTheNoticeOnItsOwnChannel()
        {
            // Retrieve
            var comms = new CompilerLiveTests.RecordingComms();
            var channels = new RunChannelMap();
            channels.Set("run-2", "project-chat");
            var notifier = Build(comms, channels);

            // Capture
            await notifier.NotifyRefusalAsync("run-2", CompileRefusalCode.GovernanceWeakening, "draft redefines the harness-pinned criterion 'ref-tests-pass'", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("project-chat", comms.Sent.Single().ChannelId);
        }

        [TestMethod]
        public async Task CommsDown_ReturnsFalse_AndDoesNotThrow()
        {
            // Retrieve
            var notifier = Build(new DownComms());

            // Capture
            var delivered = await notifier.NotifyRefusalAsync("run-3", CompileRefusalCode.GovernanceWeakening, "detail", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(delivered);
        }

        [TestMethod]
        public void ControlPlaneMarker_SelectsOnlyTheCompilersStepZeroEvents()
        {
            // Retrieve
            var control = Entry(0, ControlPlaneLedger.CompilerActorId);
            var antStep = Entry(1, "ide-ant");
            var stepZeroOtherActor = Entry(0, "ide-ant");

            // Capture
            var steps = ControlPlaneLedger.ExecutionSteps([control, antStep, stepZeroOtherActor]);

            // Assert
            Assert.IsTrue(ControlPlaneLedger.IsControlPlane(control));
            Assert.IsFalse(ControlPlaneLedger.IsControlPlane(antStep));
            Assert.IsFalse(ControlPlaneLedger.IsControlPlane(stepZeroOtherActor));
            CollectionAssert.AreEqual(new[] { antStep, stepZeroOtherActor }, steps.ToArray());
        }

        private static ExecutionLedgerEntry Entry(int step, string actor)
        {
            var payload = JsonSerializer.SerializeToElement(new { });
            return new ExecutionLedgerEntry(
                Ulid.New(), Ulid.New(), Ulid.Empty, Ulid.Empty, step, actor,
                new Observation("x", payload), new Interpretation("x", []), new AgentAction(ActionKind.RunTests, payload), [],
                new Expectation("x", payload), new ActionResult(ActionResultStatus.Ok, payload, null, 0),
                new Verification(VerificationStatus.Pass, "x", []), 1m, new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        }

        private static CommsCompilerRefusalNotifier Build(ICommsClient comms, IRunChannelMap channels = null)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => comms);
            var provider = services.BuildServiceProvider();
            return new CommsCompilerRefusalNotifier(
                provider.GetRequiredService<IServiceScopeFactory>(),
                new RunTopicMap(),
                channels ?? new RunChannelMap(),
                Options.Create(new InboxConsumerOptions { Enabled = true, ChannelId = "owner" }),
                NullLogger<CommsCompilerRefusalNotifier>.Instance);
        }

        private sealed class DownComms : ICommsClient
        {
            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
                => throw new HttpRequestException("connection refused");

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
