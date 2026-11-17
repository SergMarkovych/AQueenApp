using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025 D3: the text the IDE Ant and Gate-1 see for one task kind. IdeAnt resolves it once per
// run (IAntPromptTemplateResolver) and renders every prompt and nudge below through it.
public interface IAntPromptTemplate
{
    TaskKind Kind { get; }

    // Which template this is, as sealed in the run's journal.
    string Name { get; }

    // The general rules: the first system-prompt part of every step.
    string SystemRules { get; }

    // The first user message, around the run-start observation.
    string Observation(string observationText);

    // AB#914: appended to the first user message when the run keeps tests that failed at run
    // start out of the must-pass set (never on a "Fix a bug" run).
    string BaselineRed(IReadOnlyList<string> tests);

    // After each action, with the test command's exit code as the model sees it.
    string Verification(string exitCode);

    // AB#909: the line under a visible criterion in the contract context about its check; null for none.
    string DescribeCheck(SuccessCriterion criterion);

    // AB#909: appended to the next verification or no-tool-call nudge for the visible criteria whose
    // test filter selected no test; empty for none.
    string FiltersSelectedNothing(IReadOnlyList<CriterionFilter> criteria);

    // After a reply with no tool call while the criteria still fail.
    string NoToolCall { get; }

    // After the owner answers an ask_owner question.
    string OwnerAnswered(string answer);

    // The escalation delegate's instruction, after the goal.
    string EditInstruction(ExecutionContract contract);

    // Gate-1's whole system prompt.
    string Gate1Role(ExecutionContract contract);
}
