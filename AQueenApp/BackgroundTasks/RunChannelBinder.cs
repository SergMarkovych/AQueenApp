using System.Diagnostics.CodeAnalysis;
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
    // dependency. The steps and their order are the AB#453/#455/#729 /goal sequence,
    // moved here unchanged so the HTTP path binds identically.
    public sealed class RunChannelBinder(
        ICommsClient comms,
        IRunTopicMap topicMap,
        IRunChannelMap channelMap,
        IRunCompletionNotifier completionNotifier,
        IOptions<InboxConsumerOptions> options,
        ILogger<RunChannelBinder> logger) : IRunChannelBinder
    {
        private readonly InboxConsumerOptions _options = options.Value;

        public async Task BindAsync(string aqueenRunId, string goal, string channelId, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(aqueenRunId);

            // AB#729: every later OUTBOUND call for the run (status, completion, topic
            // close, question, approval, progress) routes back to this channel. Keyed by
            // the AQueen run id, the same key the topic map / awaiter / notifier use.
            channelMap.Set(aqueenRunId, channelId);

            // AB#453: a per-run forum topic lets an /answer or /control sent inside it
            // be routed to THIS run by its thread id.
            await CreateRunTopicAsync(aqueenRunId, goal, channelId, ct).ConfigureAwait(false);

            // AB#455: report the run's terminal outcome back to the owner, and ACK now
            // so a run that never asks a question doesn't leave the owner in silence.
            completionNotifier.Register(aqueenRunId, goal);
            await AckAsync(aqueenRunId, goal, channelId, ct).ConfigureAwait(false);
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A topic-create failure must not break the run: it degrades to "
                + "the single-awaiter fallback. The failure is logged and the run continues.")]
        private async Task CreateRunTopicAsync(string aqueenRunId, string goal, string channelId, CancellationToken ct)
        {
            try
            {
                // AB#728: create the topic in the run's own channel (null/empty => the
                // Comms default channel, i.e. unchanged single-channel behavior).
                var result = await comms.CreateTopicAsync(aqueenRunId, TopicName(aqueenRunId, goal), channelId, ct).ConfigureAwait(false);

                if (result.IsSuccess)
                {
                    topicMap.Set(aqueenRunId, result.Value);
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
                logger.LogWarning(ex, "Topic creation threw for run {RunId}; continuing without a topic.", aqueenRunId);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A start ack that fails to reach the owner must not fail the run start.")]
        private async Task AckAsync(string aqueenRunId, string goal, string channelId, CancellationToken ct)
        {
            var text = $"Started run {RunText.ShortId(aqueenRunId)} on: {RunText.TruncateGoal(goal)}";
            try
            {
                // AB#729: ack on the run's channel; fall back to the configured single
                // ChannelId when none was given (single-channel deployment).
                var replyChannelId = string.IsNullOrEmpty(channelId) ? _options.ChannelId : channelId;
                await comms.NotifyAsync(
                    new NotifyMessage { Text = text, ChannelId = replyChannelId, Severity = Severity.Info },
                    ct).ConfigureAwait(false);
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

        // Telegram forum topic name: short run id + a goal slice so the owner can tell
        // concurrent runs apart in the topic list.
        private static string TopicName(string aqueenRunId, string goal)
        {
            var label = RunText.ShortId(aqueenRunId);
            return string.IsNullOrWhiteSpace(goal) ? $"Run {label}" : $"Run {label}: {RunText.TruncateGoal(goal)}";
        }
    }
}
