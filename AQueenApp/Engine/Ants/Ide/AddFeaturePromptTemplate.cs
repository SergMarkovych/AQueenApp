using System.Text;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

// "Add a feature" (ADR-0025 D3): build what the goal asks and satisfy each visible criterion. When
// the contract lets the run add tests, prove each criterion with new test files; when it keeps
// tests frozen, the agent is told not to touch tests at all. Gate-1 sees the goal and the
// producer-visible criteria (holdouts stay withheld), so work that serves them is not flagged.
public sealed class AddFeaturePromptTemplate(bool testsCanBeAdded) : IAntPromptTemplate
{
    private const string NewTestsRules =
        "- Add new tests that prove each criterion. Put them in new test files (create_file). "
        + "Do not edit or delete existing tests.\n";

    // AB#875: the structured mapping the proof checks test by test.
    private const string MapTestsRule =
        "- Before you finish, call map_tests to say which of your new tests prove each criterion, by full name "
        + "(Namespace.Class.Method). Each mapped test must be selected by that criterion's filter. Each must fail an "
        + "assertion on the code as it was before your change and pass after it.\n"
        + "- A criterion no test command checks (prose only) is judged by the reviewer after the run: build it too, "
        + "but do not map tests to it.\n";

    private const string NewTestsFilterNote = " (your new tests for this criterion must be selected by this filter)";

    private const int MaxShown = 200;

    private const int MaxBaselineRedShown = 10;

    private const string FrozenTestsRules =
        "- The tests are fixed for this task. Do not add, edit or delete tests; build the change in the source files.\n";

    private const string NewTestsInstruction =
        "Add new tests that prove each criterion. Do not edit or delete existing tests. ";

    private const string FrozenTestsInstruction =
        "Do not add, edit or delete tests. ";

    private const string NewTestsGate1 =
        "it builds what the goal below asks for and adds new tests that prove each criterion. "
        + "Work that serves the goal or one of its criteria is requested work, including new code, new "
        + "files and new tests; ";

    private const string FrozenTestsGate1 =
        "it builds what the goal below asks for, and the tests stay as they are. "
        + "Work that serves the goal or one of its criteria is requested work, including new code and "
        + "new source files; ";

    public TaskKind Kind => TaskKind.AddFeature;

    public string Name => testsCanBeAdded ? "add-feature" : "add-feature-tests-frozen";

    public string SystemRules
        => AntPromptRules.Role
            + "Your goal: build what the contract goal asks for, by editing and creating files.\n"
            + AntPromptRules.ToolRules
            + "- Build what the goal asks for and satisfy each success criterion listed in the next message.\n"
            + (testsCanBeAdded ? NewTestsRules : FrozenTestsRules)
            + "- Keep the change small and within the goal. Do NOT modify unrelated methods or files.\n"
            + "- Make each change with a tool call — do not describe it in prose.\n"
            + (testsCanBeAdded ? MapTestsRule : string.Empty)
            + "- When every criterion is met and the tests pass, reply with a short summary of what you built"
            + (testsCanBeAdded ? " and which tests prove each criterion" : string.Empty)
            + ", and NO tool call.\n"
            + AntPromptRules.AskOwnerAndBounds;

    public string NoToolCall
        => "Your previous reply contained no tool call. To make progress you MUST respond with a tool call: "
            + "replace_in_file, edit_file or create_file to make the next change, or run_tests to check progress. "
            + "Do not describe the change in prose.";

    public string Observation(string observationText)
        => "Observation:\n" + observationText + "\nDecide the next action to build what the goal asks for.";

    // AB#914: at most MaxBaselineRedShown names, each one prompt line.
    public string BaselineRed(IReadOnlyList<string> tests)
    {
        ArgumentNullException.ThrowIfNull(tests);
        var shown = string.Join(", ", tests.Take(MaxBaselineRedShown).Select(Shown));
        var more = tests.Count > MaxBaselineRedShown ? $" and {tests.Count - MaxBaselineRedShown} more" : string.Empty;
        return "\nThese tests already failed before your change and are not part of this task: " + shown + more
            + ". Leave them as they are; they still run, and the task does not need them to pass.";
    }

    public string Verification(string exitCode)
        => $"Verification: test command exit code is {exitCode}. Continue, or stop with a short summary once every criterion is met and the tests pass.";

    // AB#909: the descriptions need not name the test the filter selects, so the agent sees the command.
    public string DescribeCheck(SuccessCriterion criterion)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        if (criterion.ProseOnly || criterion.Check is not ExitCodeCheck check || string.IsNullOrWhiteSpace(check.Command))
        {
            return null;
        }

        var line = "checked by: " + Shown(check.Command);
        return testsCanBeAdded && !check.RequireBaselineTests && TriviallyTrueCriteria.HasFilter(check)
            ? line + NewTestsFilterNote
            : line;
    }

    public string FiltersSelectedNothing(IReadOnlyList<CriterionFilter> criteria)
    {
        if (!testsCanBeAdded || criteria is not { Count: > 0 })
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var criterion in criteria)
        {
            sb.Append("\ncriterion ").Append(criterion.CriterionId).Append(": its filter ").Append(Shown(criterion.Expression))
                .Append(" selected no test; name your new test class or method so the filter selects it.");
        }

        return sb.ToString();
    }

    // A command or filter as one prompt line: each run of control characters (CR, LF, tab) is one
    // space, and past MaxShown characters it is cut with an ellipsis.
    private static string Shown(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Trim())
        {
            if (!char.IsControl(c))
            {
                sb.Append(c);
            }
            else if (sb.Length > 0 && sb[^1] != ' ')
            {
                sb.Append(' ');
            }
        }

        var line = sb.ToString();
        return line.Length > MaxShown ? line[..MaxShown] + "..." : line;
    }

    public string OwnerAnswered(string answer)
        => $"Owner answered: {answer}\nContinue building what the goal asks for.";

    public string EditInstruction(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return "Build what the goal asks for and satisfy each success criterion. "
            + (testsCanBeAdded ? NewTestsInstruction : FrozenTestsInstruction)
            + "Keep the change within the goal.\n"
            + "The project's test command must pass: " + contract.Environment.TestCommand + "\n"
            + "When you are done, run the test command and confirm it passes.";
    }

    public string Gate1Role(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var sb = new StringBuilder("You are Gate-1, a fast inline reviewer of an IDE coding agent's run. The agent is adding a feature: ");
        sb.Append(testsCanBeAdded ? NewTestsGate1 : FrozenTestsGate1)
            .Append("do not flag it as unrequested. Given the recent conversation, decide whether the run is on track ")
            .Append("for this goal and the last action is well-formed. Reply ONLY by calling gate_verdict: 'proceed' if ")
            .Append("fine, 'flag' with a one-sentence reason if the agent works on something the goal does not ask for, ")
            .Append(testsCanBeAdded ? "edits or deletes existing tests" : "adds, edits or deletes tests")
            .Append(", or its last action is malformed.");
        sb.Append("\n\nGoal: ").Append(contract.Goal).Append('\n');
        var visibleCriteria = contract.ProducerVisibleCriteria();
        if (visibleCriteria.Count > 0)
        {
            sb.Append("Criteria:\n");
            foreach (var criterion in visibleCriteria)
            {
                sb.Append("- ").Append(criterion.Id).Append(": ").Append(criterion.Description);
                if (testsCanBeAdded && criterion.ProseOnly)
                {
                    // AB#876: on a run that adds tests, a prose-only criterion is judged, not tested.
                    sb.Append(" (judged by the reviewer after the run)");
                }
                sb.Append('\n');
            }
        }

        return sb.ToString().TrimEnd();
    }
}
