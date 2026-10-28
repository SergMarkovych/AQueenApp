using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using AQueen.App.Engine.Exceptions;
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
        IRunTopicMap topicMap,
        IRunChannelMap channelMap,
        IOptions<InboxConsumerOptions> options,
        ILogger<RunInputAwaiter> logger) : IRunInputAwaiter
    {
        private readonly InboxConsumerOptions _options = options.Value;

        // AB#805: the question rides alongside its TCS so the web UI can show what a
        // parked run is waiting on (TryGetPendingQuestion). Same slot, same lifetime:
        // added and removed together under the gate, so the question can never
        // outlive its awaiter.
        private readonly ConcurrentDictionary<string, PendingAnswer> _pending = new();

        // Guards the count-sensitive single-awaiter fallback (AB#451). The "exactly
        // one awaiting" decision in TryResolveSingle is a read-then-act that a bare
        // ConcurrentDictionary can't make atomic, so add/remove and the fallback all
        // take this lock; the keyed TryResolve path doesn't need it (it acts on one
        // known TCS).
        private readonly Lock _gate = new();

        public async Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            => (await AwaitCoreAsync(runId, question, timeout, ownerChannelOnly: false, ct).ConfigureAwait(false)).Text;

        // ADR-0022 Phase 4: a compile clarify. Same send, park and safe-pause contract, but only
        // an answer from the run's owner channel (TryResolveFromChannel / the origin-aware
        // single fallback) resolves it, and the answer comes back with its origin.
        public Task<OwnerAnswer> AwaitOwnerAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            => AwaitCoreAsync(runId, question, timeout, ownerChannelOnly: true, ct);

        private async Task<OwnerAnswer> AwaitCoreAsync(string runId, string question, TimeSpan timeout, bool ownerChannelOnly, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);
            ArgumentException.ThrowIfNullOrWhiteSpace(question);

            var tcs = new TaskCompletionSource<OwnerAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);

            // A second concurrent await on the same runId would silently orphan the
            // first awaiter's TCS. Reject it loudly rather than lose a run. Under the
            // gate so TryResolveSingle never sees a half-applied count.
            lock (_gate)
            {
                if (!_pending.TryAdd(runId, new PendingAnswer(tcs, question, ownerChannelOnly)))
                {
                    throw new InvalidOperationException($"Run {runId} already has a pending answer await.");
                }
            }

            try
            {
                // AB#518: if the question was never delivered (Comms outage), there is
                // zero chance of an answer. Fail-fast to the safe-pause path instead of
                // parking the SERIAL executor on the full answer timeout (default 1h) —
                // an undelivered question is pure dead time that stalls the whole queue.
                if (!await SendQuestionAsync(runId, question, ct).ConfigureAwait(false))
                {
                    // AB#805: the slot is parked (and visible to the web UI) while the send
                    // is in flight, so the question may already have been answered through
                    // the UI. A real answer wins over the delivery failure.
                    if (tcs.Task.IsCompletedSuccessfully)
                    {
                        return await tcs.Task.ConfigureAwait(false);
                    }

                    // AB#866: its own TimeoutException subtype, so a caller can report "never
                    // delivered" apart from "not answered in time".
                    throw new QuestionUndeliveredException(
                        $"Question for run {runId} could not be delivered (Comms unreachable); "
                        + "safe-pausing immediately (no guessed answer).");
                }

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
                // Always release the slot, on success, timeout, or cancel. Under the
                // gate so the count TryResolveSingle reads stays consistent.
                lock (_gate)
                {
                    _pending.TryRemove(runId, out _);
                }
            }
        }

        public bool TryResolve(string runId, string answer)
        {
            if (string.IsNullOrWhiteSpace(runId) || !_pending.TryGetValue(runId, out var pending))
            {
                // Unknown run id, or no awaiter parked: no-op.
                return false;
            }

            // ADR-0022 Phase 4: this path carries no origin (the HTTP API, an unmatched short
            // id), so it never answers a compile clarify.
            if (pending.OwnerChannelOnly)
            {
                logger.LogWarning("Run {RunId} waits on a compile clarify; an answer with no owner-channel origin was refused.", runId);
                return false;
            }

            // TrySetResult is false if the TCS was already completed (a duplicate
            // /answer racing the timeout) — treat that as "nothing resolved".
            return pending.Completion.TrySetResult(new OwnerAnswer(answer, null));
        }

        public bool TryResolveFromChannel(string runId, string answer, AnswerOrigin origin)
        {
            if (string.IsNullOrWhiteSpace(runId) || !_pending.TryGetValue(runId, out var pending))
            {
                return false;
            }

            if (pending.OwnerChannelOnly && !IsOwnerChannel(runId, origin))
            {
                logger.LogWarning(
                    "Run {RunId} waits on a compile clarify; an answer from channel '{ChannelId}', not the run's owner channel, was refused.",
                    runId, origin?.ChannelId);
                return false;
            }

            return pending.Completion.TrySetResult(new OwnerAnswer(answer, origin));
        }

        public bool IsOwnerChannelOnly(string runId)
            => !string.IsNullOrWhiteSpace(runId)
                && _pending.TryGetValue(runId, out var pending)
                && pending.OwnerChannelOnly
                && !pending.Completion.Task.IsCompleted;

        // The run's owner channel is the one it is bound to, else the configured owner channel
        // (where its question went). An empty key matches nothing, so an unbound run on a host
        // with no owner ChannelId cannot be clarified and safe-pauses on its timeout.
        private bool IsOwnerChannel(string runId, AnswerOrigin origin)
        {
            if (origin is null)
            {
                return false;
            }

            var expected = RunChannel.Resolve(channelMap.Get(runId), _options.ChannelId);
            var actual = RunChannel.Resolve(origin.ChannelId, _options.ChannelId);
            return !string.IsNullOrEmpty(expected) && string.Equals(expected, actual, StringComparison.Ordinal);
        }

        public bool TryGetPendingQuestion(string runId, out string question)
        {
            // A completed TCS is resolved-but-not-yet-released (its awaiter's finally
            // has not run): report it as no longer pending so a second answer can't
            // be offered for a question that was already answered.
            if (!string.IsNullOrWhiteSpace(runId)
                && _pending.TryGetValue(runId, out var pending)
                && !pending.Completion.Task.IsCompleted)
            {
                question = pending.Question;
                return true;
            }

            question = null;
            return false;
        }

        public bool TryResolveSingle(string answer, Func<string, bool> inScope, out string runId, out IReadOnlyList<string> awaitingRunIds)
            => ResolveSingle(answer, inScope, origin: null, out runId, out awaitingRunIds);

        public bool TryResolveSingle(string answer, Func<string, bool> inScope, AnswerOrigin origin, out string runId, out IReadOnlyList<string> awaitingRunIds)
            => ResolveSingle(answer, inScope, origin, out runId, out awaitingRunIds);

        // A compile clarify is a candidate only when the answer came from its owner channel.
        private bool ResolveSingle(string answer, Func<string, bool> inScope, AnswerOrigin origin, out string runId, out IReadOnlyList<string> awaitingRunIds)
        {
            ArgumentNullException.ThrowIfNull(inScope);

            // The "exactly one in scope awaiting" read and the resolve must be one atomic
            // step, or a second await landing between them would let us resolve the wrong
            // (now-ambiguous) run. Hold the gate across both. A resolved-but-not-yet-
            // released slot is not awaiting (as in TryGetPendingQuestion).
            lock (_gate)
            {
                var awaiting = _pending
                    .Where(entry => !entry.Value.Completion.Task.IsCompleted && inScope(entry.Key)
                        && (!entry.Value.OwnerChannelOnly || IsOwnerChannel(entry.Key, origin)))
                    .ToList();
                awaitingRunIds = [.. awaiting.Select(entry => entry.Key)];
                if (awaiting.Count == 1 && awaiting[0].Value.Completion.TrySetResult(new OwnerAnswer(answer, origin)))
                {
                    runId = awaiting[0].Key;
                    return true;
                }

                runId = null;
                return false;
            }
        }

        // AB#518: sending the question is best-effort on the NETWORK call only. A Comms
        // outage (service down — HttpRequestException "connection refused") must NOT
        // propagate out of the run: it would crash RunExecutionService and leave the run
        // failed with no outcome.json. We log and swallow the send failure and return
        // false, so the caller fail-fasts to the safe-pause path immediately rather than
        // parking the serial executor for the full answer timeout. Genuine caller
        // cancellation is re-thrown so the engine's own path runs.
        //
        // Scope/DI resolution and the topic lookup are OUTSIDE the try: a DI-resolution
        // or topic-map failure is a programming/config fault, not a Comms outage, and
        // must surface (not be mislabeled "Comms unreachable" and silently swallowed).
        // Returns true when the question was actually delivered.
        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "A failure to deliver the question to the owner (Comms down) "
                + "must not crash the run; it is logged and the run safe-pauses immediately.")]
        private async Task<bool> SendQuestionAsync(string runId, string question, CancellationToken ct)
        {
            using var scope = scopeFactory.CreateScope();
            var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
            // AB#453: thread the question into the run's forum topic when it has one, so
            // the owner's reply comes back carrying that thread id and tier-1 routing can
            // pin it to this run. Null (no topic) routes to the group root — harmless.
            var threadId = topicMap.GetThreadId(runId);
            // AB#729: ask on the run's own channel (the channel its goal arrived on),
            // falling back to the configured single ChannelId for an unmapped run.
            var channelId = channelMap.Get(runId);
            if (string.IsNullOrEmpty(channelId))
            {
                channelId = _options.ChannelId;
            }

            try
            {
                await comms.NotifyAsync(
                    new NotifyMessage
                    {
                        Text = question,
                        ChannelId = channelId,
                        Severity = Severity.Info,
                        MessageThreadId = threadId,
                    },
                    ct).ConfigureAwait(false);
                logger.LogInformation("Run {RunId} paused awaiting a human answer; question sent to owner.", runId);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Run {RunId} could not send its question to the owner (Comms unreachable); "
                    + "the run will safe-pause immediately.", runId);
                return false;
            }
        }

        private sealed record PendingAnswer(TaskCompletionSource<OwnerAnswer> Completion, string Question, bool OwnerChannelOnly);
    }
}
