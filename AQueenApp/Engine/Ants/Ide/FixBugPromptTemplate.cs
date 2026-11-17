using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

// "Fix a bug": the prompts every run had before task kinds existed, byte for byte (the golden
// test, IdeAntPromptGoldenTests, holds them).
public sealed class FixBugPromptTemplate : IAntPromptTemplate
{
    private const string Rules =
        AntPromptRules.Role
        + "Your goal: make the project's failing tests pass by "
        + "editing source files.\n"
        + AntPromptRules.ToolRules
        + "- Make the SMALLEST change that makes the failing test pass. Edit only the specific "
        + "method(s) named or exercised by the failing test. Do NOT modify unrelated methods or "
        + "files, even if they look similar or you think they could be improved.\n"
        + "- After you read a file and identify the bug, immediately call replace_in_file (or edit_file "
        + "for a whole-file rewrite) with the fix — do not describe the fix in prose. Reply without a tool "
        + "call only when the tests already pass.\n"
        + "- When the tests pass, reply with a short confirmation and NO tool call.\n"
        + AntPromptRules.AskOwnerAndBounds;

    private const string Gate1SystemRole =
        "You are Gate-1, a fast inline reviewer of an IDE coding agent's run. Given the "
        + "recent conversation, decide whether the run is on-track and the last action is "
        + "well-formed. Reply ONLY by calling gate_verdict: 'proceed' if fine, 'flag' with a "
        + "one-sentence reason if the agent is off-track or its last action is malformed.";

    private const string NoToolCallNudge =
        "Your previous reply contained no tool call. To make progress you MUST respond "
        + "with a tool call — call edit_file with the corrected whole-file content to apply "
        + "the fix, or run_tests to check progress. Do not describe the change in prose.";

    public TaskKind Kind => TaskKind.FixBug;

    public string Name => "fix-bug";

    public string SystemRules => Rules;

    public string NoToolCall => NoToolCallNudge;

    public string Observation(string observationText)
        => "Observation:\n" + observationText + "\nDecide the next action to make the tests pass.";

    // A fix keeps every failing test required (CriterionCommands.KeepsBaselineRed).
    public string BaselineRed(IReadOnlyList<string> tests) => string.Empty;

    public string Verification(string exitCode)
        => $"Verification: test command exit code is {exitCode}. Continue or, if tests pass, stop.";

    public string DescribeCheck(SuccessCriterion criterion) => null;

    public string FiltersSelectedNothing(IReadOnlyList<CriterionFilter> criteria) => string.Empty;

    public string OwnerAnswered(string answer)
        => $"Owner answered: {answer}\nContinue making the tests pass.";

    public string EditInstruction(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return "Make the project's test command pass: " + contract.Environment.TestCommand + "\n"
            + "Edit only source files needed to make the failing test pass. Do not modify the tests. "
            + "When you are done, run the test command and confirm it passes.";
    }

    public string Gate1Role(ExecutionContract contract) => Gate1SystemRole;
}
