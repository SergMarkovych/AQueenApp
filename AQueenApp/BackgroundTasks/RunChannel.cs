namespace AQueen.App.BackgroundTasks
{
    // AB#806: the one rule for "which channel is this run / message on". A null or
    // empty channel id means the configured single InboxConsumer:ChannelId (single-
    // channel deployment), so a run bound with no channel and a message that carries
    // none compare equal to one that names the default channel explicitly.
    internal static class RunChannel
    {
        internal static string Resolve(string channelId, string defaultChannelId)
            => string.IsNullOrEmpty(channelId) ? defaultChannelId : channelId;
    }
}
