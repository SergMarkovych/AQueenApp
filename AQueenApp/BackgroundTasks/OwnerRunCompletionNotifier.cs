using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using AQueen.App.Data.Runs;
using AQueen.Types.Configurations;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // Default IRunCompletionNotifier (AB#455). Singleton, mirroring IRunInputAwaiter:
    // both ends of the rendezvous live in singletons that outlive any request scope —
    // the inbox consumer (a hosted service) registers on start, RunExecutionService
    // (a hosted service) reports on finish. The owner ChannelId comes from
    // InboxConsumerOptions, the same source AskOwner routes through, so the result
    // lands in the same Telegram channel as the ack and the questions.
    //
    // ICommsClient is scoped, so it is resolved lazily per-notify through the
    // injected scope factory (the RunInputAwaiter.SendQuestionAsync pattern), never
    // captured as a captive scoped dependency.
    //
    // ADR-0021: the owner-bound set is a cache over IRunBindingStore. A delivered
    // notice is recorded there, so the startup reconcile never sends it again.
    public sealed class OwnerRunCompletionNotifier(
        IServiceScopeFactory scopeFactory,
        IRunTopicMap topicMap,
        IRunChannelMap channelMap,
        IRunBindingStore bindingStore,
        IOptions<InboxConsumerOptions> options,
        ILogger<OwnerRunCompletionNotifier> logger) : IRunCompletionNotifier
    {
        private readonly InboxConsumerOptions _options = options.Value;

        // Owner-originated run ids -> the goal text, so the result message can echo
        // a short slice of what the owner asked for. ConcurrentDictionary: the
        // consumer poll loop and the executor touch it concurrently.
        private readonly ConcurrentDictionary<string, string> _ownerRuns = new(StringComparer.Ordinal);

        public void Register(string aqueenRunId, string goal)
        {
            if (string.IsNullOrWhiteSpace(aqueenRunId))
            {
                return;
            }

            _ownerRuns[aqueenRunId] = goal ?? string.Empty;
        }

        public IReadOnlyCollection<string> GetRegisteredRunIds() => [.. _ownerRuns.Keys];

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A completion notify that fails to reach the owner must not "
                + "crash the run executor's drain loop; the failure is logged.")]
        public async Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
        {
            // Remove on report so a run is announced once. A run not in the map is an
            // HTTP-started run (never registered): no owner to notify, no-op.
            if (string.IsNullOrWhiteSpace(aqueenRunId) || !_ownerRuns.TryRemove(aqueenRunId, out _))
            {
                return;
            }

            var text = string.IsNullOrWhiteSpace(verdict)
                ? $"Run {ShortId(aqueenRunId)} finished: {status}"
                : $"Run {ShortId(aqueenRunId)} finished: {status} - {Truncate(verdict)}";

            // AB#729: route the result back to the run's own channel (the channel its
            // goal arrived on), falling back to the configured single ChannelId for an
            // unmapped run (HTTP-started, or single-channel deployment).
            var channelId = channelMap.Get(aqueenRunId);
            if (string.IsNullOrEmpty(channelId))
            {
                channelId = _options.ChannelId;
            }

            try
            {
                using var scope = scopeFactory.CreateScope();
                var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
                await comms.NotifyAsync(
                    new NotifyMessage
                    {
                        Text = text,
                        ChannelId = channelId,
                        Severity = Severity.Info,
                        MessageThreadId = topicMap.GetThreadId(aqueenRunId),
                    },
                    ct).ConfigureAwait(false);
                RecordNotified(aqueenRunId);
                logger.LogInformation("Reported run {RunId} completion to owner on channel '{ChannelId}': {Status}.",
                    aqueenRunId, channelId, status);

                // AB#453: the run is over — close its forum topic (best-effort) and drop
                // the correlation. Done after the result notify so the owner still gets
                // the outcome even if the close fails. AB#728: close in the run's channel.
                await CloseRunTopicAsync(comms, aqueenRunId, channelId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to report run {RunId} completion to owner.", aqueenRunId);
            }
        }

        // ADR-0021 D3: the run keeps its registration, binding and open topic, so the owner
        // can answer inside the topic. Not recorded as a completion notice.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A pause notice that fails to reach the owner must not fail the pause.")]
        public async Task<bool> NotifyPausedAsync(string aqueenRunId, string question, DateTimeOffset expiresAt, bool resumable, string notResumableReason, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(aqueenRunId) || !_ownerRuns.ContainsKey(aqueenRunId))
            {
                return false;
            }

            var channelId = channelMap.Get(aqueenRunId);
            if (string.IsNullOrEmpty(channelId))
            {
                channelId = _options.ChannelId;
            }

            var threadId = topicMap.GetThreadId(aqueenRunId);
            var expiry = expiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            var howToResume = threadId is null
                ? $"answer it in the web UI before {expiry} UTC to resume"
                : $"reply here with /answer before {expiry} UTC to resume";
            var text = resumable
                ? $"Run {ShortId(aqueenRunId)} paused, waiting for your answer: {Truncate(question)}\n{howToResume}."
                : $"Run {ShortId(aqueenRunId)} paused on: {Truncate(question)}\nIt {(notResumableReason is null ? RunPauseService.NotResumableText : RunPauseService.NotResumableBecause(notResumableReason))}";
            try
            {
                using var scope = scopeFactory.CreateScope();
                var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
                await comms.NotifyAsync(
                    new NotifyMessage { Text = text, ChannelId = channelId, Severity = Severity.Info, MessageThreadId = threadId },
                    ct).ConfigureAwait(false);
                logger.LogInformation("Told the owner run {RunId} is paused until {ExpiresAt}.", aqueenRunId, expiresAt);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to tell the owner run {RunId} is paused; the notice stays owed.", aqueenRunId);
                return false;
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "An owner notice that fails to arrive must not fail the caller.")]
        public async Task NotifyOwnerAsync(string aqueenRunId, string text, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(aqueenRunId) || !_ownerRuns.ContainsKey(aqueenRunId))
            {
                return;
            }

            var channelId = channelMap.Get(aqueenRunId);
            if (string.IsNullOrEmpty(channelId))
            {
                channelId = _options.ChannelId;
            }

            try
            {
                using var scope = scopeFactory.CreateScope();
                var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
                await comms.NotifyAsync(
                    new NotifyMessage { Text = text, ChannelId = channelId, Severity = Severity.Info, MessageThreadId = topicMap.GetThreadId(aqueenRunId) },
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to notify the owner of run {RunId}.", aqueenRunId);
            }
        }

        // The notice already went out, so the topic close and map cleanup still run. An
        // unrecorded notice is sent again by the next startup reconcile (at-least-once).
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "Failing to record a delivered notice must not skip the topic close.")]
        private void RecordNotified(string aqueenRunId)
        {
            try
            {
                bindingStore.MarkCompletionNotified(aqueenRunId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not record the completion notice of run {RunId} as delivered.", aqueenRunId);
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A topic-close failure is cosmetic (the topic lingers open); it "
                + "must not crash the drain loop. The mapping is dropped regardless.")]
        private async Task CloseRunTopicAsync(ICommsClient comms, string aqueenRunId, string channelId, CancellationToken ct)
        {
            var threadId = topicMap.GetThreadId(aqueenRunId);
            try
            {
                if (threadId is int tid)
                {
                    // AB#728: close the topic in the run's channel (null/empty => default).
                    var result = await comms.CloseTopicAsync(tid, channelId, ct).ConfigureAwait(false);
                    if (!result.IsSuccess)
                    {
                        logger.LogWarning(
                            "Could not close Telegram topic {ThreadId} for run {RunId} ({Code} {Message}).",
                            tid, aqueenRunId, result.Error?.Code, result.Error?.Message);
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
                logger.LogWarning(ex, "Closing Telegram topic for run {RunId} threw; dropping the mapping anyway.", aqueenRunId);
            }
            finally
            {
                topicMap.Remove(aqueenRunId);
                // AB#729: the run is terminal — drop its channel binding too so the
                // registry can't accumulate dead run->channel entries.
                channelMap.Remove(aqueenRunId);
            }
        }

        // First 8 chars are enough to identify a run in a chat message; the full
        // Ulid is noise on a phone.
        private static string ShortId(string runId)
            => string.IsNullOrEmpty(runId) || runId.Length <= 8 ? runId : runId[..8];

        private static string Truncate(string text)
            => string.IsNullOrEmpty(text) || text.Length <= 160 ? text : text[..160] + "...";
    }
}
