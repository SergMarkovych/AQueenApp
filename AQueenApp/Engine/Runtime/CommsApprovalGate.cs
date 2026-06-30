using AQueen.App.BackgroundTasks;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Ledger;
using Comms.Helper;
using Comms.Models;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Runtime;

// Comms-backed approval gate (T7 / AB#226). Translates a decided AgentAction
// into an opaque Comms ApprovalRequest, asks a human via Comms, and maps the
// Answer to approved/denied. Comms is domain-blind: the request carries only a
// generic yes/no question (the action kind + a contract id for traceability),
// never AQueen domain semantics.
//
// Fail-closed everywhere:
//   - Answer.IsConfirmed is true only on an explicit "confirm" answer; a denial
//     or a Comms-side timeout (Outcome == TimedOut) yields false.
//   - The Comms client can also throw (TimeoutException on its MaxTotalWait,
//     HttpRequestException on transport failure). Any such throw is caught and
//     mapped to a denial — never propagated, never fail-open.
//   - Genuine caller cancellation (ct) is re-thrown so the engine's own
//     cancellation path runs unchanged; it is not swallowed as a denial.
public sealed class CommsApprovalGate(ICommsClient comms, IRunChannelMap channelMap, IOptions<ApprovalOptions> options)
    : IApprovalGate
{
    private readonly ApprovalOptions _options = options.Value;

    public async Task<ApprovalDecision> RequestAsync(
        AgentAction action,
        ExecutionContract contract,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(contract);

        // AB#729: ask for approval on the run's own channel (the channel its goal
        // arrived on), falling back to the configured ApprovalOptions.ChannelId for an
        // unmapped run (HTTP-started, or a single-channel deployment).
        var channelId = channelMap.Get(contract.RunId.ToString());
        if (string.IsNullOrEmpty(channelId))
        {
            channelId = _options.ChannelId;
        }

        var request = new ApprovalRequest
        {
            Question =
                $"Approve agent action '{action.Kind}' for contract {contract.ContractId}? "
                + "Confirm to allow execution; Deny to block it.",
            Choices = YesNo.Choices,
            ChannelId = channelId,
            PolicyName = _options.PolicyName,
            Severity = Severity.Warning,
        };

        Answer answer;
        try
        {
            answer = await comms.AskAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The engine itself is cancelling — let its cancellation path run.
            throw;
        }
        catch (TimeoutException ex)
        {
            return ApprovalDecision.Deny("approval_timeout: " + ex.Message);
        }
        catch (Exception ex)
        {
            // Any failure to reach the human is a denial. Never fail open.
            return ApprovalDecision.Deny("approval_error: " + ex.Message);
        }

        if (answer.IsConfirmed)
        {
            return ApprovalDecision.Allow("approved by human");
        }

        var reason = answer.Outcome == AnswerOutcome.TimedOut
            ? "approval_timeout"
            : "approval_denied";
        return ApprovalDecision.Deny(reason);
    }
}
