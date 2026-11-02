using System.Text.Json;
using System.Text.RegularExpressions;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 (AB#875): what the agent declared with map_tests: which new tests (by full name,
// Namespace.Class.Method) prove which criterion. The last declaration of a run counts.
public sealed record TestMapping(IReadOnlyList<CriterionTests> Criteria)
{
    // A test's full name as VSTest's FullyQualifiedName filter takes it: dotted identifiers, '+'
    // for a nested class. Anything else (spaces, quotes, filter operators) is not a test name.
    private static readonly Regex FullName = new(
        @"^[A-Za-z_][A-Za-z0-9_]*(?:[.+][A-Za-z_][A-Za-z0-9_]*)+$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public const int MaxTests = 20;

    public static bool IsFullName(string testId) => !string.IsNullOrEmpty(testId) && testId.Length <= 512 && FullName.IsMatch(testId);

    // The map_tests input { criteria: [ { criterionId, tests: [ ... ] } ] }; null with a failure
    // when it does not have that shape. Names are kept as written (trimmed); whether each is a
    // known criterion and a new test is the proof's to decide.
    public static TestMapping Parse(JsonElement input, out string failure)
    {
        if (input.ValueKind != JsonValueKind.Object
            || !input.TryGetProperty("criteria", out var criteria)
            || criteria.ValueKind != JsonValueKind.Array)
        {
            failure = "map_tests needs { \"criteria\": [ { \"criterionId\": \"...\", \"tests\": [\"Namespace.Class.Method\"] } ] }.";
            return null;
        }

        var entries = new List<CriterionTests>();
        foreach (var entry in criteria.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("criterionId", out var id)
                || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(id.GetString())
                || !entry.TryGetProperty("tests", out var tests)
                || tests.ValueKind != JsonValueKind.Array
                || tests.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.String))
            {
                failure = "each map_tests entry needs a criterionId (text) and tests (a list of test full names).";
                return null;
            }

            entries.Add(new CriterionTests(
                id.GetString().Trim(),
                [.. tests.EnumerateArray().Select(t => t.GetString().Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal)]));
        }

        failure = null;
        return new TestMapping(entries);
    }

    // The tests mapped to criterionId, across every entry naming it.
    public IReadOnlyList<string> TestsOf(string criterionId)
        => [.. Criteria.Where(c => string.Equals(c.CriterionId, criterionId, StringComparison.Ordinal)).SelectMany(c => c.Tests).Distinct(StringComparer.Ordinal)];
}

public sealed record CriterionTests(string CriterionId, IReadOnlyList<string> Tests);
