using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using Comms.Dto;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // Long-polls the owner->AQueen Comms inbox and drives runs from the owner's
    // Telegram messages (AB#365). Default-OFF: no-ops unless InboxConsumer:Enabled
    // is true, so wiring it into the host is additive and existing behavior is
    // unchanged. Every started run goes through IInboxRunStarter -> IRunFacade ->
    // the same Register + enqueue surface as POST /api/runs, so it stays inside
    // the ExecutionContract (bounded actions, approval-gated, no shell).
    //
    // Lifetime: a hosted service is a singleton, but IInboxRunStarter / IRunFacade
    // / ICommsClient are scoped/transient. It resolves them per message inside an
    // IServiceScopeFactory scope (the same pattern as RunExecutionService.cs:44),
    // never capturing them as captive dependencies.
    //
    // Built vs deferred (the scope-down boundary for AB#365):
    //   Goal     -> starts a run via the engine seam, then binds it to the channel
    //               through IRunChannelBinder (shared with POST /api/runs, AB#806).
    //   Control  -> stop | status. SHIPPED (status replies via NotifyAsync).
    //               pause | resume map to stop | status today (the engine has no
    //               suspend seam yet). AB#806: the target run is resolved like an
    //               /answer (topic thread -> explicit id -> single active run); an
    //               ambiguous control lists the active runs and does nothing.
    //   Answer   -> SHIPPED (AB#438). Resolves the run parked on
    //               IRunInputAwaiter.AwaitAnswerAsync. No-op when nothing is
    //               awaiting that run key.
    //
    // stop semantics (AB#502): a stop control cancels the run's executor-side token
    // via the shared IRunCancellationRegistry (keyed by the AQueen run id), so the
    // in-flight run is truly interrupted — the executor's cancellation catch then
    // closes the run's topic, drops the map, and tells the owner. The consumer's own
    // per-run CTS predates the registry and now only carries the start-path token to
    // IInboxRunStarter; it is retained for that contract.
    public sealed class CommsInboxConsumer(
        IServiceScopeFactory scopeFactory,
        IOptions<InboxConsumerOptions> options,
        ILogger<CommsInboxConsumer> logger) : BackgroundService
    {
        private readonly InboxConsumerOptions _options = options.Value;

        // Maps the owner's /goal-time correlation key (msg.RunId from Telegram) to the
        // run's consumer-side state. ConcurrentDictionary so a future multi-reader poll
        // loop stays safe; today the loop is single-threaded.
        private readonly ConcurrentDictionary<string, RunHandle> _runs = new();

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_options.Enabled)
            {
                logger.LogInformation("Comms inbox consumer disabled (InboxConsumer:Enabled=false); not polling.");
                return;
            }

            logger.LogInformation("Comms inbox consumer started; polling from cursor '{Cursor}'.", _options.StartCursor);
            await PollLoopAsync(_options.StartCursor, stoppingToken).ConfigureAwait(false);
        }

        // Extracted so tests can drive a finite number of polls against a fake
        // ICommsClient without standing up the host lifecycle.
        internal async Task PollLoopAsync(string startCursor, CancellationToken ct)
        {
            var cursor = startCursor;

            while (!ct.IsCancellationRequested)
            {
                InboxPollResult result;
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
                    result = await comms.PollInboxAsync(cursor, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A poll failure (Comms down / transport blip) must not kill the
                    // loop. Back off, then retry from the same cursor.
                    logger.LogWarning(ex, "Inbox poll failed; backing off {Backoff}s.", _options.PollErrorBackoffSeconds);
                    await DelayBackoffAsync(ct).ConfigureAwait(false);
                    continue;
                }

                foreach (var message in result.Messages)
                {
                    await HandleMessageAsync(message, ct).ConfigureAwait(false);
                }

                cursor = result.NextCursor;
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "One malformed/failed message must not stop the inbox loop; "
                + "the failure is logged and the loop advances to the next message.")]
        private async Task HandleMessageAsync(InboundMessage message, CancellationToken ct)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                switch (message.Kind)
                {
                    case InboundKind.Goal:
                        await HandleGoalAsync(scope.ServiceProvider, message, ct).ConfigureAwait(false);
                        break;
                    case InboundKind.Control:
                        await HandleControlAsync(scope.ServiceProvider, message, ct).ConfigureAwait(false);
                        break;
                    case InboundKind.Answer:
                        await HandleAnswerAsync(scope.ServiceProvider, message, ct).ConfigureAwait(false);
                        break;
                    default:
                        logger.LogWarning("Unknown inbox message kind {Kind} for run {RunId}; ignoring.",
                            message.Kind, message.RunId);
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to handle inbox message {MessageId} ({Kind}) for run {RunId}.",
                    message.Id, message.Kind, message.RunId);
            }
        }

        private async Task HandleGoalAsync(IServiceProvider services, InboundMessage message, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(message.Text))
            {
                logger.LogWarning("Goal message {MessageId} for run {RunId} has empty text; ignoring.",
                    message.Id, message.RunId);
                return;
            }

            // AB#728: the channel the message arrived on IS the project. Resolve its
            // working dir from the channel->project map (fallback DefaultWorkingDir for
            // an unmapped/empty channel) and start the run there.
            var channelId = message.ChannelId;
            var workingDir = _options.ResolveWorkingDir(channelId);

            // AB#728: make a channel-key MISS observable. A project map is configured but
            // this inbound channel key isn't in it, so the run lands in DefaultWorkingDir
            // — usually an operator misconfig (AQueen's ProjectChannels keys must equal
            // Comms' channel keys). Surface it instead of silently running in the wrong
            // repo. A blank channel / unconfigured map is normal single-channel mode and
            // does not warn.
            if (_options.IsUnmappedChannelMiss(channelId))
            {
                logger.LogWarning(
                    "Inbound channel '{ChannelId}' not in ProjectChannels; running in DefaultWorkingDir {WorkingDir}.",
                    channelId, workingDir);
            }

            var runStarter = services.GetRequiredService<IInboxRunStarter>();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var start = await runStarter.StartAsync(message.Text, workingDir, channelId, cts.Token).ConfigureAwait(false);

            if (!start.IsSuccess)
            {
                cts.Dispose();
                // AB#809: name the reason (the run facade's own error message) so the
                // owner can fix it, e.g. a project dir outside the allowed roots.
                await NotifyOwnerAsync(services, $"Could not start a run for: {RunText.Truncate(message.Text)} - {start.Error.Message}", Severity.Warning, channelId, null, ct)
                    .ConfigureAwait(false);
                return;
            }

            var aqueenRunId = start.Value;

            var handle = new RunHandle(aqueenRunId, cts);
            // Key by the owner's correlation id so later Control/Answer messages
            // for the same conversation find this run.
            _runs[message.RunId] = handle;
            logger.LogInformation("Started AQueen run {AQueenRunId} for inbox run key {RunKey} on channel '{ChannelId}' (dir {WorkingDir}).",
                aqueenRunId, message.RunId, channelId, workingDir);

            // AB#806: channel map + per-run topic + completion registration + start ack,
            // in the one place POST /api/runs (with a ChannelId) also binds through.
            await services.GetRequiredService<IRunChannelBinder>()
                .BindAsync(aqueenRunId, message.Text, channelId, ct)
                .ConfigureAwait(false);
        }

        private async Task HandleControlAsync(IServiceProvider services, InboundMessage message, CancellationToken ct)
        {
            var command = (message.Text ?? string.Empty).Trim().ToLowerInvariant();

            // AB#729: reply on the channel the control arrived on, not a global ChannelId.
            // AB#806: and inside the topic it was sent from, so the reply sits with the run.
            var channelId = message.ChannelId;
            var threadId = message.MessageThreadId;

            var isStop = command is "stop" or "pause";
            if (!isStop && command is not ("status" or "resume"))
            {
                logger.LogWarning("Unknown control command '{Command}' for run {RunId}; ignoring.",
                    command, message.RunId);
                await NotifyOwnerAsync(services, $"Unknown command '{command}'. Try: stop, status.", Severity.Info, channelId, threadId, ct)
                    .ConfigureAwait(false);
                return;
            }

            // AB#806: a control only ever addresses runs bound to the channel it arrived
            // on — a stop in project A's chat must never reach project B's run.
            var channelKey = RunChannel.Resolve(channelId, _options.ChannelId);
            var (inChannel, activeRunIds) = ChannelRuns(services, channelKey);
            var target = ResolveControlTarget(services, message, channelKey, activeRunIds, inChannel);
            if (!target.IsResolved)
            {
                if (threadId is not null)
                {
                    // Sent inside a topic whose run is gone (finished / stopped) or not one
                    // of ours: never fall through to another run.
                    logger.LogInformation("Control '{Command}' sent in topic {ThreadId} with no live run; nothing done.", command, threadId);
                    await NotifyOwnerAsync(services, "This topic's run is no longer active.", Severity.Info, channelId, threadId, ct)
                        .ConfigureAwait(false);
                    return;
                }

                await ReplyNoControlTargetAsync(services, command, isStop, activeRunIds, channelId, threadId, ct).ConfigureAwait(false);
                return;
            }

            logger.LogInformation("Control '{Command}' (run key {RunKey}) targets run {AQueenRunId} via {Tier}.",
                command, message.RunId, target.RunId, target.Tier);

            if (isStop)
            {
                await StopRunAsync(services, target.RunId, command, channelId, threadId, ct).ConfigureAwait(false);
            }
            else
            {
                await ReportStatusAsync(services, target.RunId, channelId, threadId, ct).ConfigureAwait(false);
            }
        }

        // AB#806: Comms stamps an in-topic control with RunId = the thread id and an
        // out-of-topic one with a fresh GUID — neither is the /goal-time key — so a
        // lookup by message.RunId alone missed the run. Resolve the same way /answer
        // does: topic thread -> run; else an explicit id (the /goal-time correlation,
        // or the inbound RunId being an AQueen run id itself); else the single active
        // Telegram-bound run. A run is a valid target when it is Telegram-bound and
        // live (registered for completion or owning a topic) or was /goal-started here,
        // AND bound to the control's channel. A control sent inside a topic resolves
        // only through that topic (topicIsAuthoritative).
        private InboundRunResolution ResolveControlTarget(
            IServiceProvider services,
            InboundMessage message,
            string channelKey,
            IReadOnlyCollection<string> activeRunIds,
            Func<string, bool> inChannel)
        {
            var topicMap = services.GetRequiredService<IRunTopicMap>();
            var active = new HashSet<string>(activeRunIds, StringComparer.Ordinal);

            var explicitIds = new List<string>(2);
            if (_runs.TryGetValue(message.RunId ?? string.Empty, out var goalHandle))
            {
                explicitIds.Add(goalHandle.AQueenRunId);
            }

            explicitIds.Add(message.RunId);

            return InboundRunResolver.Resolve(
                message,
                channelKey,
                topicMap,
                topicIsAuthoritative: true,
                explicitIds,
                runId => inChannel(runId)
                    && (active.Contains(runId) || topicMap.GetThreadId(runId) is not null || IsGoalStarted(runId)),
                (out string runId) =>
                {
                    runId = active.Count == 1 ? active.First() : null;
                    return runId is not null;
                });
        }

        // AB#806/AB#840: the active owner-bound runs on one channel — the one set both
        // /control and the out-of-topic short-id /answer address.
        private (Func<string, bool> InChannel, List<string> ActiveRunIds) ChannelRuns(IServiceProvider services, string channelKey)
        {
            var channelMap = services.GetRequiredService<IRunChannelMap>();
            bool InChannel(string runId)
                => string.Equals(RunChannel.Resolve(channelMap.Get(runId), _options.ChannelId), channelKey, StringComparison.Ordinal);

            var activeRunIds = services.GetRequiredService<IRunCompletionNotifier>().GetRegisteredRunIds()
                .Where(InChannel)
                .ToList();
            return (InChannel, activeRunIds);
        }

        private bool IsGoalStarted(string aqueenRunId)
            => _runs.Values.Any(h => string.Equals(h.AQueenRunId, aqueenRunId, StringComparison.Ordinal));

        private async Task ReplyNoControlTargetAsync(
            IServiceProvider services,
            string command,
            bool isStop,
            IReadOnlyCollection<string> activeRunIds,
            string channelId,
            int? threadId,
            CancellationToken ct)
        {
            if (activeRunIds.Count == 0)
            {
                logger.LogWarning("Control '{Command}' matched no run and no run is active; nothing to do.", command);
                await NotifyOwnerAsync(services, isStop ? "No active run to stop." : "No active run.", Severity.Info, channelId, threadId, ct)
                    .ConfigureAwait(false);
                return;
            }

            // Ambiguous: several runs are active and nothing pinned one. Do nothing to any
            // run; list them so the owner can resend the control inside the right topic.
            var runFacade = services.GetRequiredService<IRunFacade>();
            var lines = new List<string>(activeRunIds.Count);
            foreach (var runId in activeRunIds)
            {
                var lookup = await runFacade.GetRunAsync(runId).ConfigureAwait(false);
                var goal = lookup.IsSuccess && !string.IsNullOrWhiteSpace(lookup.Value.Goal)
                    ? $": {RunText.TruncateGoal(lookup.Value.Goal)}"
                    : string.Empty;
                lines.Add($"- {RunText.ShortId(runId)}{goal}");
            }

            logger.LogWarning("Control '{Command}' is ambiguous across {Count} active runs; nothing done.", command, activeRunIds.Count);
            var text = $"{activeRunIds.Count} runs are active; nothing was {(isStop ? "stopped" : "reported")}. "
                + $"Send /control {command} inside the run's topic.\n{string.Join('\n', lines)}";
            await NotifyOwnerAsync(services, text, Severity.Info, channelId, threadId, ct).ConfigureAwait(false);
        }

        private async Task StopRunAsync(IServiceProvider services, string aqueenRunId, string command, string channelId, int? threadId, CancellationToken ct)
        {
            // AB#502: cancel the executor's per-run token via the shared registry so the
            // in-flight run actually stops. A /goal-started run's consumer-side CTS (which
            // only ever reached IInboxRunStarter, never the executor) is cancelled +
            // disposed too, keeping the existing start-path token contract intact.
            services.GetRequiredService<IRunCancellationRegistry>().Cancel(aqueenRunId);
            foreach (var entry in _runs)
            {
                if (string.Equals(entry.Value.AQueenRunId, aqueenRunId, StringComparison.Ordinal)
                    && _runs.TryRemove(entry.Key, out var handle))
                {
                    handle.Cancellation.Cancel();
                    handle.Cancellation.Dispose();
                }
            }

            logger.LogInformation("Control '{Command}' cancelled run {AQueenRunId}.", command, aqueenRunId);
            await NotifyOwnerAsync(services, $"Run {aqueenRunId} stopped.", Severity.Info, channelId, threadId, ct).ConfigureAwait(false);
        }

        private async Task ReportStatusAsync(IServiceProvider services, string aqueenRunId, string channelId, int? threadId, CancellationToken ct)
        {
            var runFacade = services.GetRequiredService<IRunFacade>();
            var lookup = await runFacade.GetRunAsync(aqueenRunId).ConfigureAwait(false);
            var status = lookup.IsSuccess ? lookup.Value.Status.ToString() : "Unknown";
            var goal = lookup.IsSuccess && !string.IsNullOrWhiteSpace(lookup.Value.Goal)
                ? $" on: {RunText.TruncateGoal(lookup.Value.Goal)}"
                : string.Empty;
            await NotifyOwnerAsync(services, $"Run {aqueenRunId}: {status}{goal}.", Severity.Info, channelId, threadId, ct)
                .ConfigureAwait(false);
        }

        private async Task HandleAnswerAsync(IServiceProvider services, InboundMessage message, CancellationToken ct)
        {
            var awaiter = services.GetRequiredService<IRunInputAwaiter>();
            var channelKey = RunChannel.Resolve(message.ChannelId, _options.ChannelId);

            // AB#840: outside a topic Comms may report the leading token of
            // "/answer <shortId> <text>" as a run short-id HINT (Text stays verbatim). It
            // only counts as an id when it prefixes a run active on this channel; a hint
            // naming no run (e.g. "/answer 123456 is the PIN") is just part of the answer
            // and takes the unchanged path below, unstripped.
            var shortIdHint = message.MessageThreadId is null && !string.IsNullOrWhiteSpace(message.RunShortId)
                ? message.RunShortId
                : null;
            if (shortIdHint is not null)
            {
                var (_, activeRunIds) = ChannelRuns(services, channelKey);
                var matches = activeRunIds
                    .Where(runId => runId.StartsWith(shortIdHint, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matches.Count > 0)
                {
                    await AnswerByShortIdAsync(services, awaiter, message, shortIdHint, matches, ct).ConfigureAwait(false);
                    return;
                }
            }

            // AB#453: resume the run parked on IRunInputAwaiter.AwaitAnswerAsync via the
            // shared three-tier resolve (AB#806 InboundRunResolver), most-specific first:
            // topic thread (pins the run even when several are awaiting — the multi-run
            // keystone), then a direct RunId match (back-compat / non-topic correlation),
            // then the AB#451 single-awaiter fallback (exactly one awaiting, else no-op).
            var topicMap = services.GetRequiredService<IRunTopicMap>();

            // AB#806: the topic is looked up in the answer's own channel (thread ids are
            // chat-local); an answer still falls through to the RunId / single tiers.
            var resolution = InboundRunResolver.Resolve(
                message,
                channelKey,
                topicMap,
                topicIsAuthoritative: false,
                [message.RunId],
                runId => awaiter.TryResolve(runId, message.Text),
                (out string runId) =>
                {
                    // TryResolveSingle is one atomic count-check-and-resolve; it does not
                    // expose which run it resumed.
                    runId = null;
                    return awaiter.TryResolveSingle(message.Text);
                });

            switch (resolution.Tier)
            {
                case InboundRunTier.Topic:
                    logger.LogInformation(
                        "Answer for run key {RunKey} resolved run {MappedRunId} via topic thread {ThreadId} (tier 1).",
                        message.RunId, resolution.RunId, message.MessageThreadId);
                    break;
                case InboundRunTier.Explicit:
                    logger.LogInformation("Answer resolved the await for run key {RunKey} via RunId match (tier 2).", message.RunId);
                    break;
                case InboundRunTier.Single:
                    logger.LogInformation(
                        "Answer for run key {RunKey} resolved the lone awaiting run via single-awaiter fallback (tier 3).",
                        message.RunId);
                    break;
                default:
                    logger.LogWarning(
                        "Answer for run key {RunKey} matched no awaiting run (no topic, no RunId match, not exactly one awaiter); ignoring: {Text}",
                        message.RunId, RunText.Truncate(message.Text));
                    if (shortIdHint is not null)
                    {
                        await NotifyOwnerAsync(services, $"No run matches {shortIdHint}.", Severity.Info, message.ChannelId, null, ct)
                            .ConfigureAwait(false);
                    }

                    break;
            }
        }

        // AB#840: the hint prefixes at least one active run on the channel, so it IS a run
        // id. One match resolves that run with the id stripped; several reply with the
        // candidates and resolve nothing. Never falls back to the single-awaiter guess.
        private async Task AnswerByShortIdAsync(
            IServiceProvider services,
            IRunInputAwaiter awaiter,
            InboundMessage message,
            string shortId,
            List<string> matches,
            CancellationToken ct)
        {
            if (matches.Count > 1)
            {
                logger.LogWarning("Answer short id {ShortId} matches {Count} runs; nothing resolved.", shortId, matches.Count);
                var candidates = string.Join('\n', DistinguishingPrefixes(matches).Select(id => $"- {id}"));
                await NotifyOwnerAsync(
                        services,
                        $"{matches.Count} runs match {shortId}; nothing was answered. Resend /answer with a longer id:\n{candidates}",
                        Severity.Info,
                        message.ChannelId,
                        null,
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            var runId = matches[0];
            if (awaiter.TryResolve(runId, StripLeadingToken(message.Text, shortId)))
            {
                logger.LogInformation("Answer for run key {RunKey} resolved run {AQueenRunId} via short id {ShortId}.",
                    message.RunId, runId, shortId);
                return;
            }

            logger.LogWarning("Answer short id {ShortId} names run {AQueenRunId}, which is not awaiting an answer; ignoring.",
                shortId, runId);
            await NotifyOwnerAsync(services, $"Run {RunText.ShortId(runId)} is not waiting for an answer.", Severity.Info, message.ChannelId, null, ct)
                .ConfigureAwait(false);
        }

        // Drops the leading short-id token Comms left in the verbatim text. Only strips
        // when that token really is the matched id; otherwise the text is left whole.
        private static string StripLeadingToken(string text, string shortId)
        {
            var parts = (text ?? string.Empty).Trim().Split((char[])null, 2, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 2 && string.Equals(parts[0], shortId, StringComparison.OrdinalIgnoreCase)
                ? parts[1]
                : text;
        }

        // The shortest prefixes (at least the usual 8-char short id) that tell the
        // candidates apart, so an ambiguity reply never lists the same id twice.
        private static List<string> DistinguishingPrefixes(List<string> runIds)
        {
            var longest = runIds.Max(id => id.Length);
            for (var length = 8; ; length++)
            {
                var prefixes = runIds.Select(id => id.Length <= length ? id : id[..length]).ToList();
                if (length >= longest || prefixes.Distinct(StringComparer.OrdinalIgnoreCase).Count() == prefixes.Count)
                {
                    return prefixes;
                }
            }
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A status reply that fails to reach the owner must not crash the loop.")]
        private async Task NotifyOwnerAsync(IServiceProvider services, string text, Severity severity, string channelId, int? threadId, CancellationToken ct)
        {
            try
            {
                var comms = services.GetRequiredService<ICommsClient>();
                // AB#729: reply on the inbound message's channel; fall back to the
                // configured single ChannelId when the message carried none (single-
                // channel deployment), so existing behavior is unchanged.
                var replyChannelId = string.IsNullOrEmpty(channelId) ? _options.ChannelId : channelId;
                await comms.NotifyAsync(
                    new NotifyMessage { Text = text, ChannelId = replyChannelId, Severity = severity, MessageThreadId = threadId },
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to notify owner: {Text}", text);
            }
        }

        private async Task DelayBackoffAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.PollErrorBackoffSeconds)), ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Shutting down; let the loop's while-condition exit.
            }
        }

        // Consumer-side state for one inbox-driven run.
        private sealed record RunHandle(string AQueenRunId, CancellationTokenSource Cancellation);
    }
}
