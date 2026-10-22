using System.Text.RegularExpressions;
using AQueen.Types.Contracts;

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
    private static readonly Regex Clause = new(@"^(?:(?<prop>[A-Za-z]+)(?<op>~|=))?(?<value>[^~=]+)$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    private static readonly HashSet<string> NameProperties = new(StringComparer.OrdinalIgnoreCase) { "FullyQualifiedName", "Name", "DisplayName" };

    public static bool WithinRunTestsBound(ExitCodeCheck check, IEnumerable<string> runTestsCommands)
    {
        ArgumentNullException.ThrowIfNull(runTestsCommands);
        if (check is null || string.IsNullOrWhiteSpace(check.Command) || check.Expected != 0)
        {
            return false;
        }

        if (EnvironmentExpansion.IsMatch(check.Command))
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

    public static (FilterVerdict Verdict, string Expression) Filter(ExitCodeCheck check, IReadOnlyCollection<string> knownTests)
    {
        if (check is null || string.IsNullOrWhiteSpace(check.Command) || !FilterFlag.IsMatch(check.Command))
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

    private static bool IsNonRunningSwitch(string token)
        => NonRunningSwitches.Contains(token)
            || Array.Exists(OverridingSwitchPrefixes, prefix => token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool Satisfies(string test, bool exact, string value)
        => exact
            ? string.Equals(test, value, StringComparison.OrdinalIgnoreCase) || test.EndsWith("." + value, StringComparison.OrdinalIgnoreCase)
            : test.Contains(value, StringComparison.OrdinalIgnoreCase);
}
