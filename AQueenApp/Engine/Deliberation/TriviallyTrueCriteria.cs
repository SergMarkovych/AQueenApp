using System.Text.RegularExpressions;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Deliberation;

internal enum FilterVerdict
{
    NoFilter,
    Matches,
    MatchesNothing,
    Undecidable,
}

internal static class TriviallyTrueCriteria
{
    private static readonly Regex FilterFlag = new(@"(?<![\w-])--filter(?![\w-])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex FilterArgument = new(
        @"(?<![\w-])--filter(?:[=:]|\s+)(?:""(?<quoted>[^""]*)""|'(?<quoted>[^']*)'|(?<bare>[^\s""']+))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture);
    private static readonly Regex ShellMetacharacter = new(@"[|;&`<>\r\n]|\$\(", RegexOptions.CultureInvariant);
    private static readonly Regex EnvironmentExpansion = new(@"%[^%]+%|\$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> NonRunningSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "-?", "/?", "/h", "/help", "-help", "--list-tests", "-t", "-p", "/p", "--property", "-property", "/property",
    };
    private static readonly string[] OverridingSwitchPrefixes =
    [
        "-p:", "/p:", "--property:", "-property:", "/property:", "-t:", "/t:", "--target:", "-target:", "/target:",
    ];
    // AB#843: options that would move, replace or feed the host's TRX logger on a criterion
    // run: loggers, results directory, run settings, test adapters, any VSTest* property.
    private static readonly Regex HostOwnedOption = new(
        @"(?<![\w-])(?:--logger|-l|--results-directory|--settings|-s|--test-adapter-path|-a)(?![\w-])"
            + @"|(?<![\w-])(?:/|-{1,2})(?:p|property):VSTest\w*\s*=",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Clause = new(@"^(?:(?<prop>[A-Za-z]+)(?<op>~|=))?(?<value>[^~=]+)$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    private static readonly HashSet<string> NameProperties = new(StringComparer.OrdinalIgnoreCase) { "FullyQualifiedName", "Name", "DisplayName" };

    // The commands the contract's run_tests action may run: the allowlist a criterion command is checked against.
    public static List<string> RunTestsCommands(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return contract.AllowedActions
            .Where(a => a.Kind == ActionKind.RunTests)
            .SelectMany(a => a.Bounded.OfType<CommandBound>().Select(b => b.Command))
            .ToList();
    }

    public static bool SetsHostOwnedOption(string command)
        => !string.IsNullOrWhiteSpace(command) && HostOwnedOption.IsMatch(command);

    public static bool HasFilter(ExitCodeCheck check)
        => check is not null && !string.IsNullOrWhiteSpace(check.Command) && FilterFlag.IsMatch(check.Command);

    // AB#868: the command with each --filter argument removed.
    public static string WithoutFilter(string command)
        => string.IsNullOrWhiteSpace(command) ? command : FilterArgument.Replace(command, " ");

    public static bool WithinRunTestsBound(ExitCodeCheck check, IEnumerable<string> runTestsCommands)
    {
        ArgumentNullException.ThrowIfNull(runTestsCommands);
        if (check is null || string.IsNullOrWhiteSpace(check.Command) || check.Expected != 0)
        {
            return false;
        }

        if (EnvironmentExpansion.IsMatch(check.Command) || SetsHostOwnedOption(check.Command))
        {
            return false;
        }

        // Only a double-quoted filter is lifted out before the metacharacter scan: cmd.exe
        // treats single quotes as literal characters, so a single-quoted filter stays live shell.
        var unquoted = check.Command;
        var filter = FilterArgument.Match(check.Command);
        if (filter.Success && filter.Groups["quoted"].Success && check.Command[filter.Index + filter.Length - 1] == '"')
        {
            unquoted = check.Command.Remove(filter.Index, filter.Length);
        }
        if (ShellMetacharacter.IsMatch(unquoted) || unquoted.Contains('"', StringComparison.Ordinal) || unquoted.Contains('\'', StringComparison.Ordinal))
        {
            return false;
        }
        if (unquoted.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Any(IsNonRunningSwitch))
        {
            return false;
        }

        var command = TestBaseline.NormalizeCommand(check.Command).ToLowerInvariant();
        return runTestsCommands
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => TestBaseline.NormalizeCommand(b).ToLowerInvariant())
            .Any(b => string.Equals(command, b, StringComparison.Ordinal) || command.StartsWith(b + " ", StringComparison.Ordinal));
    }

    // AB#909: the expression of the check's one --filter argument; null without exactly one, or for an empty one.
    public static string FilterExpression(ExitCodeCheck check)
    {
        if (!HasFilter(check))
        {
            return null;
        }
        var arguments = FilterArgument.Matches(check.Command);
        if (arguments.Count != 1 || FilterFlag.Count(check.Command) != 1)
        {
            return null;
        }
        var argument = arguments[0];
        var expression = (argument.Groups["quoted"].Success ? argument.Groups["quoted"].Value : argument.Groups["bare"].Value).Trim();
        return expression.Length == 0 ? null : expression;
    }

    public static (FilterVerdict Verdict, string Expression) Filter(ExitCodeCheck check, IReadOnlyCollection<string> knownTests)
    {
        if (!HasFilter(check))
        {
            return (FilterVerdict.NoFilter, null);
        }
        var arguments = FilterArgument.Matches(check.Command);
        if (arguments.Count != 1 || FilterFlag.Count(check.Command) != 1)
        {
            return (FilterVerdict.Undecidable, check.Command);
        }
        var argument = arguments[0];
        var expression = (argument.Groups["quoted"].Success ? argument.Groups["quoted"].Value : argument.Groups["bare"].Value).Trim();
        if (expression.Length == 0 || expression.IndexOfAny(['(', ')', '!', '\\']) >= 0 || knownTests is null || knownTests.Count == 0)
        {
            return (FilterVerdict.Undecidable, expression.Length == 0 ? check.Command : expression);
        }

        var groups = new List<List<(bool Exact, string Value)>>();
        foreach (var group in expression.Split('|'))
        {
            var clauses = new List<(bool Exact, string Value)>();
            foreach (var part in group.Split('&'))
            {
                var clause = Clause.Match(part.Trim());
                var property = clause.Groups["prop"].Value;
                if (!clause.Success || (property.Length > 0 && !NameProperties.Contains(property)))
                {
                    return (FilterVerdict.Undecidable, expression);
                }
                clauses.Add((clause.Groups["op"].Value == "=", clause.Groups["value"].Value.Trim()));
            }
            groups.Add(clauses);
        }

        var anyMatch = knownTests.Any(test => groups.Exists(clauses => clauses.TrueForAll(c => Satisfies(test, c.Exact, c.Value))));
        return (anyMatch ? FilterVerdict.Matches : FilterVerdict.MatchesNothing, expression);
    }

    // AB#904: true when the check has one readable filter whose every clause is on Name (the
    // method name), the only property a listing of bare method names can be read against.
    public static bool FiltersOnNameOnly(ExitCodeCheck check)
    {
        var (verdict, expression) = Filter(check, ["Aqueen.Probe.NameOnlyProbe"]);
        return verdict is FilterVerdict.Matches or FilterVerdict.MatchesNothing
            && expression.Split('|').SelectMany(group => group.Split('&')).All(part =>
                Clause.Match(part.Trim()) is { Success: true } clause
                && string.Equals(clause.Groups["prop"].Value, "Name", StringComparison.OrdinalIgnoreCase));
    }

    // AB#766: the known tests a decidable name filter selects; empty when it is undecidable or
    // selects none.
    public static List<string> MatchingTests(ExitCodeCheck check, IReadOnlyCollection<string> knownTests)
        => knownTests is null
            ? []
            : [.. knownTests.Where(test => !string.IsNullOrWhiteSpace(test) && Filter(check, [test]).Verdict == FilterVerdict.Matches)];

    private static bool IsNonRunningSwitch(string token)
        => NonRunningSwitches.Contains(token)
            || Array.Exists(OverridingSwitchPrefixes, prefix => token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool Satisfies(string test, bool exact, string value)
        => exact
            ? string.Equals(test, value, StringComparison.OrdinalIgnoreCase) || test.EndsWith("." + value, StringComparison.OrdinalIgnoreCase)
            : test.Contains(value, StringComparison.OrdinalIgnoreCase);
}
