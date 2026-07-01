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
    //   Goal     -> starts a run via the engine seam. SHIPPED.
    //   Control  -> stop | status. SHIPPED (status replies via NotifyAsync).
    //               pause | resume map to stop | status today (the engine has no
    //               suspend seam yet).
    //   Answer   -> SHIPPED (AB#438). Resolves the run parked on
    //               IRunInputAwaiter.AwaitAnswerAsync. No-op when nothing is
    //               awaiting that run key. The engine-side TRIGGER (a decision
    //               point that calls AwaitAnswerAsync) is the remaining wiring —
    //               see IRunInputAwaiter; today the only human-in-the-loop point is
    //               the yes/no CommsApprovalGate, not a free-text question.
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

        // Maps the owner's correlation key (msg.RunId from Telegram) to the run's
        // consumer-side state. ConcurrentDictionary so a future multi-reader poll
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
                        HandleAnswer(scope.ServiceProvider, message);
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
            var aqueenRunId = await runStarter.StartAsync(message.Text, workingDir, channelId, cts.Token).ConfigureAwait(false);

            if (aqueenRunId is null)
            {
                cts.Dispose();
                await NotifyOwnerAsync(services, $"Could not start a run for: {Truncate(message.Text)}", Severity.Warning, channelId, ct)
                    .ConfigureAwait(false);
                return;
            }

            var handle = new RunHandle(aqueenRunId, cts);
            // Key by the owner's correlation id so later Control/Answer messages
            // for the same conversation find this run.
            _runs[message.RunId] = handle;

            // AB#729: bind this run to its channel so every later OUTBOUND call (status,
            // completion, topic close, question, approval) routes back to the channel the
            // owner spoke on — not a single global ChannelId. Keyed by the AQueen run id,
            // the same key the topic map / awaiter / notifier use.
            services.GetRequiredService<IRunChannelMap>().Set(aqueenRunId, channelId);
            logger.LogInformation("Started AQueen run {AQueenRunId} for inbox run key {RunKey} on channel '{ChannelId}' (dir {WorkingDir}).",
                aqueenRunId, message.RunId, channelId, workingDir);

            // AB#453: create a per-run Telegram forum topic so a concurrent /answer can
            // be routed to THIS run by its thread id (TryResolveSingle can't when 2+
            // runs are awaiting). Keyed by the AQueen run id — the same id the awaiter's
            // _pending uses (IdeAnt parks on contract.RunId.ToString()) so the inbound
            // thread->run->awaiter chain lines up. Best-effort: a topic-create failure
            // logs and continues — the run still works via the single-awaiter fallback.
            await CreateRunTopicAsync(services, aqueenRunId, message.Text, channelId, ct).ConfigureAwait(false);

            // AB#455: register the run for owner-feedback so RunExecutionService
            // reports its terminal outcome back, and ACK now so a goal that never
            // triggers an AskOwner question doesn't leave the owner in silence.
            services.GetRequiredService<IRunCompletionNotifier>().Register(aqueenRunId, message.Text);
            await NotifyOwnerAsync(
                    services,
                    $"Started run {ShortId(aqueenRunId)} on: {TruncateGoal(message.Text)}",
                    Severity.Info, channelId, ct)
                .ConfigureAwait(false);
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A topic-create failure must not break the run: it degrades to "
                + "the single-awaiter fallback. The failure is logged and the run continues.")]
        private async Task CreateRunTopicAsync(IServiceProvider services, string aqueenRunId, string goal, string channelId, CancellationToken ct)
        {
            try
            {
                var comms = services.GetRequiredService<ICommsClient>();
                var topicMap = services.GetRequiredService<IRunTopicMap>();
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

        private async Task HandleControlAsync(IServiceProvider services, InboundMessage message, CancellationToken ct)
        {
            var command = (message.Text ?? string.Empty).Trim().ToLowerInvariant();

            // AB#729: reply on the channel the control arrived on, not a global ChannelId.
            var channelId = message.ChannelId;

            switch (command)
            {
                case "stop":
                case "pause":
                    await StopRunAsync(services, message.RunId, command, channelId, ct).ConfigureAwait(false);
                    break;
                case "status":
                case "resume":
                    await ReportStatusAsync(services, message.RunId, channelId, ct).ConfigureAwait(false);
                    break;
                default:
                    logger.LogWarning("Unknown control command '{Command}' for run {RunId}; ignoring.",
                        command, message.RunId);
                    await NotifyOwnerAsync(services, $"Unknown command '{command}'. Try: stop, status.", Severity.Info, channelId, ct)
                        .ConfigureAwait(false);
                    break;
            }
        }

        private async Task StopRunAsync(IServiceProvider services, string runKey, string command, string channelId, CancellationToken ct)
        {
            if (_runs.TryRemove(runKey, out var handle))
            {
                // AB#502: cancel the executor's per-run token via the shared registry so
                // the in-flight run actually stops. The consumer-side CTS (which only
                // ever reached IInboxRunStarter, never the executor) is cancelled +
                // disposed too, keeping the existing start-path token contract intact.
                services.GetRequiredService<IRunCancellationRegistry>().Cancel(handle.AQueenRunId);
                handle.Cancellation.Cancel();
                handle.Cancellation.Dispose();
                logger.LogInformation("Control '{Command}' cancelled run {AQueenRunId} (key {RunKey}).",
                    command, handle.AQueenRunId, runKey);
                await NotifyOwnerAsync(services, $"Run {handle.AQueenRunId} stopped.", Severity.Info, channelId, ct).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning("Control '{Command}' for unknown run key {RunKey}; nothing to stop.", command, runKey);
                await NotifyOwnerAsync(services, "No active run to stop.", Severity.Info, channelId, ct).ConfigureAwait(false);
            }
        }

        private async Task ReportStatusAsync(IServiceProvider services, string runKey, string channelId, CancellationToken ct)
        {
            if (!_runs.TryGetValue(runKey, out var handle))
            {
                await NotifyOwnerAsync(services, "No active run for that conversation.", Severity.Info, channelId, ct).ConfigureAwait(false);
                return;
            }

            var runFacade = services.GetRequiredService<IRunFacade>();
            var lookup = await runFacade.GetRunAsync(handle.AQueenRunId).ConfigureAwait(false);
            var status = lookup.IsSuccess ? lookup.Value.Status.ToString() : "Unknown";
            var goal = lookup.IsSuccess && !string.IsNullOrWhiteSpace(lookup.Value.Goal)
                ? $" on: {TruncateGoal(lookup.Value.Goal)}"
                : string.Empty;
            await NotifyOwnerAsync(services, $"Run {handle.AQueenRunId}: {status}{goal}.", Severity.Info, channelId, ct)
                .ConfigureAwait(false);
        }

        private void HandleAnswer(IServiceProvider services, InboundMessage message)
        {
            // AB#453: resume the run parked on IRunInputAwaiter.AwaitAnswerAsync via a
            // three-tier resolve, most-specific first.
            var awaiter = services.GetRequiredService<IRunInputAwaiter>();
            var topicMap = services.GetRequiredService<IRunTopicMap>();

            // Tier 1 (topic): the /answer arrived inside a run's forum topic, so its
            // thread id pins the exact run even when several runs are awaiting input.
            // This is the keystone that fixes multi-run routing.
            if (message.MessageThreadId is int threadId
                && topicMap.GetRunId(threadId) is string mappedRunId
                && awaiter.TryResolve(mappedRunId, message.Text))
            {
                logger.LogInformation(
                    "Answer for run key {RunKey} resolved run {MappedRunId} via topic thread {ThreadId} (tier 1).",
                    message.RunId, mappedRunId, threadId);
                return;
            }

            // Tier 2 (direct): the inbound RunId itself matches an awaiting run's key
            // (back-compat / non-topic correlation).
            if (awaiter.TryResolve(message.RunId, message.Text))
            {
                logger.LogInformation("Answer resolved the await for run key {RunKey} via RunId match (tier 2).", message.RunId);
                return;
            }

            // Tier 3 (fallback): AB#451 single-awaiter case — when the answer can't be
            // correlated by topic or RunId, resolve the lone awaiting run if (and only
            // if) exactly one is awaiting. Zero or multiple awaiting -> no-op.
            if (awaiter.TryResolveSingle(message.Text))
            {
                logger.LogInformation(
                    "Answer for run key {RunKey} resolved the lone awaiting run via single-awaiter fallback (tier 3).",
                    message.RunId);
                return;
            }

            logger.LogWarning(
                "Answer for run key {RunKey} matched no awaiting run (no topic, no RunId match, not exactly one awaiter); ignoring: {Text}",
                message.RunId, Truncate(message.Text));
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A status reply that fails to reach the owner must not crash the loop.")]
        private async Task NotifyOwnerAsync(IServiceProvider services, string text, Severity severity, string channelId, CancellationToken ct)
        {
            try
            {
                var comms = services.GetRequiredService<ICommsClient>();
                // AB#729: reply on the inbound message's channel; fall back to the
                // configured single ChannelId when the message carried none (single-
                // channel deployment), so existing behavior is unchanged.
                var replyChannelId = string.IsNullOrEmpty(channelId) ? _options.ChannelId : channelId;
                await comms.NotifyAsync(
                    new NotifyMessage { Text = text, ChannelId = replyChannelId, Severity = severity },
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

        private static string Truncate(string text)
            => string.IsNullOrEmpty(text) || text.Length <= 120 ? text : text[..120] + "...";

        // The ack echoes a short slice of the goal so the owner sees what AQueen
        // picked up; ~80 chars keeps the Telegram line readable on a phone.
        private static string TruncateGoal(string text)
            => string.IsNullOrEmpty(text) || text.Length <= 80 ? text : text[..80] + "...";

        // First 8 chars identify a run in a chat message; the full Ulid is noise.
        private static string ShortId(string runId)
            => string.IsNullOrEmpty(runId) || runId.Length <= 8 ? runId : runId[..8];

        // Telegram forum topic name: short run id + a goal slice so the owner can tell
        // concurrent runs apart in the topic list.
        private static string TopicName(string aqueenRunId, string goal)
        {
            var label = ShortId(aqueenRunId);
            return string.IsNullOrWhiteSpace(goal) ? $"Run {label}" : $"Run {label}: {TruncateGoal(goal)}";
        }

        // Consumer-side state for one inbox-driven run.
        private sealed record RunHandle(string AQueenRunId, CancellationTokenSource Cancellation);
    }
}
