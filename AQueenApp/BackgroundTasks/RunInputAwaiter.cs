using System.Collections.Concurrent;
using AQueen.Types.Configurations;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // Singleton awaiter backing IRunInputAwaiter (AB#438). One TaskCompletionSource
    // per parked run, keyed by RunId. Singleton because both sides of the rendezvous
    // live in singletons that outlive any request scope: the engine's run executor
    // and the inbox consumer (a hosted service). ICommsClient is scoped, so the
    // question is sent through a transient ICommsClient instance the caller passes —
    // here we resolve it lazily per-await via the injected factory to avoid a
    // captive scoped dependency.
    //
    // The TCS uses RunContinuationsAsynchronously so TryResolve (called from the
    // inbox poll loop) never runs the awaiting run's continuation inline on the
    // poll thread.
    public sealed class RunInputAwaiter(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        IOptions<InboxConsumerOptions> options,
        ILogger<RunInputAwaiter> logger) : IRunInputAwaiter
    {
        private readonly InboxConsumerOptions _options = options.Value;

        private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new();

        public async Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);
            ArgumentException.ThrowIfNullOrWhiteSpace(question);

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            // A second concurrent await on the same runId would silently orphan the
            // first awaiter's TCS. Reject it loudly rather than lose a run.
            if (!_pending.TryAdd(runId, tcs))
            {
                throw new InvalidOperationException($"Run {runId} already has a pending answer await.");
            }

            try
            {
                await SendQuestionAsync(runId, question, ct).ConfigureAwait(false);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delay = Task.Delay(timeout, timeProvider, timeoutCts.Token);
                var completed = await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false);

                if (completed == tcs.Task)
                {
                    // Cancel the delay so its timer is released promptly.
                    timeoutCts.Cancel();
                    return await tcs.Task.ConfigureAwait(false);
                }

                // The delay won. Distinguish caller-cancellation from a real timeout
                // so the engine's own cancellation path runs unchanged.
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException(
                    $"No answer for run {runId} within {timeout.TotalSeconds:0.#}s; safe-pausing (no guessed answer).");
            }
            finally
            {
                // Always release the slot, on success, timeout, or cancel.
                _pending.TryRemove(runId, out _);
            }
        }

        public bool TryResolve(string runId, string answer)
        {
            if (string.IsNullOrWhiteSpace(runId) || !_pending.TryGetValue(runId, out var tcs))
            {
                // Unknown run id, or no awaiter parked: no-op.
                return false;
            }

            // TrySetResult is false if the TCS was already completed (a duplicate
            // /answer racing the timeout) — treat that as "nothing resolved".
            return tcs.TrySetResult(answer);
        }

        private async Task SendQuestionAsync(string runId, string question, CancellationToken ct)
        {
            using var scope = scopeFactory.CreateScope();
            var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
            await comms.NotifyAsync(
                new NotifyMessage { Text = question, ChannelId = _options.ChannelId, Severity = Severity.Info },
                ct).ConfigureAwait(false);
            logger.LogInformation("Run {RunId} paused awaiting a human answer; question sent to owner.", runId);
        }
    }
}
