namespace AQueen.App.Data.Runs
{
    // ADR-0021: in-memory run binding store for tests. Same semantics as
    // EfRunBindingStore; every operation runs under one lock.
    public sealed class InMemoryRunBindingStore : IRunBindingStore
    {
        private readonly Dictionary<string, RunBinding> _bindings = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();
        private readonly TimeProvider _clock;

        public InMemoryRunBindingStore(TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(clock);
            _clock = clock;
        }

        public void Bind(string runId, string channelId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);

            lock (_gate)
            {
                _bindings[runId] = _bindings.TryGetValue(runId, out var existing)
                    ? existing with { ChannelId = channelId ?? string.Empty }
                    : new RunBinding(runId, channelId ?? string.Empty, null, _clock.GetUtcNow(), null, null);
            }
        }

        public void SetTopic(string runId, int threadId)
            => Update(runId, b => b with { ThreadId = threadId });

        public bool MarkCompletionNotified(string runId)
        {
            var now = _clock.GetUtcNow();
            return Update(runId, b => b.CompletionNotifiedAt is null ? b with { CompletionNotifiedAt = now } : null);
        }

        public void MarkTopicClosed(string runId)
        {
            var now = _clock.GetUtcNow();
            Update(runId, b => b.TopicClosedAt is null ? b with { TopicClosedAt = now } : null);
        }

        public void MarkPauseNotified(string runId)
        {
            var now = _clock.GetUtcNow();
            Update(runId, b => b with { PauseNotifiedAt = now });
        }

        public RunBinding Get(string runId)
        {
            lock (_gate)
            {
                return runId is not null && _bindings.TryGetValue(runId, out var binding) ? binding : null;
            }
        }

        public IReadOnlyList<RunBinding> GetAwaitingCompletionNotice()
        {
            lock (_gate)
            {
                return [.. _bindings.Values.Where(b => b.CompletionNotifiedAt is null)];
            }
        }

        private bool Update(string runId, Func<RunBinding, RunBinding> change)
        {
            lock (_gate)
            {
                if (runId is null || !_bindings.TryGetValue(runId, out var binding) || change(binding) is not { } changed)
                {
                    return false;
                }

                _bindings[runId] = changed;
                return true;
            }
        }
    }
}
