using System.Collections.Concurrent;
using AQueen.App.Business.Run;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Ledger;
using Comms.Dto;
using Comms.Helper;
using Comms.Models;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#806 shared hand-rolled doubles for the Telegram v1 tests (control routing,
    // progress pings, HTTP-run channel binding). No mocking framework, matching the
    // other BackgroundTasks tests.

    // ICommsClient fake: serves scripted inbox polls in order then signals DrainToken
    // so PollLoopAsync exits; records every Notify and CreateTopic.
    internal sealed class RecordingCommsClient : ICommsClient
    {
        private readonly Queue<InboxPollResult> _scripted;
        private readonly CancellationTokenSource _drain = new();
        private int _nextThreadId = 5000;

        public RecordingCommsClient(params InboxPollResult[] polls)
            => _scripted = new Queue<InboxPollResult>(polls);

        public List<NotifyMessage> Notifications { get; } = [];

        public List<(string RunId, string Name, string ChannelId)> CreatedTopics { get; } = [];

        public List<(int ThreadId, string ChannelId)> ClosedTopics { get; } = [];

        // When set, every created topic gets this thread id (0 = a non-forum chat).
        public int? FixedThreadId { get; set; }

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

        // When set, NotifyAsync never completes until its token is cancelled (a hung Comms).
        public bool HangNotify { get; set; }

        // When set, NotifyAsync fails at once (Comms down) and records nothing.
        public bool FailNotify { get; set; }

        public async Task NotifyAsync(NotifyMessage msg, CancellationToken ct)
        {
            if (HangNotify)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }

            if (FailNotify)
            {
                throw new HttpRequestException("Comms is down");
            }

            Notifications.Add(msg);
        }

        public Task<Answer> AskAsync(ApprovalRequest request, CancellationToken ct)
            => throw new NotSupportedException("Not used by the Telegram v1 paths.");

        public Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, CancellationToken ct)
            => CreateTopicAsync(runId, name, null, ct);

        // When set, CreateTopicAsync for this run never completes until its token is cancelled.
        public string HangTopicForRunId { get; set; }

        public async Task<Comms.Messages.Result<int>> CreateTopicAsync(string runId, string name, string channelId, CancellationToken ct)
        {
            if (runId == HangTopicForRunId)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }

            lock (CreatedTopics)
            {
                CreatedTopics.Add((runId, name, channelId));
                return Comms.Messages.Result<int>.Ok(FixedThreadId ?? ++_nextThreadId);
            }
        }

        public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, CancellationToken ct)
            => CloseTopicAsync(messageThreadId, null, ct);

        public Task<Comms.Messages.Result> CloseTopicAsync(int messageThreadId, string channelId, CancellationToken ct)
        {
            ClosedTopics.Add((messageThreadId, channelId));
            return Task.FromResult(Comms.Messages.Result.Ok());
        }

        public static InboxPollResult Poll(string nextCursor, params InboundMessage[] messages)
            => new() { Messages = messages, NextCursor = nextCursor };
    }

    // IRunFacade stub: StartRunAsync hands back a fixed run id, GetRunAsync reports
    // Running with the seeded goal, GetLedgerAsync serves a per-run mutable ledger so
    // a test can grow it between progress ticks. GetChannelIdAsync reports the started
    // request's ChannelId, as the real facade does for a run without a project.
    internal sealed class TelegramStubRunFacade : IRunFacade
    {
        private readonly ConcurrentDictionary<string, List<ExecutionLedgerEntry>> _ledgers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _goals = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _channels = new(StringComparer.Ordinal);

        public string NextRunId { get; set; } = "01HTTPRUN0000000000000000A";

        public List<RunRequestDto> StartedRequests { get; } = [];

        public int LedgerReads { get; private set; }

        public void SeedGoal(string runId, string goal) => _goals[runId] = goal;

        public void SeedChannel(string runId, string channelId) => _channels[runId] = channelId;

        public void AppendStep(string runId, ExecutionLedgerEntry entry)
            => _ledgers.GetOrAdd(runId, _ => []).Add(entry);

        public Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request, AQueen.Types.Enums.RunSource source = AQueen.Types.Enums.RunSource.Api, Guid? inboxMessageId = null, string idempotencyKey = null)
        {
            StartedRequests.Add(request);
            if (request?.ChannelId is not null)
            {
                _channels[NextRunId] = request.ChannelId;
            }

            return Task.FromResult(Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage
            {
                RunId = NextRunId,
                Status = RunStatus.Pending,
            }));
        }

        public Task<Result<RunMessage>> GetRunByIdempotencyKeyAsync(string idempotencyKey)
            => throw new NotSupportedException("Unused here.");

        public Task<Result<RunMessage>> GetRunAsync(string runId)
            => Task.FromResult(Result<RunMessage>.Ok(new RunMessage
            {
                RunId = runId,
                Status = RunStatus.Running,
                Goal = _goals.GetValueOrDefault(runId),
            }));

        public Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync(string projectId = null, bool activeOnly = false, AQueen.Types.Acceptance.AcceptanceVerdict? verdict = null)
            => Task.FromResult(Result<IReadOnlyList<RunMessage>>.Ok([]));

        public Task<string> GetChannelIdAsync(string runId) => Task.FromResult(_channels.GetValueOrDefault(runId));

        public Task<Result<RunAcceptedMessage>> CancelAsync(string runId)
            => throw new NotSupportedException("Telegram paths cancel via IRunCancellationRegistry, not the facade.");

        public Task<Result> AnswerAsync(string runId, string answer)
            => throw new NotSupportedException("Telegram paths answer via IRunInputAwaiter, not the facade.");

        public Task<Result<IReadOnlyList<ExecutionLedgerEntry>>> GetLedgerAsync(string runId, CancellationToken ct = default)
        {
            LedgerReads++;
            IReadOnlyList<ExecutionLedgerEntry> entries = _ledgers.TryGetValue(runId, out var list) ? [.. list] : [];
            return Task.FromResult(Result<IReadOnlyList<ExecutionLedgerEntry>>.Ok(entries));
        }

        public Task<Result<RunContractMessage>> GetContractAsync(string runId, CancellationToken ct = default)
            => throw new NotSupportedException("Telegram paths never read run detail.");

        public Task<Result<RunAcceptanceMessage>> GetAcceptanceAsync(string runId, CancellationToken ct = default)
            => throw new NotSupportedException("Telegram paths never read run detail.");

        public Task<Result<RunAgentsMessage>> GetAgentsAsync(string runId, CancellationToken ct = default)
            => throw new NotSupportedException("Telegram paths never read run detail.");

        public Task<Result<AQueen.Types.Ledger.FeatureProofRecord>> GetFeatureProofAsync(string runId, CancellationToken ct = default)
            => throw new NotSupportedException("Unused here.");

        public Task<Result<RunDiffMessage>> GetDiffAsync(string runId, CancellationToken ct = default)
            => throw new NotSupportedException("Telegram paths never read run detail.");

        public Task<Result<RunProgressMessage>> GetProgressAsync(string runId, CancellationToken ct = default)
            => throw new NotSupportedException("Telegram paths never read run detail.");
    }
}
