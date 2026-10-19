using Comms.Models;

namespace AQueen.App.BackgroundTasks
{
    // AB#806: which AQueen run an inbound owner message (/answer or /control) targets,
    // resolved most-specific first. Extracted from the AB#453 /answer routing so
    // /control resolves runs exactly the same way:
    //   Topic    — the message arrived inside a run's forum topic; its (channel, thread
    //              id) pins the run (Comms sets RunId = thread id there, never the
    //              AQueen id). Thread ids are chat-local, so the channel is part of the key.
    //   Explicit — a caller-supplied run id candidate (e.g. the inbound RunId, or the
    //              AQueen run a /goal-time correlation key maps to).
    //   Single   — exactly one eligible run, so the target is unambiguous.
    // Each caller supplies what "this run accepts the message" means (the awaiter
    // resolving an answer, or the run being active for a control) and its own
    // single-target rule; the resolver owns only the order.
    //
    // topicIsAuthoritative: when true (/control), a message sent inside a topic that
    // does not map to an accepting run resolves to None instead of falling through —
    // a stop typed in a finished run's topic must never hit some other run. /answer
    // passes false and keeps falling through (an answer has no destructive effect).
    internal static class InboundRunResolver
    {
        internal delegate bool TrySingleTarget(out string runId);

        internal static InboundRunResolution Resolve(
            InboundMessage message,
            string channelId,
            IRunTopicMap topicMap,
            bool topicIsAuthoritative,
            IEnumerable<string> explicitRunIds,
            Func<string, bool> tryTarget,
            TrySingleTarget trySingle)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentNullException.ThrowIfNull(topicMap);
            ArgumentNullException.ThrowIfNull(explicitRunIds);
            ArgumentNullException.ThrowIfNull(tryTarget);
            ArgumentNullException.ThrowIfNull(trySingle);

            if (message.MessageThreadId is int threadId)
            {
                if (topicMap.GetRunId(channelId, threadId) is string topicRunId && tryTarget(topicRunId))
                {
                    return new InboundRunResolution(InboundRunTier.Topic, topicRunId);
                }

                if (topicIsAuthoritative)
                {
                    return default;
                }
            }

            foreach (var candidate in explicitRunIds)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && tryTarget(candidate))
                {
                    return new InboundRunResolution(InboundRunTier.Explicit, candidate);
                }
            }

            return trySingle(out var singleRunId)
                ? new InboundRunResolution(InboundRunTier.Single, singleRunId)
                : default;
        }
    }

    internal enum InboundRunTier
    {
        None,
        Topic,
        Explicit,
        Single,
    }

    // RunId may be null on the Single tier when the caller's single rule resolves
    // without exposing the id (the awaiter's atomic TryResolveSingle).
    internal readonly record struct InboundRunResolution(InboundRunTier Tier, string RunId)
    {
        internal bool IsResolved => Tier != InboundRunTier.None;
    }
}
