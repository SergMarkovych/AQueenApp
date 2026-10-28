namespace AQueen.App.BackgroundTasks
{
    // AB#806: the one place a started run is bound to its owner's Comms channel, used
    // by both start paths — a Telegram /goal (CommsInboxConsumer) and POST /api/runs
    // carrying a ChannelId (RunsController). Binding = record run->channel, create the
    // run's forum topic, register the run for completion reporting, ack the start.
    // After it, the run is "Telegram-bound": its questions, progress pings and result
    // land in that channel/topic and /control can address it.
    public interface IRunChannelBinder
    {
        // Best-effort on the Comms calls: a topic-create or ack failure (or a call that
        // exceeds the per-call timeout) is logged and the run keeps going (answers fall
        // back to single-awaiter routing). A blank channelId binds the run to the
        // configured InboxConsumer:ChannelId (unchanged single-channel behavior). The
        // run is registered for completion before any Comms call, and a run that is
        // already terminal once bound gets its completion notice immediately.
        // BindAsync = Record + AnnounceAsync.
        Task BindAsync(string aqueenRunId, string goal, string channelId, CancellationToken ct);

        // AB#857: the part of binding that makes no Comms call: the durable binding row,
        // the channel map and the completion registration. Fast, so POST /api/runs does it
        // before it answers.
        void Record(string aqueenRunId, string goal, string channelId);

        // AB#857: the Comms part of binding a Recorded run: its forum topic, the start ack,
        // and the completion notice of a run that already ended. Each call is bounded; POST
        // /api/runs leaves this to RunAnnouncementService so a slow Comms never holds it.
        Task AnnounceAsync(string aqueenRunId, string goal, string channelId, CancellationToken ct);
    }
}
