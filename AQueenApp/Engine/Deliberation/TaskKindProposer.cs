using System.Globalization;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0025 D2 (AB#913): the kind table, first match wins: an empty folder is "not yet" (New app); a
// folder with no .NET project gets no kind; a goal about the tests that fail today is "Fix a bug"; on
// a green project a goal in the compiler's refactor terms (ContractCompiler.DeliverableRules, read
// from the same configuration) or one that says clean up is "Clean up code"; anything else is "Add
// a feature".
// "Clean up" is the proposer's own addition: the compiler's refactor deliverable does not list it.
public sealed class TaskKindProposer(IOptions<ContractCompilerOptions> options) : ITaskKindProposer
{
    internal const string EmptyFolderReason = "This folder is empty. Starting a new app here isn't available yet.";

    internal const string NoDotNetProjectReason = "This folder has no .NET project, so AQueen can't tell what kind of task this is.";

    internal const string CleanUpReason = "Clean up code: the goal asks to change how the code is written, not what it does.";

    internal const string FeatureReason = "Add a feature: your tests pass today and the goal asks for something new.";

    internal const string FeatureBaselineUnavailableReason = "Add a feature: the goal asks for something new.";

    private static readonly PhraseLexicon CleanUpTerms = PhraseLexicon.Of(["clean up", "clean-up", "cleanup"]);

    private static readonly PhraseLexicon BugWords = PhraseLexicon.Of(["fix", "failing", "fails", "broken", "bug", "bugs"]);

    // A shorter class or method name ("Add" in CalcTests.Add) is too common a word to say the goal is about that test.
    private const int MinNamedSegment = 4;

    private readonly PhraseLexicon _refactorTerms = RefactorTerms(options);

    public TaskKindProposal Propose(string intent, TaskKindFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        intent ??= string.Empty;
        if (facts.FolderEmpty)
        {
            return new TaskKindProposal(null, EmptyFolderReason, NotYet: true);
        }
        if (!facts.HasDotNetProject)
        {
            return new TaskKindProposal(null, NoDotNetProjectReason, NotYet: false);
        }

        var red = (facts.BaselineRedTests ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).ToList();
        var count = red.Count.ToString(CultureInfo.InvariantCulture);
        if (red.Count > 0 && (BugWords.FindFirst(intent) is not null || PhraseLexicon.Of(red.SelectMany(NameSegments).Where(s => s.Length >= MinNamedSegment)).FindFirst(intent) is not null))
        {
            return new TaskKindProposal(TaskKind.FixBug, $"Fix a bug: {count} test(s) fail today and the goal is about them.", NotYet: false);
        }
        // A clean-up needs every test passing (the compiler refuses it otherwise), so with red tests it is never proposed.
        if (red.Count == 0 && (_refactorTerms.FindFirst(intent) is not null || CleanUpTerms.FindFirst(intent) is not null))
        {
            return new TaskKindProposal(TaskKind.Refactor, CleanUpReason, NotYet: false);
        }

        var reason = facts.BaselineUnavailable
            ? FeatureBaselineUnavailableReason
            : red.Count > 0
            ? $"Add a feature: the goal asks for something new; {count} test(s) that already fail are left as they are."
            : FeatureReason;
        return new TaskKindProposal(TaskKind.AddFeature, reason, NotYet: false);
    }

    // A test id's class and method segments ("Ns.CalcTests.Add_Works(1)" -> CalcTests, Add_Works).
    private static IEnumerable<string> NameSegments(string testId)
    {
        var bare = testId.Split('(', 2)[0];
        var segments = bare.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return segments.Length >= 2 ? segments[^2..] : segments;
    }

    private static PhraseLexicon RefactorTerms(IOptions<ContractCompilerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return PhraseLexicon.Of(ContractCompiler.DeliverableRules(options.Value)
            .Where(rule => rule.Kind == DeliverableKind.Refactor)
            .SelectMany(rule => rule.IntentTerms ?? []));
    }
}
