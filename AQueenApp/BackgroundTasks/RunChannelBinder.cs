using System.Diagnostics.CodeAnalysis;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Types.Configurations;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // Default IRunChannelBinder (AB#806). Scoped: it takes the scoped ICommsClient
    // directly and touches only singleton maps/registries, so each caller's scope (an
    // inbox message scope or an HTTP request) gets its own instance with no captive
    // dependency. The steps are the AB#453/#455/#729 /goal sequence, except that the
    // completion registration now comes FIRST (see BindAsync).
    public sealed class RunChannelBinder(
        ICommsClient comms,
        IRunTopicMap topicMap,
        IRunChannelMap channelMap,
        IRunCompletionNotifier completionNotifier,
        IRunIndex runIndex,
        IRunBindingStore bindingStore,
        IOptions<InboxConsumerOptions> options,
        ILogger<RunChannelBinder> logger) : IRunChannelBinder
    {
        // Every Comms call the binder makes is bounded, so a hung Comms cannot hold
        // POST /api/runs (called with CancellationToken.None) or the inbox loop. A
        // timeout is a best-effort failure like any other Comms failure here.
        internal static readonly TimeSpan CommsCallTimeout = TimeSpan.FromSeconds(10);

        private readonly InboxConsumerOptions _options = options.Value;

        public async Task BindAsync(string aqueenRunId, string goal, string channelId, CancellationToken ct)
        {
            Record(aqueenRunId, goal, channelId);
            await AnnounceAsync(aqueenRunId, goal, channelId, ct).ConfigureAwait(false);
        }

        public void Record(string aqueenRunId, string goal, string channelId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(aqueenRunId);

            // AB#729: every later OUTBOUND call for the run (status, completion, topic
            // close, question, approval, progress) routes back to this channel. Keyed by
            // the AQueen run id, the same key the topic map / awaiter / notifier use. A
            // blank channel is recorded as the configured default so "bound" and
            // "channel" are one fact for /control filtering and progress pings.
            var boundChannelId = RunChannel.Resolve(channelId, _options.ChannelId);

            // ADR-0021 D1: the binding row is the source of truth; the maps are caches
            // rebuilt from it at startup.
            bindingStore.Bind(aqueenRunId, boundChannelId);
            channelMap.Set(aqueenRunId, boundChannelId);

            // AB#455: register for completion reporting BEFORE any awaited Comms call. The
            // run is already enqueued and can finish while the topic is being created;
            // registering late would make the executor's completion notify a no-op.
            completionNotifier.Register(aqueenRunId, goal);
        }

        public async Task AnnounceAsync(string aqueenRunId, string goal, string channelId, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(aqueenRunId);
            var boundChannelId = RunChannel.Resolve(channelId, _options.ChannelId);

            // AB#857: announced after it ended (POST /api/runs announces in the background),
            // the run gets its result only: a topic and a "Started" ack now would follow its
            // "finished" notice.
            if (IsFinished(runIndex.Get(aqueenRunId)))
            {
                await ReportIfAlreadyTerminalAsync(aqueenRunId, boundChannelId, ct).ConfigureAwait(false);
                return;
            }

            // AB#453: a per-run forum topic lets an /answer or /control sent inside it
            // be routed to THIS run by its (channel, thread id).
            await CreateRunTopicAsync(aqueenRunId, goal, channelId, boundChannelId, ct).ConfigureAwait(false);

            // ACK now so a run that never asks a question doesn't leave the owner in silence.
            await AckAsync(aqueenRunId, goal, boundChannelId, ct).ConfigureAwait(false);

            await ReportIfAlreadyTerminalAsync(aqueenRunId, boundChannelId, ct).ConfigureAwait(false);
        }

        // The run may have reached a terminal state before or during binding. If the
        // executor's completion notify ran before Register, nobody reported it: deliver
        // the notice now through the notifier's normal path (which also unregisters it
        // and closes the topic). If the executor reported mid-bind, the notify below is
        // a no-op but the topic created after its cleanup is still open — close it.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A late completion notice or topic close is best-effort; its "
                + "failure must not fail the run start.")]
        private async Task ReportIfAlreadyTerminalAsync(string aqueenRunId, string boundChannelId, CancellationToken ct)
        {
            var record = runIndex.Get(aqueenRunId);
            if (!IsFinished(record))
            {
                return;
            }

            var (status, verdict) = RunCompletionReport.For(record);

            try
            {
                using var bounded = Bounded(ct);
                await completionNotifier.NotifyCompletedAsync(aqueenRunId, status, verdict, bounded.Token).ConfigureAwait(false);
                logger.LogInformation("Run {RunId} was already {Status} when bound; completion reported now.", aqueenRunId, status);

                if (topicMap.GetThreadId(aqueenRunId) is int lateThreadId)
                {
                    var result = await comms.CloseTopicAsync(lateThreadId, boundChannelId, bounded.Token).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        logger.LogWarning("Could not close late topic {ThreadId} for finished run {RunId} ({Code} {Message}).",
                            lateThreadId, aqueenRunId, result.Error?.Code, result.Error?.Message);
                    }
                    else
                    {
                        bindingStore.MarkTopicClosed(aqueenRunId);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Reporting already-finished run {RunId} after binding failed.", aqueenRunId);
            }
            finally
            {
                topicMap.Remove(aqueenRunId);
                channelMap.Remove(aqueenRunId);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A topic-create failure must not break the run: it degrades to "
                + "the single-awaiter fallback. The failure is logged and the run continues.")]
        private async Task CreateRunTopicAsync(
            string aqueenRunId, string goal, string channelId, string boundChannelId, CancellationToken ct)
        {
            try
            {
                // AB#728: create the topic in the run's own channel (null/empty => the
                // Comms default channel, i.e. unchanged single-channel behavior).
                using var bounded = Bounded(ct);
                var result = await comms.CreateTopicAsync(aqueenRunId, TopicName(aqueenRunId, goal), channelId, bounded.Token)
                    .ConfigureAwait(false);

                if (result.IsSuccess && result.Value == 0)
                {
                    // A chat that is not a forum has no topics; Comms reports thread 0.
                    logger.LogInformation("Channel '{ChannelId}' is not a forum; run {RunId} has no topic.", boundChannelId, aqueenRunId);
                }
                else if (result.IsSuccess)
                {
                    topicMap.Set(aqueenRunId, boundChannelId, result.Value);
                    bindingStore.SetTopic(aqueenRunId, result.Value);
                    logger.LogInformation("Created Telegram topic {ThreadId} for run {RunId}.", result.Value, aqueenRunId);
                }
                else
                {
                    logger.LogWarning(
                        "Could not create a Telegram topic for run {RunId} ({Code} {Message}); "
                        + "answers will fall back to single-awaiter routing.",
                        aqueenRunId, result.Error?.Code, result.Error?.Message);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Topic creation failed or timed out for run {RunId}; continuing without a topic.", aqueenRunId);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A start ack that fails to reach the owner must not fail the run start.")]
        private async Task AckAsync(string aqueenRunId, string goal, string boundChannelId, CancellationToken ct)
        {
            var text = $"Started run {RunText.ShortId(aqueenRunId)} on: {RunText.TruncateGoal(goal)}";
            try
            {
                // AB#729: ack on the run's channel (the configured single ChannelId when
                // none was given — single-channel deployment).
                using var bounded = Bounded(ct);
                await comms.NotifyAsync(
                    new NotifyMessage { Text = text, ChannelId = boundChannelId, Severity = Severity.Info },
                    bounded.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to ack run {RunId} start to owner.", aqueenRunId);
            }
        }

        private static bool IsFinished(RunRecord record)
            => record is { Status: RunStatus.Succeeded or RunStatus.Failed or RunStatus.Stopped };

        private static CancellationTokenSource Bounded(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CommsCallTimeout);
            return cts;
        }

        // Telegram forum topic name: short run id + a goal slice so the owner can tell
        // concurrent runs apart in the topic list.
        private static string TopicName(string aqueenRunId, string goal)
        {
            var label = RunText.ShortId(aqueenRunId);
            return string.IsNullOrWhiteSpace(goal) ? $"Run {label}" : $"Run {label}: {RunText.TruncateGoal(goal)}";
        }
    }
}
