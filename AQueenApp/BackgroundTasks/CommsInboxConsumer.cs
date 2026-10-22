using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.Messages;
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
    //
    // Replay (ADR-0021 D2): Comms acks by eviction and the cursor restarts from "" on
    // every boot, so the last batch arrives again after a restart. Each message id gets
    // an IInboxReceiptStore receipt and a message that has one is skipped. Where the
    // receipt is written depends on the kind: a Goal's commits with its run (exactly
    // once), an Answer's before it is applied (at most once), a Control's after it is
    // handled (at least once).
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

        // How often the poll loop prunes receipts past their retention, after the prune
        // at startup.
        private static readonly TimeSpan ReceiptPruneInterval = TimeSpan.FromHours(24);

        private long _lastReceiptPrune = Stopwatch.GetTimestamp();

        // Comms evicts a batch only when the next poll carries its cursor, so the first
        // batch after a start can replay messages older than the retention. The first
        // prune waits until that batch has been checked against the receipts.
        private bool _firstBatchHandled;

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

                if (!_firstBatchHandled || Stopwatch.GetElapsedTime(_lastReceiptPrune) >= ReceiptPruneInterval)
                {
                    _firstBatchHandled = true;
                    PruneReceipts();
                }
            }
        }

        // ADR-0021 D2: deletes receipts older than ReceiptRetentionDays, after the first
        // batch and then daily. A failure is logged and retried at the next interval; it
        // never stops the loop.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A failed prune only leaves old receipts in place; the inbox loop must keep running.")]
        internal void PruneReceipts()
        {
            _lastReceiptPrune = Stopwatch.GetTimestamp();
            try
            {
                using var scope = scopeFactory.CreateScope();
                var pruned = scope.ServiceProvider.GetRequiredService<IInboxReceiptStore>()
                    .Prune(TimeSpan.FromDays(_options.ReceiptRetentionDays));
                logger.LogInformation("Pruned {Count} inbox receipts older than {Days} days.", pruned, _options.ReceiptRetentionDays);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Inbox receipt prune failed; retrying in {Interval}.", ReceiptPruneInterval);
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
                var services = scope.ServiceProvider;
                var receipts = services.GetRequiredService<IInboxReceiptStore>();
                var receiptKey = ReceiptKey(message);
                if (receiptKey is { } seen && receipts.Exists(seen))
                {
                    if (message.Kind == InboundKind.Goal)
                    {
                        await RebindOrphanedGoalAsync(services, receipts.Get(seen), message, ct).ConfigureAwait(false);
                        return;
                    }

                    logger.LogInformation("Inbox message {MessageId} ({Kind}) was already processed; skipping the replay.",
                        seen, message.Kind);
                    return;
                }

                switch (message.Kind)
                {
                    case InboundKind.Goal:
                        await HandleGoalAsync(services, message, receiptKey, ct).ConfigureAwait(false);
                        break;
                    case InboundKind.Control:
                        // At least once: the receipt follows the handling, so a crash in
                        // between replays a stop or status, costing a second reply. A refused
                        // goal is recorded the same way (after the owner's reply; see
                        // HandleGoalAsync): a crash in between replays the refusal.
                        var controlled = await HandleControlAsync(services, message, ct).ConfigureAwait(false);
                        Record(receipts, receiptKey, InboxReceiptKind.Control, controlled);
                        break;
                    case InboundKind.Answer:
                        // At most once: the receipt comes first. A lost answer only lets the
                        // run safe-pause again; a replayed one could answer a later question.
                        // A false TryRecord is a concurrent duplicate that recorded first.
                        if (receiptKey is { } answerKey && !receipts.TryRecord(answerKey, InboxReceiptKind.Answer, null))
                        {
                            logger.LogInformation("Answer {MessageId} was already recorded; skipping the duplicate.", answerKey);
                            break;
                        }

                        var answered = await HandleAnswerAsync(services, message, ct).ConfigureAwait(false);
                        if (receiptKey is { } appliedKey && answered is not null)
                        {
                            receipts.SetRunId(appliedKey, answered);
                        }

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

        // Comms always mints a message id. An empty one cannot key a receipt: every such
        // message would look like a replay of the first, so it is processed undeduplicated.
        private Guid? ReceiptKey(InboundMessage message)
        {
            if (message.Id != Guid.Empty)
            {
                return message.Id;
            }

            logger.LogWarning("Inbox message ({Kind}) for run key {RunKey} has no message id; it cannot be deduplicated.",
                message.Kind, message.RunId);
            return null;
        }

        // A goal's run and receipt commit before the run is bound. If the host died or the
        // bind failed in between, the run has no binding: a replay of the goal binds it
        // now (topic, start ack, owner registration; an already-ended run gets its
        // completion notice instead of staying registered). Once bound, a replay is a
        // no-op, so this runs at most once per successful bind. A still-Pending run is put
        // on the queue through RunQueue.TryRequeueAsync, the entry point the startup pass
        // uses too, so a run that pass (or the original start) already queued is not
        // queued twice.
        private async Task RebindOrphanedGoalAsync(IServiceProvider services, InboxReceipt receipt, InboundMessage message, CancellationToken ct)
        {
            if (receipt?.RunId is not { } runId
                || services.GetRequiredService<IRunBindingStore>().Get(runId) is not null
                || services.GetRequiredService<IRunIndex>().Get(runId) is null)
            {
                logger.LogInformation("Goal message {MessageId} was already processed; skipping the replay.", message.Id);
                return;
            }

            logger.LogWarning("Goal message {MessageId} started run {AQueenRunId} but the run was never bound; binding it now.",
                message.Id, runId);
            await services.GetRequiredService<IRunChannelBinder>()
                .BindAsync(runId, message.Text, message.ChannelId, ct)
                .ConfigureAwait(false);

            if (services.GetRequiredService<IRunIndex>().Get(runId)?.Status == RunStatus.Pending
                && await services.GetRequiredService<RunQueue>().TryRequeueAsync(runId, ct).ConfigureAwait(false))
            {
                logger.LogInformation("Re-enqueued the re-bound Pending run {AQueenRunId}.", runId);
            }
        }

        private static void Record(IInboxReceiptStore receipts, Guid? receiptKey, InboxReceiptKind kind, string runId)
        {
            if (receiptKey is { } key)
            {
                receipts.TryRecord(key, kind, runId);
            }
        }

        private async Task HandleGoalAsync(IServiceProvider services, InboundMessage message, Guid? receiptKey, CancellationToken ct)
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
            var start = await runStarter.StartAsync(message.Text, workingDir, channelId, receiptKey, cts.Token).ConfigureAwait(false);

            if (!start.IsSuccess)
            {
                cts.Dispose();
                if (string.Equals(start.Error.Code, RunErrorCodes.DuplicateInboundMessage, StringComparison.Ordinal))
                {
                    // A concurrent delivery of this message started the run first.
                    logger.LogInformation("Goal message {MessageId} already started a run; skipping the duplicate.", message.Id);
                    return;
                }

                // AB#809: name the reason (the run facade's own error message) so the
                // owner can fix it, e.g. a project dir outside the allowed roots.
                await NotifyOwnerAsync(services, $"Could not start a run for: {RunText.Truncate(message.Text)} - {start.Error.Message}", Severity.Warning, channelId, null, ct)
                    .ConfigureAwait(false);

                // The owner was told this goal did not start; a replay must not start it
                // later. There is no run, so this receipt is written after the reply.
                Record(services.GetRequiredService<IInboxReceiptStore>(), receiptKey, InboxReceiptKind.Goal, null);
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

        // Returns the run the control acted on, or null when it acted on none.
        private async Task<string> HandleControlAsync(IServiceProvider services, InboundMessage message, CancellationToken ct)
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
                return null;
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
                    return null;
                }

                await ReplyNoControlTargetAsync(services, command, isStop, activeRunIds, channelId, threadId, ct).ConfigureAwait(false);
                return null;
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

            return target.RunId;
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
            // ADR-0021 D3: a Paused run has no executor token to cancel. The pause service
            // stops it and sends its completion notice (which closes the topic), so no
            // second reply goes into that topic.
            var pauses = services.GetRequiredService<IRunPauseService>();
            if (pauses.IsPaused(aqueenRunId) && await pauses.StopAsync(aqueenRunId, ct).ConfigureAwait(false))
            {
                logger.LogInformation("Control '{Command}' stopped paused run {AQueenRunId}.", command, aqueenRunId);
                return;
            }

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

        // Returns the run the answer resolved, or null when none.
        //
        // ADR-0021 D3: a run that accepts the answer is one parked on it or, failing that, a
        // Paused run bound to this channel. A Paused run is only reached through its topic,
        // an explicit run id or a short id (AB#840), never the single-awaiter fallback
        // (paused runs pile up, so "exactly one" cannot attribute an answer among them).
        // Claiming the Paused run stops the resolver there, so a topic answer never falls
        // through to another run's question; the resume itself (journal write, re-enqueue,
        // drift check) runs after the resolve.
        private async Task<string> HandleAnswerAsync(IServiceProvider services, InboundMessage message, CancellationToken ct)
        {
            var awaiter = services.GetRequiredService<IRunInputAwaiter>();
            var channelKey = RunChannel.Resolve(message.ChannelId, _options.ChannelId);
            var (inChannel, activeRunIds) = ChannelRuns(services, channelKey);

            // ADR-0022 Phase 4: every resolve below carries where the answer came from, so a
            // compile clarify is answered only from its run's owner channel.
            var origin = new AnswerOrigin(channelKey, message.Id.ToString());

            // AB#840: a run with no channel binding (HTTP-started) belongs to no project, so
            // it is in scope from any chat. Comms always stamps a channel key while the
            // default InboxConsumer:ChannelId is "", so matching it by channel would strand
            // it. Bound runs stay strictly scoped to their channel.
            var channelMap = services.GetRequiredService<IRunChannelMap>();
            bool IsUnbound(string runId) => string.IsNullOrEmpty(channelMap.Get(runId));
            bool InFallbackScope(string runId) => IsUnbound(runId) || inChannel(runId);

            // AB#840: outside a topic Comms may report the leading token of
            // "/answer <shortId> <text>" as a run short-id HINT (Text stays verbatim). It
            // only counts as an id when it prefixes a run in scope here: one active on this
            // channel or (AB#844) an unbound run that accepts an answer. A hint naming no
            // run (e.g. "/answer 123456 is the PIN") is just part of the answer and takes
            // the unchanged path below, unstripped.
            var shortIdHint = message.MessageThreadId is null && !string.IsNullOrWhiteSpace(message.RunShortId)
                ? message.RunShortId
                : null;
            if (shortIdHint is not null)
            {
                var matches = activeRunIds
                    .Concat(UnboundAnswerableRunIds(services, awaiter, IsUnbound))
                    .Where(runId => runId.StartsWith(shortIdHint, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (matches.Count > 0)
                {
                    return await AnswerByShortIdAsync(services, awaiter, message, origin, shortIdHint, matches, ct).ConfigureAwait(false);
                }
            }

            // AB#453: resume the run parked on IRunInputAwaiter.AwaitAnswerAsync via the
            // shared three-tier resolve (AB#806 InboundRunResolver), most-specific first:
            // topic thread (pins the run even when several are awaiting — the multi-run
            // keystone), then a direct RunId match (back-compat / non-topic correlation),
            // then the AB#451 single-awaiter fallback. AB#840: that fallback counts only
            // the awaiting runs in scope here (InFallbackScope: this channel's, plus the
            // unbound ones), so an answer in project A's chat can never resolve project B's
            // lone awaiter. Both kinds count toward "exactly one".
            var topicMap = services.GetRequiredService<IRunTopicMap>();
            var pauses = services.GetRequiredService<IRunPauseService>();
            IReadOnlyList<string> awaitingInChannel = [];
            string pausedRunId = null;
            bool AcceptsAnswer(string runId)
            {
                if (awaiter.TryResolveFromChannel(runId, message.Text, origin))
                {
                    return true;
                }

                if (pausedRunId is null && !string.IsNullOrEmpty(channelMap.Get(runId)) && inChannel(runId) && pauses.IsPaused(runId))
                {
                    pausedRunId = runId;
                    return true;
                }

                return false;
            }

            // AB#806: the topic is looked up in the answer's own channel (thread ids are
            // chat-local); an answer still falls through to the RunId / single tiers.
            var resolution = InboundRunResolver.Resolve(
                message,
                channelKey,
                topicMap,
                topicIsAuthoritative: false,
                [message.RunId],
                AcceptsAnswer,
                (out string runId) =>
                {
                    // One atomic count-check-and-resolve over the channel's awaiting runs.
                    var resolved = awaiter.TryResolveSingle(message.Text, InFallbackScope, origin, out runId, out var awaiting);
                    awaitingInChannel = awaiting;
                    return resolved;
                });

            if (pausedRunId is not null && string.Equals(resolution.RunId, pausedRunId, StringComparison.Ordinal))
            {
                await ResumePausedRunAsync(services, pauses, pausedRunId, message.Text, message, ct).ConfigureAwait(false);
                return pausedRunId;
            }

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
                        "Answer for run key {RunKey} resolved run {AQueenRunId}, the channel's lone awaiting run (tier 3).",
                        message.RunId, resolution.RunId);
                    break;
                default:
                    logger.LogWarning(
                        "Answer for run key {RunKey} matched no awaiting run (no topic, no RunId match, {Count} awaiting on channel '{ChannelId}'); ignoring: {Text}",
                        message.RunId, awaitingInChannel.Count, channelKey, RunText.Truncate(message.Text));
                    var pausedInChannel = activeRunIds.Where(pauses.IsPaused).ToList();
                    await ReplyNoAnswerTargetAsync(services, message, shortIdHint, awaitingInChannel, pausedInChannel, ct).ConfigureAwait(false);
                    break;
            }

            return resolution.RunId;
        }

        // The owner always hears what became of the answer, in the chat (and topic) it was
        // sent from. An expired pause or a failed ledger is reported by the run's completion
        // notice instead.
        private async Task ResumePausedRunAsync(IServiceProvider services, IRunPauseService pauses, string runId, string answer, InboundMessage message, CancellationToken ct)
        {
            var resume = await pauses.ResumeAsync(runId, answer, ct).ConfigureAwait(false);
            logger.LogInformation("Answer for run key {RunKey} addressed paused run {AQueenRunId}: {Status}.", message.RunId, runId, resume.Status);
            if (resume.Status is RunResumeStatus.Resumed or RunResumeStatus.WorkingTreeChanged or RunResumeStatus.AlreadyAnswered)
            {
                await NotifyOwnerAsync(services, resume.Message, Severity.Info, message.ChannelId, message.MessageThreadId, ct).ConfigureAwait(false);
            }
        }

        // The answer reached no run: none on the channel is waiting, or several are and
        // nothing pinned one. Reply in the chat the answer came from (thread kept, so an
        // in-topic answer is answered in its topic).
        private async Task ReplyNoAnswerTargetAsync(
            IServiceProvider services,
            InboundMessage message,
            string shortIdHint,
            IReadOnlyList<string> awaitingInChannel,
            IReadOnlyList<string> pausedInChannel,
            CancellationToken ct)
        {
            string text;
            if (awaitingInChannel.Count > 1)
            {
                var candidates = string.Join('\n', DistinguishingPrefixes(awaitingInChannel).Select(id => $"- {id}"));
                text = $"{awaitingInChannel.Count} runs are waiting for an answer; nothing was answered. "
                    + $"Answer inside the run's topic, or send /answer <id> <text>:\n{candidates}";
            }
            else if (shortIdHint is null && pausedInChannel.Count > 0)
            {
                // ADR-0021 D3: a paused run is never picked by the single-awaiter guess; it
                // must be named, so say which runs are paused and how to answer one.
                var candidates = string.Join('\n', DistinguishingPrefixes(pausedInChannel).Select(id => $"- {id}"));
                text = $"{pausedInChannel.Count} paused run(s) are waiting for an answer; nothing was answered. "
                    + $"Answer inside the run's topic, or send /answer <id> <text>:\n{candidates}";
            }
            else
            {
                text = shortIdHint is not null ? $"No run matches {shortIdHint}." : "No run is waiting for an answer.";
            }

            await NotifyOwnerAsync(services, text, Severity.Info, message.ChannelId, message.MessageThreadId, ct).ConfigureAwait(false);
        }

        // AB#844: the unbound runs a short id can name from any chat: those parked on a
        // question and those Paused. HTTP-started runs are never registered with the
        // completion notifier, so they come from the run index. The channel map is only a
        // fast path: a bound run whose map entry a failed startup pass never restored looks
        // unbound there, so the durable binding (no row, or "" for no channel) decides.
        private static IEnumerable<string> UnboundAnswerableRunIds(IServiceProvider services, IRunInputAwaiter awaiter, Func<string, bool> isUnbound)
        {
            var bindings = services.GetRequiredService<IRunBindingStore>();
            return services.GetRequiredService<IRunIndex>().GetAll()
                .Where(record => record.Status == RunStatus.Paused || awaiter.TryGetPendingQuestion(record.RunId, out _))
                .Where(record => isUnbound(record.RunId) && string.IsNullOrEmpty(bindings.Get(record.RunId)?.ChannelId))
                .Select(record => record.RunId);
        }

        // AB#840: the hint prefixes at least one run in scope (AB#844: an active run on the
        // channel or an answerable unbound run), so it IS a run id. One match resolves that
        // run with the id stripped; several reply with the candidates and resolve nothing.
        // Never falls back to the single-awaiter guess.
        private async Task<string> AnswerByShortIdAsync(
            IServiceProvider services,
            IRunInputAwaiter awaiter,
            InboundMessage message,
            AnswerOrigin origin,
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
                return null;
            }

            var runId = matches[0];
            var answer = StripLeadingToken(message.Text, shortId);
            if (awaiter.TryResolveFromChannel(runId, answer, origin))
            {
                logger.LogInformation("Answer for run key {RunKey} resolved run {AQueenRunId} via short id {ShortId}.",
                    message.RunId, runId, shortId);
                return runId;
            }

            // ADR-0021 D3: the named run is paused, not parked: the answer resumes it, past
            // the same expiry, working-tree and ledger checks as an in-topic answer.
            var pauses = services.GetRequiredService<IRunPauseService>();
            if (pauses.IsPaused(runId))
            {
                await ResumePausedRunAsync(services, pauses, runId, answer, message, ct).ConfigureAwait(false);
                return runId;
            }

            logger.LogWarning("Answer short id {ShortId} names run {AQueenRunId}, which is not awaiting an answer; ignoring.",
                shortId, runId);
            await NotifyOwnerAsync(services, $"Run {RunText.ShortId(runId)} is not waiting for an answer.", Severity.Info, message.ChannelId, null, ct)
                .ConfigureAwait(false);
            return null;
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
        private static List<string> DistinguishingPrefixes(IReadOnlyList<string> runIds)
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
