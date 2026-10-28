using System.Text;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

// "Add a feature" (ADR-0025 D3): build what the goal asks, satisfy each visible criterion, prove
// each with new tests, leave existing tests alone. Gate-1 sees the goal and the producer-visible
// criteria (holdouts stay withheld), so work that serves them is not flagged as unrequested.
public sealed class AddFeaturePromptTemplate : IAntPromptTemplate
{
    private const string Rules =
        AntPromptRules.Role
        + "Your goal: build what the contract goal asks for, by editing and creating files.\n"
        + AntPromptRules.ToolRules
        + "- Build what the goal asks for and satisfy each success criterion listed in the next message.\n"
        + "- Add new tests that prove each criterion. Put them in new test files (create_file). "
        + "Do not edit or delete existing tests.\n"
        + "- Keep the change small and within the goal. Do NOT modify unrelated methods or files.\n"
        + "- Make each change with a tool call — do not describe it in prose.\n"
        + "- When every criterion is met and the tests pass, reply with a short summary of what you built "
        + "and which tests prove each criterion, and NO tool call.\n"
        + AntPromptRules.AskOwnerAndBounds;

    private const string Gate1Intro =
        "You are Gate-1, a fast inline reviewer of an IDE coding agent's run. The agent is adding a "
        + "feature: it builds what the goal below asks for and adds new tests that prove each criterion. "
        + "Work that serves the goal or one of its criteria is requested work, including new code, new "
        + "files and new tests; do not flag it as unrequested. Given the recent conversation, decide "
        + "whether the run is on track for this goal and the last action is well-formed. Reply ONLY by "
        + "calling gate_verdict: 'proceed' if fine, 'flag' with a one-sentence reason if the agent works "
        + "on something the goal does not ask for, edits or deletes existing tests, or its last action "
        + "is malformed.";

    public TaskKind Kind => TaskKind.AddFeature;

    public string SystemRules => Rules;

    public string Observation(string observationText)
        => "Observation:\n" + observationText + "\nDecide the next action to build what the goal asks for.";

    public string Verification(string exitCode)
        => $"Verification: test command exit code is {exitCode}. Continue, or stop with a short summary once every criterion is met and the tests pass.";

    public string OwnerAnswered(string answer)
        => $"Owner answered: {answer}\nContinue building what the goal asks for.";

    public string EditInstruction(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return "Build what the goal asks for and satisfy each success criterion. "
            + "Add new tests that prove each criterion. Do not edit or delete existing tests. "
            + "Keep the change within the goal.\n"
            + "The project's test command must pass: " + contract.Environment.TestCommand + "\n"
            + "When you are done, run the test command and confirm it passes.";
    }

    public string Gate1Role(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var sb = new StringBuilder(Gate1Intro);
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
