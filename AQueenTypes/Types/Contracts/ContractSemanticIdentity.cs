using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AQueen.Types.Contracts;

public static class ContractSemanticIdentity
{
    public static string CheckIdentity(CheckSpec check) => check switch
    {
        ExitCodeCheck e => Join("exitCode", Command(e.Command), Int(e.Expected)),
        FileUnchangedCheck f => Join("fileUnchanged", f.Glob?.Trim()),
        ExistingFilesUnchangedCheck x => Join("existingFilesUnchanged", x.Glob?.Trim()),
        ProductionChangedCheck p => Join("productionChanged", p.TestGlob?.Trim()),
        ReferenceTestsCheck r => Join("referenceTests", r.Source?.Trim(), Command(r.Command), Int(r.Expected)),
        DomainCheck d => Join("domainCheck", d.DomainId, d.RuleId, Canonical(d.Params)),
        null => "none",
        _ => Join("unknown", check.GetType().Name),
    };

    public static IReadOnlyList<string> CriterionSet(IEnumerable<SuccessCriterion> criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        return [.. criteria.Select(c => c.ProseOnly && c.Check is null ? "proseOnly" : CheckIdentity(c.Check)).Order(StringComparer.Ordinal)];
    }

    public static bool AcceptanceSetsMatch(IEnumerable<SuccessCriterion> a, IEnumerable<SuccessCriterion> b)
        => CriterionSet(a).SequenceEqual(CriterionSet(b), StringComparer.Ordinal);

    public static IReadOnlyList<string> Differences(ExecutionContract a, ExecutionContract b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var differences = new List<string>();
        Compare("criteria", CriterionSet(a.SuccessCriteria), CriterionSet(b.SuccessCriteria), differences);
        Compare("tool surface", ToolSurface(a), ToolSurface(b), differences);
        Compare("stop conditions", StopConditions(a), StopConditions(b), differences);
        return differences;
    }

    private static void Compare(string facet, IReadOnlyList<string> a, IReadOnlyList<string> b, List<string> differences)
    {
        if (a.SequenceEqual(b, StringComparer.Ordinal))
        {
            return;
        }
        var onlyA = a.Except(b, StringComparer.Ordinal);
        var onlyB = b.Except(a, StringComparer.Ordinal);
        differences.Add($"{facet}: [{string.Join(", ", onlyA)}] vs [{string.Join(", ", onlyB)}]");
    }

    private static List<string> ToolSurface(ExecutionContract contract)
    {
        var allowed = contract.AllowedActions.Select(a => Join(
            "allow",
            a.Kind.ToString(),
            a.ToolClass.ToString(),
            string.Join("|", a.Bounded.Select(Bound).Order(StringComparer.Ordinal))));
        var forbidden = contract.ForbiddenActions.Select(f => Join("forbid", Canonical(f.Pattern)));
        return [.. allowed.Concat(forbidden).Order(StringComparer.Ordinal)];
    }

    private static List<string> StopConditions(ExecutionContract contract)
    {
        var failures = contract.FailureConditions.Select(f => Join("failure", CheckIdentity(f.Trigger)));
        var bounds = new[]
        {
            Join("maxSteps", Int(contract.MaxSteps)),
            Join("timeout", contract.Timeout.Value.ToString("c", CultureInfo.InvariantCulture)),
            Join("tokenBudget", Int(contract.TokenBudget)),
            Join("costBudget", contract.CostBudget.Currency, contract.CostBudget.Amount),
            Join("noProgressLimit", contract.ProgressGuard is null ? "none" : Int(contract.ProgressGuard.NoProgressLimit)),
        };
        return [.. failures.Concat(bounds).Order(StringComparer.Ordinal)];
    }

    private static string Bound(BoundSpec bound) => bound switch
    {
        PathGlobBound p => Join("path", p.Pattern),
        CommandBound c => Join("command", Command(c.Command)),
        null => "none",
        _ => Join("unknown", bound.GetType().Name),
    };

    private static string Command(string command) => command is null ? string.Empty : TestBaseline.NormalizeCommand(command);

    private static string Int(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Join(params string[] parts) => string.Join(":", parts.Select(p => p ?? string.Empty));

    private static string Canonical(JsonElement element)
    {
        var sb = new StringBuilder();
        Write(element, sb);
        return sb.ToString();
    }

    private static void Write(JsonElement element, StringBuilder sb)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var first = true;
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        sb.Append(',');
                    }
                    first = false;
                    sb.Append(JsonSerializer.Serialize(property.Name)).Append(':');
                    Write(property.Value, sb);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (index++ > 0)
                    {
                        sb.Append(',');
                    }
                    Write(item, sb);
                }
                sb.Append(']');
                break;
            case JsonValueKind.Undefined:
                sb.Append("undefined");
                break;
            default:
                sb.Append(element.GetRawText());
                break;
        }
    }
}
