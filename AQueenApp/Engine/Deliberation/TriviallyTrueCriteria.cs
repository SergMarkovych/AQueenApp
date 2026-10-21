using System.Text.RegularExpressions;
using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Deliberation;

internal static class TriviallyTrueCriteria
{
    private static readonly Regex ExitWithCode = new(@"^exit (?:/b )?(?<code>\d+)$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    private static readonly Regex SequenceSeparator = new(@"(?<!&)&(?!&)|;|\r?\n", RegexOptions.CultureInvariant);
    private static readonly Regex Filter = new(@"--filter\s+(?:""(?<expr>[^""]*)""|'(?<expr>[^']*)'|(?<expr>\S+))", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    private static readonly Regex Clause = new(@"^(?:(?<prop>[A-Za-z]+)(?<op>~|=))?(?<value>[^~=]+)$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);
    private static readonly HashSet<string> NameProperties = new(StringComparer.OrdinalIgnoreCase) { "FullyQualifiedName", "Name", "DisplayName" };

    public static string AlwaysPasses(ExitCodeCheck check, IReadOnlyCollection<string> alwaysPassCommands)
    {
        if (string.IsNullOrWhiteSpace(check?.Command))
        {
            return null;
        }
        var command = TestBaseline.NormalizeCommand(check.Command).ToLowerInvariant();
        var exit = ExitWithCode.Match(command);
        if (exit.Success && int.TryParse(exit.Groups["code"].Value, out var code) && code == check.Expected)
        {
            return command;
        }
        if (check.Expected != 0)
        {
            return null;
        }
        var fallbacks = command.Split("||").Skip(1).Select(s => s.Trim());
        var last = SequenceSeparator.Split(command).Select(s => s.Trim()).LastOrDefault(s => s.Length > 0);
        return IsNoOp(command, alwaysPassCommands)
            || fallbacks.Any(s => IsNoOp(s, alwaysPassCommands))
            || (last is not null && !string.Equals(last, command, StringComparison.Ordinal) && IsNoOp(last, alwaysPassCommands))
            ? command
            : null;
    }

    public static string FilterMatchingNothing(ExitCodeCheck check, IReadOnlyCollection<string> knownTests)
    {
        if (knownTests is null || knownTests.Count == 0 || string.IsNullOrWhiteSpace(check?.Command))
        {
            return null;
        }
        var filter = Filter.Match(check.Command);
        if (!filter.Success)
        {
            return null;
        }
        var expression = filter.Groups["expr"].Value;
        if (expression.Length == 0 || expression.IndexOfAny(['(', ')', '!']) >= 0)
        {
            return null;
        }
        foreach (var part in expression.Split('|', '&'))
        {
            var clause = Clause.Match(part.Trim());
            if (!clause.Success)
            {
                return null;
            }
            var property = clause.Groups["prop"].Value;
            if (property.Length > 0 && !NameProperties.Contains(property))
            {
                return null;
            }
            var value = clause.Groups["value"].Value.Trim();
            var exact = clause.Groups["op"].Value == "=";
            if (knownTests.Any(t => exact
                ? string.Equals(t, value, StringComparison.OrdinalIgnoreCase) || t.EndsWith("." + value, StringComparison.OrdinalIgnoreCase)
                : t.Contains(value, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
        }
        return expression;
    }

    private static bool IsNoOp(string segment, IReadOnlyCollection<string> alwaysPassCommands)
        => alwaysPassCommands.Any(c => string.Equals(segment, c, StringComparison.Ordinal) || segment.StartsWith(c + " ", StringComparison.Ordinal));
}
