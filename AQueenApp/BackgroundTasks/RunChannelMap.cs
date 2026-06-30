using System.Collections.Concurrent;

namespace AQueen.App.BackgroundTasks
{
    // Default IRunChannelMap (AB#729). Singleton: the inbox consumer sets a run's
    // channel on goal start and the completion notifier / awaiter / approval gate
    // read it, all from hosted-service singletons that outlive any request scope —
    // the same lifetime argument as IRunTopicMap. Pure memory, so every method is
    // synchronous. Ordinal keys on both the run id and the channel id: the channel
    // id must round-trip exactly to the value Comms stamped inbound.
    public sealed class RunChannelMap : IRunChannelMap
    {
        private readonly ConcurrentDictionary<string, string> _byRun = new(StringComparer.Ordinal);

        public void Set(string runId, string channelId)
        {
            if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(channelId))
            {
                return;
            }

            _byRun[runId] = channelId;
        }

        public string Get(string runId)
            => !string.IsNullOrWhiteSpace(runId) && _byRun.TryGetValue(runId, out var channelId)
                ? channelId
                : null;

        public void Remove(string runId)
        {
            if (!string.IsNullOrWhiteSpace(runId))
            {
                _byRun.TryRemove(runId, out _);
            }
        }
    }
}
