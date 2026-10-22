using System.Diagnostics.CodeAnalysis;
using AQueen.App.Engine.Exceptions;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // Singleton like RunInputAwaiter, and routed the same way: the run's own channel and topic
    // when it has them, else the configured owner ChannelId. ICommsClient is scoped, so it is
    // resolved per notice through the scope factory.
    public sealed class CommsCompilerRefusalNotifier(
        IServiceScopeFactory scopeFactory,
        IRunTopicMap topicMap,
        IRunChannelMap channelMap,
        IOptions<InboxConsumerOptions> options,
        ILogger<CommsCompilerRefusalNotifier> logger) : ICompilerRefusalNotifier
    {
        private readonly InboxConsumerOptions _options = options.Value;

        [SuppressMessage("Design", "CA1031:Do not catch general exception types",
            Justification = "The run is already refused; a notice that cannot be delivered is logged, never allowed to change that.")]
        public async Task<bool> NotifyRefusalAsync(string runId, CompileRefusalCode code, string detail, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(runId);

            var channelId = channelMap.Get(runId);
            if (string.IsNullOrEmpty(channelId))
            {
                channelId = _options.ChannelId;
            }

            try
            {
                using var scope = scopeFactory.CreateScope();
                var comms = scope.ServiceProvider.GetRequiredService<ICommsClient>();
                await comms.NotifyAsync(
                    new NotifyMessage
                    {
                        Text = Text(runId, code, detail),
                        ChannelId = channelId,
                        Severity = Severity.Warning,
                        MessageThreadId = topicMap.GetThreadId(runId),
                    },
                    ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The refusal notice for run {RunId} ({ReasonCode}) did not reach the owner; the run stays refused.", runId, code);
                return false;
            }
        }

        internal static string Text(string runId, CompileRefusalCode code, string detail)
            => $"Run {runId} was refused before it started ({ContractRefusedException.WireName(code)}): {detail}\n"
                + "The run stays refused and no reply reopens it. If the request was legitimate, submit it again as a new run.";
    }
}
