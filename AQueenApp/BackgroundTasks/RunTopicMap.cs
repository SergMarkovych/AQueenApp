using System.Collections.Concurrent;

namespace AQueen.App.BackgroundTasks
{
    // Default IRunTopicMap (AB#453). Singleton: it holds cross-run correlation state
    // that both the inbox consumer (a hosted-service singleton) and the completion
    // notifier touch, and it must outlive any request scope — the same lifetime
    // argument as IRunInputAwaiter / IRunCompletionNotifier.
    //
    // Two dictionaries kept consistent: a forward run->thread map and a reverse
    // thread->run map. Set writes both; Remove looks up the thread via the forward
    // map and clears both. Pure memory, so every method is synchronous.
    public sealed class RunTopicMap : IRunTopicMap
    {
        private readonly ConcurrentDictionary<string, int> _byRun = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, string> _byThread = new();

        public void Set(string runId, int messageThreadId)
        {
            if (string.IsNullOrWhiteSpace(runId))
            {
                return;
            }

            // AB#502: a re-Set to a different thread leaves the old thread->run
            // reverse entry dangling; drop it so the reverse dict can't accumulate
            // orphans that would mis-route a later /answer.
            if (_byRun.TryGetValue(runId, out var oldThread) && oldThread != messageThreadId)
            {
                _byThread.TryRemove(oldThread, out _);
            }

            _byRun[runId] = messageThreadId;
            _byThread[messageThreadId] = runId;
        }

        public int? GetThreadId(string runId)
        {
            if (!string.IsNullOrWhiteSpace(runId) && _byRun.TryGetValue(runId, out var threadId))
            {
                return threadId;
            }

            return null;
        }

        public string GetRunId(int messageThreadId)
            => _byThread.TryGetValue(messageThreadId, out var runId) ? runId : null;

        public void Remove(string runId)
        {
            if (!string.IsNullOrWhiteSpace(runId) && _byRun.TryRemove(runId, out var threadId))
            {
                _byThread.TryRemove(threadId, out _);
            }
        }
    }
}
