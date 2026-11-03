using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using Comms.Helper;
using Comms.Messages;
using Comms.Models;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;

namespace AQueen.Tests.Engine
{
    // T7 / AB#226: CommsApprovalGate maps the Comms Answer to approved/denied and
    // fails closed on every non-confirmation path. Fakes ICommsClient at the
    // HTTP boundary — no network, no Comms service.
    [TestClass]
    public class CommsApprovalGateTests
    {
        // AB#902: the Planner walks the contract's working folder for projects, so it gets an
        // empty folder of its own, never the shared %TEMP% root.
        private string _workingDir;

        [TestInitialize]
        public void Setup() => _workingDir = Directory.CreateTempSubdirectory("aqueen-commsgate-").FullName;

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task Confirm_MapsToApproved()
        {
            var gate = Gate(new FakeCommsClient(AnswerWith(YesNo.Confirm, AnswerOutcome.Answered)));

            var decision = await gate.RequestAsync(Action(), Contract(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(decision.Approved);
            StringAssert.Contains(decision.Reason, "approved");
        }

        [TestMethod]
        public async Task Deny_MapsToDenied()
        {
            var gate = Gate(new FakeCommsClient(AnswerWith(YesNo.Deny, AnswerOutcome.Answered)));

            var decision = await gate.RequestAsync(Action(), Contract(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(decision.Approved);
            StringAssert.Contains(decision.Reason, "approval_denied");
        }

        [TestMethod]
        public async Task ServerTimeoutOutcome_FailsClosed()
        {
            // Comms server-side sweeper resolved the request as TimedOut.
            var gate = Gate(new FakeCommsClient(AnswerWith(null, AnswerOutcome.TimedOut)));

            var decision = await gate.RequestAsync(Action(), Contract(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(decision.Approved);
            StringAssert.Contains(decision.Reason, "approval_timeout");
        }

        [TestMethod]
        public async Task ClientTimeoutException_FailsClosed()
        {
            // Comms client gave up at its MaxTotalWait deadline.
            var gate = Gate(new FakeCommsClient(new TimeoutException("no answer in time")));

            var decision = await gate.RequestAsync(Action(), Contract(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(decision.Approved);
            StringAssert.Contains(decision.Reason, "approval_timeout");
        }

        [TestMethod]
        public async Task TransportException_FailsClosed()
        {
            var gate = Gate(new FakeCommsClient(new HttpRequestException("comms unreachable")));

            var decision = await gate.RequestAsync(Action(), Contract(), CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(decision.Approved);
            StringAssert.Contains(decision.Reason, "approval_error");
        }

        // AB#729: the approval request routes to the run's bound channel; with no
        // binding it falls back to the configured ApprovalOptions.ChannelId.
        [TestMethod]
        public async Task BoundChannel_AsksApprovalOnThatChannel()
        {
            // Retrieve — bind the contract's run to channel "comms".
            var comms = new FakeCommsClient(AnswerWith(YesNo.Confirm, AnswerOutcome.Answered));
            var contract = Contract();
            var channelMap = new RunChannelMap();
            channelMap.Set(contract.RunId.ToString(), "comms");
            var gate = Gate(comms, channelMap);

            // Capture
            await gate.RequestAsync(Action(), contract, CancellationToken.None).ConfigureAwait(false);

            // Assert — the request carried the run's channel, not the "ops" fallback.
            Assert.AreEqual("comms", comms.LastRequest.ChannelId);
        }

        [TestMethod]
        public async Task UnboundChannel_FallsBackToConfiguredApprovalChannel()
        {
            // Retrieve — no channel binding for this run.
            var comms = new FakeCommsClient(AnswerWith(YesNo.Confirm, AnswerOutcome.Answered));
            var gate = Gate(comms);

            // Capture
            await gate.RequestAsync(Action(), Contract(), CancellationToken.None).ConfigureAwait(false);

            // Assert — falls back to ApprovalOptions.ChannelId ("ops").
            Assert.AreEqual("ops", comms.LastRequest.ChannelId);
        }

        private static CommsApprovalGate Gate(ICommsClient client, IRunChannelMap channelMap = null)
            => new(client, channelMap ?? new RunChannelMap(), Options.Create(new ApprovalOptions { ChannelId = "ops", PolicyName = "default" }));

        private static AgentAction Action()
            => new(ActionKind.EditFile, JsonDocument.Parse("""{"path":"src/x.cs"}""").RootElement);

        // The gate only reads contract.ContractId; the real Planner-built
        // contract keeps these tests honest about the production shape.
        private ExecutionContract Contract()
            => ContractFactory.IdeContract(_workingDir);

        private static Answer AnswerWith(ApprovalOption selected, AnswerOutcome outcome)
            => new()
            {
                RequestId = Guid.NewGuid(),
                SelectedOption = selected,
                AnsweredAtUtc = DateTimeOffset.UtcNow,
                Outcome = outcome,
            };

        // Returns a scripted Answer, or throws a scripted exception, on AskAsync.
        private sealed class FakeCommsClient : ICommsClient
        {
            private readonly Answer _answer;
            private readonly Exception _throw;

            public FakeCommsClient(Answer answer) => _answer = answer;

            public FakeCommsClient(Exception toThrow) => _throw = toThrow;

            // The last approval request the gate sent, so channel routing is assertable.
            public ApprovalRequest LastRequest { get; private set; }

            public Task NotifyAsync(NotifyMessage msg, CancellationToken ct) => Task.CompletedTask;

            public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
            {
                LastRequest = request;
                if (_throw is not null)
                {
                    throw _throw;
                }
                return Task.FromResult(_answer);
            }

            public Task<Comms.Dto.InboxPollResult> PollInboxAsync(string after, CancellationToken ct)
                => Task.FromResult(new Comms.Dto.InboxPollResult { Messages = [], NextCursor = after });

            public Task<Comms.Dto.InboxPollResult> PollInboxAsync(string after, string channelId, CancellationToken ct)
                => Task.FromResult(new Comms.Dto.InboxPollResult { Messages = [], NextCursor = after });

            public Task<Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
                => throw new NotSupportedException("The approval gate never creates topics.");

            public Task<Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The approval gate never creates topics.");

            public Task<Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
                => throw new NotSupportedException("The approval gate never closes topics.");

            public Task<Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
                => throw new NotSupportedException("The approval gate never closes topics.");
        }
    }
}
