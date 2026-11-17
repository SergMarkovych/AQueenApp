using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Deliberation;

// AB#912 (ADR-0025 D0, D6): the compile's questions on an "Add a feature" run (CompileContext.TaskKind,
// set only while FeatureTasks:Enabled is on). Each is a product question with the recommended answer
// first. How a criterion is checked is AQueen's job and is never asked. Every other compile asks the
// ADR-0022 wording, unchanged.
internal static class OwnerQuestions
{
    private const string TryAndExpect = "Something you could try and the result you'd expect";

    private const string JudgeAtReview = "Leave it for you to judge when you review the change";

    private const string WhatIsMissing = "What doesn't work yet?";

    private const string DescribeMissing = "Describe one thing that doesn't work yet and what it should do instead";

    private const string DescribeNew = "Nothing is broken: describe the new behaviour you want";

    public static string WhatWouldYouSee() => Ask(
        "What would you see working once this is done?",
        TryAndExpect + ", for example 'SAVE10 takes 10% off the total'",
        "A smaller first step you could check the same way");

    public static string HowWouldYouKnow(SuccessCriterion criterion) => Ask(
        $"How would you know {Quoted(criterion, "this part of the goal")} is done?",
        TryAndExpect,
        JudgeAtReview);

    public static string HowWouldYouKnow(IEnumerable<SuccessCriterion> criteria) => Ask(
        $"How would you know these are done: {string.Join(", ", criteria.Select(c => Quoted(c, "another part of the goal")).Distinct(StringComparer.Ordinal))}?",
        TryAndExpect,
        JudgeAtReview);

    // The owner's goal named the check itself, so the criterion's description almost always
    // repeats the command; it is never quoted.
    public static string UnusableCheck(SuccessCriterion criterion) => Ask(
        "Your goal names a way to check the result that AQueen can't use here. How should the result show?",
        "Describe what you expect to happen, and AQueen will add new tests that show it",
        "Leave it out and judge the result yourself when you review the change");

    public static string UnclearToday(SuccessCriterion criterion) => Ask(
        $"AQueen can't tell what part of the project {Quoted(criterion, "this check")} is about today. What should it show?",
        "That the new behaviour works, shown by new tests",
        "That something that works today keeps working");

    public static string NoVisibleChange() => Ask(
        "This reads as tidying up the code without changing what it does. Is that right?",
        "Yes: nothing you can see changes, and everything that works today keeps working",
        "No: something should work differently afterwards; say what");

    public static string NewTests() => Ask(
        "Your goal asks for new tests. What should they show?",
        "The behaviour you described working, for example 'SAVE10 takes 10% off the total'",
        "Only that what works today keeps working");

    public static string NewDeliverable(string name) => Ask(
        $"Your goal asks for a new {name}. How would you know it works?",
        $"Describe one way you'd use the {name} and what you'd expect to see",
        $"Only that the {name} is there; you'll check the rest when you review the change");

    public static string NothingFailsToday() => Ask(
        "Everything AQueen can check already works today, so nothing would show this task made a difference. " + WhatIsMissing,
        DescribeMissing,
        DescribeNew);

    public static string ProjectNotTried() => Ask(
        "AQueen couldn't run the project's tests before starting, so it can't tell what this task should change. " + WhatIsMissing,
        DescribeMissing,
        DescribeNew);

    public static string Limit(StatedBound bound) => Ask(
        $"You mentioned {bound.Text}. Is that a limit for this task?",
        $"Yes: stop the task if its {LimitName(bound.Dimension)} goes past {bound.Text}",
        "No: it means something else, so use the usual limits");

    public static string OutsideFolder(string reference) => Ask(
        $"Your goal mentions '{reference}', which is outside this project's folder. Which project should this task change?",
        "Only this project",
        "The other one: start the task from that project instead");

    public static string OtherProject(string reference, string project) => Ask(
        $"Your goal mentions '{reference}', which belongs to your project '{project}'. Which project should this task change?",
        "Only this project",
        $"'{project}': start the task from that project instead");

    public static string TwoReadings() => Ask(
        "AQueen read this goal two different ways, so it isn't clear what done looks like. What would you see working once this is done?",
        TryAndExpect,
        "A smaller goal, one change at a time");

    // A criterion's description is written by the model and often names how it is checked
    // ("dotnet build exits 0"). It is quoted only when it reads as plain words; otherwise the
    // question uses the fallback, so no question names a command, a runner flag, a filter or an
    // exit code.
    private static readonly string[] TechnicalMarks =
        ["--", "exit", "filter", "fullyqualifiedname", "dotnet", "npm", "pnpm", "yarn", "pytest", "cargo", "mvn", "gradle", "go test", "`"];

    private static string Quoted(SuccessCriterion criterion, string fallback)
        => criterion.Description is { } description && !string.IsNullOrWhiteSpace(description) && !IsTechnical(description, criterion.Check)
            ? $"'{description.Trim()}'"
            : fallback;

    private static bool IsTechnical(string description, CheckSpec check)
    {
        if (TechnicalMarks.Any(mark => description.Contains(mark, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var command = check switch
        {
            ExitCodeCheck exitCode => exitCode.Command,
            ReferenceTestsCheck reference => reference.Command,
            _ => null,
        };
        return command is not null
            && command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(word => word.Trim('"', '\''))
                .Where(word => word.Length >= 3 && !PlainCommandWords.Contains(word))
                .Any(word => description.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    // Words of a command that also read as plain words in a description ("the parser builds").
    private static readonly HashSet<string> PlainCommandWords = new(["test", "tests", "run", "build"], StringComparer.OrdinalIgnoreCase);

    private static string Ask(string question, string recommended, string alternative)
        => $"{question} (a) {recommended} (recommended). (b) {alternative}.";

    private static string LimitName(BudgetDimension dimension) => dimension switch
    {
        BudgetDimension.Steps => "number of steps",
        BudgetDimension.Time => "time",
        _ => "spend",
    };
}
