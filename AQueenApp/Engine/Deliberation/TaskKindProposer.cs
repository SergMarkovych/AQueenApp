using System.Globalization;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0025 D2 (AB#913): the kind table, first match wins: an empty folder is "not yet" (New app); a
// goal in the compiler's refactor terms, or one that says clean up, is "Clean up code"; a goal about
// the tests that fail today is "Fix a bug"; anything else is "Add a feature". The refactor terms are
// the compiler's own (ContractCompiler.DeliverableRules), so the two never disagree on a refactor.
public sealed class TaskKindProposer(IOptions<ContractCompilerOptions> options) : ITaskKindProposer
{
    internal const string EmptyFolderReason = "This folder is empty. Starting a new app here isn't available yet.";

    internal const string CleanUpReason = "Clean up code: the goal asks to change how the code is written, not what it does.";

    internal const string FeatureReason = "Add a feature: your tests pass today and the goal asks for something new.";

    internal const string FeatureBaselineUnavailableReason = "Add a feature: the goal asks for something new.";

    private static readonly PhraseLexicon CleanUpTerms = PhraseLexicon.Of(["clean up", "clean-up", "cleanup"]);

    private static readonly PhraseLexicon BugWords = PhraseLexicon.Of(["fix", "failing", "fails", "broken", "bug", "red"]);

    private readonly PhraseLexicon _refactorTerms = RefactorTerms(options);

    public TaskKindProposal Propose(string intent, TaskKindFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        intent ??= string.Empty;
        if (facts.FolderEmpty)
        {
            return new TaskKindProposal(null, EmptyFolderReason, NotYet: true);
        }
        if (_refactorTerms.FindFirst(intent) is not null || CleanUpTerms.FindFirst(intent) is not null)
        {
            return new TaskKindProposal(TaskKind.Refactor, CleanUpReason, NotYet: false);
        }

        var red = (facts.BaselineRedTests ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).ToList();
        var count = red.Count.ToString(CultureInfo.InvariantCulture);
        if (red.Count > 0 && (BugWords.FindFirst(intent) is not null || PhraseLexicon.Of(red.SelectMany(NameSegments)).FindFirst(intent) is not null))
        {
            return new TaskKindProposal(TaskKind.FixBug, $"Fix a bug: {count} test(s) fail today and the goal is about them.", NotYet: false);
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
