using System.Collections.Concurrent;

namespace AQueen.App.BackgroundTasks
{
    // Default IRunTopicMap (AB#453). Singleton: it holds cross-run correlation state
    // that both the inbox consumer (a hosted-service singleton) and the completion
    // notifier touch, and it must outlive any request scope — the same lifetime
    // argument as IRunInputAwaiter / IRunCompletionNotifier.
    //
    // Two dictionaries kept consistent: a forward run->(channel, thread) map and a
    // reverse (channel, thread)->run map. AB#806: thread ids are only unique within
    // one Telegram chat, so the reverse key carries the channel. Set writes both;
    // Remove looks up the key via the forward map and clears both. Pure memory, so
    // every method is synchronous.
    public sealed class RunTopicMap : IRunTopicMap
    {
        private readonly ConcurrentDictionary<string, TopicKey> _byRun = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<TopicKey, string> _byTopic = new();

        public void Set(string runId, string channelId, int messageThreadId)
        {
            if (string.IsNullOrWhiteSpace(runId))
            {
                return;
            }

            var key = new TopicKey(channelId ?? string.Empty, messageThreadId);

            // AB#502: a re-Set to a different topic leaves the old reverse entry
            // dangling; drop it so the reverse dict can't accumulate orphans that
            // would mis-route a later /answer.
            if (_byRun.TryGetValue(runId, out var oldKey) && oldKey != key)
            {
                _byTopic.TryRemove(oldKey, out _);
            }

            _byRun[runId] = key;
            _byTopic[key] = runId;
        }

        public int? GetThreadId(string runId)
        {
            if (!string.IsNullOrWhiteSpace(runId) && _byRun.TryGetValue(runId, out var key))
            {
                return key.ThreadId;
            }

            return null;
        }

        public string GetRunId(string channelId, int messageThreadId)
            => _byTopic.TryGetValue(new TopicKey(channelId ?? string.Empty, messageThreadId), out var runId) ? runId : null;

        public void Remove(string runId)
        {
            if (!string.IsNullOrWhiteSpace(runId) && _byRun.TryRemove(runId, out var key))
            {
                _byTopic.TryRemove(key, out _);
            }
        }

        // Ordinal channel id (it must round-trip exactly to the value Comms stamps
        // inbound) + the chat-local thread id.
        private readonly record struct TopicKey(string ChannelId, int ThreadId);
    }
}
