using System.Text;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

// "Clean up code" (ADR-0025 D2, AB#913): restructure the production code without changing what it
// does. Tests and build configuration are frozen and none may be added; every existing test must
// still pass, and at least one production file must change (ProductionChangedCheck). Gate-1 sees
// the goal and the producer-visible criteria, so restructuring that serves the goal is not flagged.
public sealed class CleanUpPromptTemplate : IAntPromptTemplate
{
    private const string Rules =
        AntPromptRules.Role
        + "Your goal: restructure the production code as the contract goal asks, without changing what it does.\n"
        + AntPromptRules.ToolRules
        + "- Change how the code is written, not what it does: keep every behaviour, public result and error the same.\n"
        + "- Do not add, edit or delete any test file or build configuration file (project, solution, props, targets and settings files).\n"
        + "- Every existing test must still pass. At least one production file must actually change.\n"
        + "- Keep the change within the goal. Do NOT modify unrelated methods or files.\n"
        + "- Make each change with a tool call — do not describe it in prose.\n"
        + "- When the code is cleaned up and the tests pass, reply with a short summary of what you changed, and NO tool call.\n"
        + AntPromptRules.AskOwnerAndBounds;

    private const string NoToolCallNudge =
        "Your previous reply contained no tool call. To make progress you MUST respond with a tool call: "
        + "replace_in_file, edit_file or create_file to make the next change, or run_tests to check progress. "
        + "Do not describe the change in prose.";

    public TaskKind Kind => TaskKind.Refactor;

    public string Name => TaskKindNames.Refactor;

    public string SystemRules => Rules;

    public string NoToolCall => NoToolCallNudge;

    public string Observation(string observationText)
        => "Observation:\n" + observationText + "\nDecide the next action to clean up the code without changing what it does.";

    // A clean-up excuses no failing test (CriterionCommands.KeepsBaselineRed).
    public string BaselineRed(IReadOnlyList<string> tests) => string.Empty;

    public string Verification(string exitCode)
        => $"Verification: test command exit code is {exitCode}. Continue, or stop with a short summary once the code is cleaned up and the tests pass.";

    public string DescribeCheck(SuccessCriterion criterion) => null;

    public string FiltersSelectedNothing(IReadOnlyList<CriterionFilter> criteria) => string.Empty;

    public string OwnerAnswered(string answer)
        => $"Owner answered: {answer}\nContinue cleaning up the code without changing what it does.";

    public string EditInstruction(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return "Restructure the production code as the goal asks, without changing what it does. "
            + "Do not add, edit or delete any test file or build configuration file. "
            + "At least one production file must change.\n"
            + "Every existing test must still pass: " + contract.Environment.TestCommand + "\n"
            + "When you are done, run the test command and confirm it passes.";
    }

    public string Gate1Role(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var sb = new StringBuilder("You are Gate-1, a fast inline reviewer of an IDE coding agent's run. The agent is cleaning up code: ")
            .Append("it restructures the production code as the goal below asks, without changing what it does, and the tests stay as they are. ")
            .Append("Restructuring that serves the goal is requested work, including moving code into new source files; do not flag it as unrequested. ")
            .Append("Given the recent conversation, decide whether the run is on track for this goal and the last action is well-formed. ")
            .Append("Reply ONLY by calling gate_verdict: 'proceed' if fine, 'flag' with a one-sentence reason if the agent changes what the code does, ")
            .Append("works on something the goal does not ask for, adds, edits or deletes tests or build configuration, or its last action is malformed.");
        sb.Append("\n\nGoal: ").Append(contract.Goal).Append('\n');
        var visibleCriteria = contract.ProducerVisibleCriteria();
        if (visibleCriteria.Count > 0)
        {
            sb.Append("Criteria:\n");
            foreach (var criterion in visibleCriteria)
            {
                sb.Append("- ").Append(criterion.Id).Append(": ").Append(criterion.Description).Append('\n');
            }
        }

        return sb.ToString().TrimEnd();
    }
}
