using AQueen.App.Business.Run;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.BackgroundTasks
{
    // Default IInboxRunStarter: maps a Goal message to a RunRequestDto and
    // delegates to IRunFacade.StartRunAsync (AB#365). The Telegram Goal supplies
    // only Text; the working directory comes from InboxConsumerOptions. No new
    // engine path — this reuses the same Register + enqueue surface as POST
    // /api/runs, so every inbox-started run runs under the existing
    // ExecutionContract (bounded, approval-gated, no shell).
    public sealed class RunFacadeInboxRunStarter(
        IRunFacade runFacade,
        IOptions<InboxConsumerOptions> options,
        ILogger<RunFacadeInboxRunStarter> logger) : IInboxRunStarter
    {
        private readonly InboxConsumerOptions _options = options.Value;

        public async Task<Result<string>> StartAsync(string goal, string workingDir, string channelId, Guid? inboxMessageId, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(goal);

            // AB#728: the consumer resolves workingDir from the message's channel.
            // Fall back to DefaultWorkingDir when it hands us nothing (single-project
            // config, or an unmapped channel) so existing behavior is unchanged.
            var resolvedWorkingDir = string.IsNullOrWhiteSpace(workingDir)
                ? _options.DefaultWorkingDir
                : workingDir;

            var result = await runFacade.StartRunAsync(new RunRequestDto
            {
                Goal = goal,
                WorkingDir = resolvedWorkingDir,
                ChannelId = channelId,
            }, RunSource.Telegram, inboxMessageId).ConfigureAwait(false);

            if (!result.IsSuccess)
            {
                logger.LogWarning(
                    "Inbox Goal could not start a run: {Code} {Message}",
                    result.Error.Code, result.Error.Message);
                return Result<string>.Fail(result.Error.Code, result.Error.Message);
            }

            logger.LogInformation("Inbox Goal started run {RunId}.", result.Value.RunId);
            return Result<string>.Ok(result.Value.RunId);
        }
    }
}
