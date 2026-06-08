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
    // stop semantics: the consumer owns a CancellationTokenSource per started run
    // and cancels it on a stop control. The current engine does not yet thread an
    // external per-run token past RunFacade.StartRunAsync (it enqueues with
    // CancellationToken.None — RunFacade.cs:49), so stop records intent and frees
    // the consumer's handle; mid-flight engine interruption is the same deferred
    // per-run-token plumbing as Answer-resume.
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

            var runStarter = services.GetRequiredService<IInboxRunStarter>();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var aqueenRunId = await runStarter.StartAsync(message.Text, cts.Token).ConfigureAwait(false);

            if (aqueenRunId is null)
            {
                cts.Dispose();
                await NotifyOwnerAsync(services, $"Could not start a run for: {Truncate(message.Text)}", Severity.Warning, ct)
                    .ConfigureAwait(false);
                return;
            }

            var handle = new RunHandle(aqueenRunId, cts);
            // Key by the owner's correlation id so later Control/Answer messages
            // for the same conversation find this run.
            _runs[message.RunId] = handle;
            logger.LogInformation("Started AQueen run {AQueenRunId} for inbox run key {RunKey}.",
                aqueenRunId, message.RunId);

            // AB#455: register the run for owner-feedback so RunExecutionService
            // reports its terminal outcome back, and ACK now so a goal that never
            // triggers an AskOwner question doesn't leave the owner in silence.
            services.GetRequiredService<IRunCompletionNotifier>().Register(aqueenRunId, message.Text);
            await NotifyOwnerAsync(
                    services,
                    $"Started run {ShortId(aqueenRunId)} on: {TruncateGoal(message.Text)}",
                    Severity.Info, ct)
                .ConfigureAwait(false);
        }

        private async Task HandleControlAsync(IServiceProvider services, InboundMessage message, CancellationToken ct)
        {
            var command = (message.Text ?? string.Empty).Trim().ToLowerInvariant();

            switch (command)
            {
                case "stop":
                case "pause":
                    await StopRunAsync(services, message.RunId, command, ct).ConfigureAwait(false);
                    break;
                case "status":
                case "resume":
                    await ReportStatusAsync(services, message.RunId, ct).ConfigureAwait(false);
                    break;
                default:
                    logger.LogWarning("Unknown control command '{Command}' for run {RunId}; ignoring.",
                        command, message.RunId);
                    await NotifyOwnerAsync(services, $"Unknown command '{command}'. Try: stop, status.", Severity.Info, ct)
                        .ConfigureAwait(false);
                    break;
            }
        }

        private async Task StopRunAsync(IServiceProvider services, string runKey, string command, CancellationToken ct)
        {
            if (_runs.TryRemove(runKey, out var handle))
            {
                handle.Cancellation.Cancel();
                handle.Cancellation.Dispose();
                logger.LogInformation("Control '{Command}' cancelled run {AQueenRunId} (key {RunKey}).",
                    command, handle.AQueenRunId, runKey);
                await NotifyOwnerAsync(services, $"Run {handle.AQueenRunId} stopped.", Severity.Info, ct).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning("Control '{Command}' for unknown run key {RunKey}; nothing to stop.", command, runKey);
                await NotifyOwnerAsync(services, "No active run to stop.", Severity.Info, ct).ConfigureAwait(false);
            }
        }

        private async Task ReportStatusAsync(IServiceProvider services, string runKey, CancellationToken ct)
        {
            if (!_runs.TryGetValue(runKey, out var handle))
            {
                await NotifyOwnerAsync(services, "No active run for that conversation.", Severity.Info, ct).ConfigureAwait(false);
                return;
            }

            var runFacade = services.GetRequiredService<IRunFacade>();
            var lookup = await runFacade.GetRunAsync(handle.AQueenRunId).ConfigureAwait(false);
            var status = lookup.IsSuccess ? lookup.Value.Status.ToString() : "Unknown";
            var goal = lookup.IsSuccess && !string.IsNullOrWhiteSpace(lookup.Value.Goal)
                ? $" on: {TruncateGoal(lookup.Value.Goal)}"
                : string.Empty;
            await NotifyOwnerAsync(services, $"Run {handle.AQueenRunId}: {status}{goal}.", Severity.Info, ct)
                .ConfigureAwait(false);
        }

        private void HandleAnswer(IServiceProvider services, InboundMessage message)
        {
            // AB#438: resume the run parked on IRunInputAwaiter.AwaitAnswerAsync for
            // this run key. TryResolve is a no-op (false) when no run is awaiting —
            // an /answer for a run that isn't paused, or one that already timed out.
            var awaiter = services.GetRequiredService<IRunInputAwaiter>();

            if (awaiter.TryResolve(message.RunId, message.Text))
            {
                logger.LogInformation("Answer resolved the await for run key {RunKey} via RunId match.", message.RunId);
                return;
            }

            // AB#451: AskOwner sends its question one-way via NotifyAsync, not into a
            // per-run Telegram thread, so the inbound /answer often carries no thread
            // id and its RunId won't match the awaiting run's key. Fall back to the
            // solo case: if exactly one run is awaiting input, that's unambiguously
            // the one this answer is for. Zero or multiple awaiting -> no-op.
            if (awaiter.TryResolveSingle(message.Text))
            {
                logger.LogInformation(
                    "Answer for run key {RunKey} resolved the lone awaiting run via single-awaiter fallback.",
                    message.RunId);
                return;
            }

            logger.LogWarning(
                "Answer for run key {RunKey} matched no awaiting run (no RunId match, not exactly one awaiter); ignoring: {Text}",
                message.RunId, Truncate(message.Text));
        }

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A status reply that fails to reach the owner must not crash the loop.")]
        private async Task NotifyOwnerAsync(IServiceProvider services, string text, Severity severity, CancellationToken ct)
        {
            try
            {
                var comms = services.GetRequiredService<ICommsClient>();
                await comms.NotifyAsync(
                    new NotifyMessage { Text = text, ChannelId = _options.ChannelId, Severity = severity },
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

        // Consumer-side state for one inbox-driven run.
        private sealed record RunHandle(string AQueenRunId, CancellationTokenSource Cancellation);
    }
}
