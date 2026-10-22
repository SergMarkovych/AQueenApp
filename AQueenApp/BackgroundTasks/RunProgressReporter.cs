using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using AQueen.Types.Ledger;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // AB#806: periodic progress pings for Telegram-bound runs. Every
    // InboxConsumer:ProgressIntervalSeconds it reads each active bound run's ledger
    // through IRunFacade.GetLedgerAsync (the same reader GET /api/runs/{id}/ledger
    // uses — the engine is never touched) and posts one short line into the run's
    // topic, but ONLY when the last step number advanced since the previous ping.
    // Observational only: any read or notify failure is logged and skipped, it can
    // never affect a run. Registered only when InboxConsumer:Enabled.
    //
    // Lifetime: hosted-service singleton. IRunFacade and ICommsClient are scoped, so
    // they are resolved per tick inside a fresh scope; the topic/channel maps and the
    // completion notifier (the active-run source) are singletons.
    public sealed class RunProgressReporter(
        IServiceScopeFactory scopeFactory,
        IRunTopicMap topicMap,
        IRunChannelMap channelMap,
        IOptions<InboxConsumerOptions> options,
        TimeProvider timeProvider,
        ILogger<RunProgressReporter> logger) : BackgroundService
    {
        private readonly InboxConsumerOptions _options = options.Value;

        // Last step number pinged per run, so a ping goes out only on advance.
        private readonly ConcurrentDictionary<string, int> _lastPingedStep = new(StringComparer.Ordinal);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_options.Enabled || _options.ProgressIntervalSeconds <= 0)
            {
                logger.LogInformation(
                    "Run progress pings disabled (InboxConsumer:Enabled={Enabled}, ProgressIntervalSeconds={Interval}).",
                    _options.Enabled, _options.ProgressIntervalSeconds);
                return;
            }

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.ProgressIntervalSeconds), timeProvider);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    await ReportOnceAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutting down.
            }
        }

        // One pass over the active Telegram-bound runs. Extracted so tests drive ticks
        // deterministically without a timer.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A progress ping is best-effort: one run's ledger-read or notify "
                + "failure is logged and the pass moves on; it must never affect a run.")]
        internal async Task ReportOnceAsync(CancellationToken ct)
        {
            using var scope = scopeFactory.CreateScope();
            var activeRunIds = scope.ServiceProvider.GetRequiredService<IRunCompletionNotifier>().GetRegisteredRunIds();

            // Forget runs that are no longer bound (reported terminal) so the table
            // cannot grow without bound.
            foreach (var runId in _lastPingedStep.Keys)
            {
                if (!activeRunIds.Contains(runId, StringComparer.Ordinal))
                {
                    _lastPingedStep.TryRemove(runId, out _);
                }
            }

            if (activeRunIds.Count == 0)
            {
                return;
            }

            var runFacade = scope.ServiceProvider.GetRequiredService<IRunFacade>();
            var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
            foreach (var runId in activeRunIds)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await ReportRunAsync(runFacade, comms, runId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Progress ping for run {RunId} failed; the run is unaffected.", runId);
                }
            }
        }

        private async Task ReportRunAsync(IRunFacade runFacade, ICommsClient comms, string runId, CancellationToken ct)
        {
            // Every bound run has a channel mapping (the binder records the default for a
            // blank channel). None means the run completed after the active-run snapshot
            // and its mappings were cleared — a ping now would land outside any topic.
            var channelId = channelMap.Get(runId);
            if (string.IsNullOrEmpty(channelId))
            {
                return;
            }

            var ledger = await runFacade.GetLedgerAsync(runId, ct).ConfigureAwait(false);
            if (!ledger.IsSuccess)
            {
                return;
            }

            // ADR-0022: the compiler's step-0 control-plane events are not steps to ping.
            var steps = ControlPlaneLedger.ExecutionSteps(ledger.Value);
            if (steps.Count == 0)
            {
                return;
            }

            var last = steps[^1];
            var lastPinged = _lastPingedStep.GetValueOrDefault(runId);
            if (last.StepNumber <= lastPinged)
            {
                return;
            }

            var threadId = topicMap.GetThreadId(runId);
            await comms.NotifyAsync(
                new NotifyMessage
                {
                    Text = FormatPing(runId, last, inTopic: threadId is not null),
                    ChannelId = channelId,
                    Severity = Severity.Info,
                    MessageThreadId = threadId,
                },
                ct).ConfigureAwait(false);

            // Advance only after a delivered ping, so a Comms blip retries next tick.
            _lastPingedStep[runId] = last.StepNumber;
        }

        // "step 12: replace_in_file src/X.cs - verification Fail". Outside a topic the
        // short run id is prefixed so concurrent runs stay distinguishable.
        internal static string FormatPing(string runId, ExecutionLedgerEntry entry, bool inTopic)
        {
            ArgumentNullException.ThrowIfNull(entry);

            var text = new StringBuilder();
            if (!inTopic)
            {
                text.Append("Run ").Append(RunText.ShortId(runId)).Append(' ');
            }

            text.Append("step ").Append(entry.StepNumber.ToString(CultureInfo.InvariantCulture)).Append(':');
            if (entry.ChosenAction is not null)
            {
                text.Append(' ').Append(JsonNamingPolicy.SnakeCaseLower.ConvertName(entry.ChosenAction.Kind.ToString()));
                if (entry.ChosenAction.Input.ValueKind == JsonValueKind.Object
                    && entry.ChosenAction.Input.TryGetProperty("path", out var path)
                    && path.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(path.GetString()))
                {
                    text.Append(' ').Append(path.GetString());
                }
            }

            if (entry.VerificationResult is not null)
            {
                text.Append(" - verification ").Append(entry.VerificationResult.Status.ToString());
            }

            return text.ToString();
        }
    }
}
