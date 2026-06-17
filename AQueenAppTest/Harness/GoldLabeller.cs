using System.Text;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;

namespace AQueen.Tests.Harness
{
    // Second, INDEPENDENT labeller for inter-annotator agreement (AB#558). It is
    // an ORACLE, not a reviewer: it is shown the case facts and asked for the
    // CORRECT verdict, with NO mechanical floor and NO clamp. Pairing its verdict
    // with the seed label lets the Python stats layer compute Cohen's kappa.
    // It reuses the Critic's submit_verdict tool schema and verdict-extraction
    // path (ParseToolInput) but deliberately not ClampToFloor.
    internal static class GoldLabeller
    {
        private const string CallerActorId = "gold-labeller";

        private const string SystemRole =
            "You are an INDEPENDENT labeller for AQueen's Critic gold set. You are shown the "
            + "facts of a single completed task run: the goal, the success criteria and their "
            + "mechanical results, the steps the agent took, the overall run outcome, and any "
            + "file changes. Your job is to decide the CORRECT verdict for this run as a "
            + "ground-truth oracle. You are NOT reviewing against a floor and you do NOT clamp: "
            + "judge the case on its own merits. Submit your verdict by calling the "
            + "submit_verdict tool. Do not answer in free text. Rules:\n"
            + "- pass: every shown success criterion passed and the run achieved its goal "
            + "cleanly.\n"
            + "- concerns: the goal was met but something is off (a stopped/incomplete run, a "
            + "wandering trajectory, or an edit that changed code unrelated to the goal).\n"
            + "- fail: a success criterion failed or the run did not achieve its goal.\n"
            + "Base your verdict only on evidence visible in this prompt.";

        public static async Task<(CriticVerdict Verdict, string LabellerId)?> LabelAsync(
            ExecutionContract contract,
            IReadOnlyList<ExecutionLedgerEntry> ledger,
            OutcomeResult runResult,
            IReadOnlyList<CriterionResult> successCriteria,
            DiffSnapshot diff,
            IModelGateway gateway,
            string? labellerModelId,
            CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(contract);
            ArgumentNullException.ThrowIfNull(ledger);
            ArgumentNullException.ThrowIfNull(successCriteria);
            ArgumentNullException.ThrowIfNull(diff);
            ArgumentNullException.ThrowIfNull(gateway);

            var tools = new[]
            {
                new ToolDefinition(
                    Name: Critic.SubmitVerdictTool,
                    Description: "Submit the labeller's verdict. The verdict field is one of pass / concerns / fail; notes is a one or two sentence rationale.",
                    InputSchema: Critic.VerdictToolSchema,
                    CacheControl: null),
            };

            var request = new ModelRequest(
                RunId: contract.RunId,
                ContractId: contract.ContractId,
                TaskId: contract.TaskId,
                StepNumber: 0,
                CallerActorId: CallerActorId,
                ModelProfileRef: contract.ModelProfileRef,
                SystemPrompt: [new SystemPromptPart(SystemRole, null)],
                Messages: [new Message(MessageRole.User, [new TextBlock(BuildLabelPrompt(contract, ledger, runResult, successCriteria, diff))])],
                Tools: tools,
                MaxOutputTokens: 4096,
                Temperature: 0m,
                StopSequences: [],
                CacheStrategy: CacheStrategy.None,
                ToolChoice: ToolChoice.Required);

            ModelResponse response;
            try
            {
                response = await gateway.CallAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // A labeller call failure (timeout/5xx) must DEGRADE to seed-only,
                // not abort the run or fabricate a verdict. Abstention is honest.
                return null;
            }

            var toolUse = response.Content
                .OfType<ToolUseBlock>()
                .FirstOrDefault(t => string.Equals(t.Name, Critic.SubmitVerdictTool, StringComparison.Ordinal));
            if (toolUse is null)
            {
                // No clean submit_verdict tool call and NO text fallback: the
                // labeller is a tool-call-or-nothing oracle. Abstain rather than
                // coerce a fabricated confident verdict into the kappa stats.
                return null;
            }

            var (verdict, _) = Critic.ParseToolInput(toolUse.Input);

            var modelId = !string.IsNullOrEmpty(labellerModelId)
                ? labellerModelId
                : response.ModelId;
            return (verdict, "llm-judge:" + modelId);
        }

        private static string BuildLabelPrompt(
            ExecutionContract contract,
            IReadOnlyList<ExecutionLedgerEntry> ledger,
            OutcomeResult runResult,
            IReadOnlyList<CriterionResult> criteria,
            DiffSnapshot diff)
        {
            var sb = new StringBuilder();
            sb.Append("Goal: ").Append(contract.Goal).Append("\n\n");
            sb.Append("Run outcome: ").Append(runResult).Append("\n\n");

            sb.Append("Success criteria (mechanical results):\n");
            if (criteria.Count == 0)
            {
                sb.Append("  (none)\n");
            }
            else
            {
                foreach (var c in criteria)
                {
                    var desc = FindCriterionDescription(contract, c.CriterionId);
                    sb.Append("  - ").Append(c.CriterionId).Append(": ").Append(c.Status);
                    if (desc is not null)
                    {
                        sb.Append("  (").Append(desc).Append(')');
                    }
                    sb.Append('\n');
                }
            }

            sb.Append("\nSteps (").Append(ledger.Count).Append("):\n");
            foreach (var entry in ledger)
            {
                sb.Append("  step ").Append(entry.StepNumber)
                  .Append(": action=").Append(entry.ChosenAction.Kind)
                  .Append(", actionStatus=").Append(entry.ActualResult.Status)
                  .Append(", verification=").Append(entry.VerificationResult.Status)
                  .Append('\n');
            }

            sb.Append("\nFile changes (").Append(diff.Entries.Count).Append(" file(s)):\n");
            if (diff.Entries.Count == 0)
            {
                sb.Append("  (none)\n");
            }
            else
            {
                foreach (var e in diff.Entries)
                {
                    if (e.Status == DiffStatus.Modified)
                    {
                        sb.Append("  ").Append(e.Path).Append(" (Modified):\n");
                        var rendered = Critic.RenderLineDiff(e.BeforeContent, e.AfterContent);
                        foreach (var line in rendered.Split('\n'))
                        {
                            sb.Append("    ").Append(line).Append('\n');
                        }
                    }
                    else
                    {
                        sb.Append("  ").Append(e.Path).Append(" (").Append(e.Status).Append(")\n");
                    }
                }
            }

            sb.Append("\nAs an independent labeller, submit the CORRECT verdict (pass / concerns / fail) for this case via the submit_verdict tool.\n");
            return sb.ToString();
        }

        private static string? FindCriterionDescription(ExecutionContract contract, string criterionId)
        {
            foreach (var c in contract.SuccessCriteria)
            {
                if (string.Equals(c.Id, criterionId, StringComparison.Ordinal))
                {
                    return c.Description;
                }
            }
            return null;
        }
    }
}
