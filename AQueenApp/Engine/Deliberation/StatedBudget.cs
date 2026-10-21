using System.Globalization;
using System.Text.RegularExpressions;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Deliberation;

internal enum BudgetDimension
{
    Steps,
    Time,
    Cost,
}

internal sealed record StatedBound(BudgetDimension Dimension, decimal Amount, string Text);

internal sealed record BudgetFloors(int MinSteps, TimeSpan MinTimeout, decimal MinCostUsd);

internal sealed record BudgetFinding(StatedBound Bound, bool Impossible, string Detail);

internal static class StatedBudget
{
    private const string Number = @"(?<n>\d+(?:\.\d+)?)";
    private const string TimeUnit = @"(?<u>seconds?|secs?|minutes?|mins?|hours?|hrs?|h)\b";
    private const string StepUnit = @"(?<u>steps?|actions?|iterations?|turns?)\b";
    private const string TaskVerb = @"\b(?:finish|finished|complete|completed|done|deliver|delivered|wrap(?:ped)? up|fix(?:ed)? (?:it|this)|do (?:it|this))";
    private const string Cap = @"(?:at most|no more than|less than|fewer than|under|below)";

    private static readonly (BudgetDimension Dimension, Regex Pattern)[] Patterns =
    [
        (BudgetDimension.Time, Compile(TaskVerb + @" (?:it |this )?(?:in|within|under|in under|in less than) " + Number + @" ?" + TimeUnit)),
        (BudgetDimension.Time, Compile(@"\b(?:deadline|time limit|time budget|time box|timebox)(?: of| is|:)? " + Number + @" ?" + TimeUnit)),
        (BudgetDimension.Time, Compile(@"\b(?:take|spend) " + Cap + " " + Number + @" ?" + TimeUnit)),
        (BudgetDimension.Cost, Compile(@"\b(?:budget|cost cap|spend cap|spending cap|cost limit|spend limit)(?: of| is|:)? \$ ?" + Number)),
        (BudgetDimension.Cost, Compile(@"\b(?:budget|cost cap|spend cap|spending cap|cost limit|spend limit)(?: of| is|:)? " + Number + @" ?(?:usd|dollars?)\b")),
        (BudgetDimension.Cost, Compile(@"\b(?:spend|cost|costs|costing) " + Cap + @" \$ ?" + Number)),
        (BudgetDimension.Cost, Compile(@"\b(?:for|in) (?:under|less than) \$ ?" + Number)),
        (BudgetDimension.Steps, Compile(@"\b(?:in|within|using|use|take) " + Cap + " " + Number + " " + StepUnit)),
        (BudgetDimension.Steps, Compile(TaskVerb + @" (?:it |this )?(?:in|within) " + Number + " " + StepUnit)),
        (BudgetDimension.Steps, Compile(@"\b(?:step limit|step budget|max steps|maximum steps)(?: of| is|:)? " + Number)),
        (BudgetDimension.Steps, Compile(@"\b(?:at most|no more than|max of|maximum of) " + Number + @" steps?\b")),
    ];

    public static IReadOnlyList<StatedBound> Parse(string intent)
    {
        ArgumentNullException.ThrowIfNull(intent);
        var text = PhraseLexicon.Normalize(intent, formAsSpace: true);
        var last = new Dictionary<BudgetDimension, (int Index, StatedBound Bound)>();
        foreach (var (dimension, pattern) in Patterns)
        {
            foreach (Match match in pattern.Matches(text))
            {
                if (!decimal.TryParse(match.Groups["n"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
                {
                    continue;
                }
                var bound = dimension switch
                {
                    BudgetDimension.Time => new StatedBound(dimension, ToSeconds(amount, match.Groups["u"].Value), $"{match.Groups["n"].Value} {match.Groups["u"].Value}"),
                    BudgetDimension.Cost => new StatedBound(dimension, amount, "$" + match.Groups["n"].Value),
                    _ => new StatedBound(dimension, amount, $"{match.Groups["n"].Value} steps"),
                };
                if (!last.TryGetValue(dimension, out var seen) || match.Index > seen.Index)
                {
                    last[dimension] = (match.Index, bound);
                }
            }
        }
        return [.. last.Values.OrderBy(v => v.Index).Select(v => v.Bound)];
    }

    public static IReadOnlyList<BudgetFinding> Evaluate(IReadOnlyList<StatedBound> bounds, ExecutionContract contract, BudgetFloors floors)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(floors);
        var k = Math.Max(1, contract.RepetitionsK);
        var findings = new List<BudgetFinding>();
        foreach (var bound in bounds)
        {
            var perRepetition = bound.Amount / k;
            var (floor, allowed, allowedText) = bound.Dimension switch
            {
                BudgetDimension.Steps => ((decimal)floors.MinSteps, (decimal?)contract.MaxSteps, $"{contract.MaxSteps} steps"),
                BudgetDimension.Time => ((decimal)floors.MinTimeout.TotalSeconds, (decimal?)(decimal)contract.Timeout.Value.TotalSeconds, Describe(contract.Timeout.Value)),
                _ => (floors.MinCostUsd, ContractCostUsd(contract), "$" + contract.CostBudget.Amount),
            };
            if (perRepetition < floor)
            {
                findings.Add(new BudgetFinding(bound, Impossible: true,
                    $"the stated bound of {bound.Text} leaves {Format(perRepetition, bound.Dimension)} per repetition across k={k}, below the feasible floor of {Format(floor, bound.Dimension)}"));
            }
            else if (allowed is { } contractValue && perRepetition < contractValue)
            {
                findings.Add(new BudgetFinding(bound, Impossible: false,
                    $"The intent caps the {Name(bound.Dimension)} at {bound.Text}, but the contract allows {allowedText} per repetition across k={k} repetitions. Which bound should apply?"));
            }
        }
        return findings;
    }

    private static decimal? ContractCostUsd(ExecutionContract contract)
        => string.Equals(contract.CostBudget.Currency, "USD", StringComparison.OrdinalIgnoreCase)
            && decimal.TryParse(contract.CostBudget.Amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var usd)
            ? usd
            : null;

    private static decimal ToSeconds(decimal amount, string unit) => unit switch
    {
        _ when unit.StartsWith('h') => amount * 3600m,
        _ when unit.StartsWith('m') => amount * 60m,
        _ => amount,
    };

    private static string Name(BudgetDimension dimension) => dimension switch
    {
        BudgetDimension.Steps => "step count",
        BudgetDimension.Time => "time",
        _ => "cost",
    };

    private static string Format(decimal value, BudgetDimension dimension) => dimension switch
    {
        BudgetDimension.Steps => value.ToString("0.##", CultureInfo.InvariantCulture) + " steps",
        BudgetDimension.Time => Describe(TimeSpan.FromSeconds((double)value)),
        _ => "$" + value.ToString("0.00##", CultureInfo.InvariantCulture),
    };

    private static string Describe(TimeSpan span)
        => span.TotalMinutes >= 1
            ? span.TotalMinutes.ToString("0.##", CultureInfo.InvariantCulture) + " minutes"
            : span.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture) + " seconds";

    private static Regex Compile(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
}
