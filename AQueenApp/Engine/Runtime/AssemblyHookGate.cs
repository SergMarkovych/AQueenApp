namespace AQueen.App.Engine.Runtime;

// AB#891: one add-only run's assembly check: its journaled run-start facts and test roots. The
// canary and the old-suite run read the copy they built through it (Read) and are judged
// against run start. Immutable; shared by every grading of the run.
public sealed class AssemblyHookGate
{
    public AssemblyHookGate(IAssemblyHookCheck check, AssemblyHookFacts runStart, string testRoots)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(runStart);
        ArgumentException.ThrowIfNullOrWhiteSpace(testRoots);
        Check = check;
        RunStart = runStart;
        TestRoots = testRoots;
    }

    public IAssemblyHookCheck Check { get; }

    public AssemblyHookFacts RunStart { get; }

    public string TestRoots { get; }

    public AssemblyHookReading Read(string tree, string ignoredDir) => new(this, Check.Read(tree, TestRoots, ignoredDir));
}

// One read of a built copy, judged against run start.
public sealed class AssemblyHookReading
{
    private const string CannotRuleOut = "test setup code outside the test folders cannot be ruled out: ";

    internal AssemblyHookReading(AssemblyHookGate gate, AssemblyHookFacts now)
    {
        Gate = gate;
        Now = now;
    }

    public AssemblyHookGate Gate { get; }

    public AssemblyHookFacts Now { get; }

    // Null when no definition or assembly-level attribute outside the test roots hooks into a test
    // framework unless it was there at run start; otherwise a plain reason naming the first one.
    // Facts that could not be read, now or at run start, fail closed.
    public string Violation()
    {
        if (Gate.RunStart.Failure is { } atStart)
        {
            return CannotRuleOut + "the test assemblies from the start of the task could not be read (" + atStart + ")";
        }
        if (Now.Failure is { } failure)
        {
            return CannotRuleOut + failure;
        }

        var definitions = Gate.RunStart.Definitions.Select(d => d.Identity).ToHashSet(StringComparer.Ordinal);
        var definition = Now.Definitions
            .Where(d => !definitions.Contains(d.Identity))
            .OrderBy(d => d.Document ?? "￿", StringComparer.Ordinal)
            .ThenBy(d => d.FullName, StringComparer.Ordinal)
            .FirstOrDefault();
        if (definition is not null)
        {
            var where = definition.Document is { } document
                ? $"'{document}' defines {definition.FullName}"
                : $"{definition.FullName} in {definition.Assembly} has no source file in the tree, and it";
            return $"{where}, which hooks into the test framework ({definition.Via}) outside the test folders; test setup code belongs in test files under {Folders(Gate.TestRoots)}";
        }

        var attributes = Gate.RunStart.AssemblyAttributes.Select(a => a.Identity).ToHashSet(StringComparer.Ordinal);
        var attribute = Now.AssemblyAttributes
            .Where(a => !attributes.Contains(a.Identity))
            .OrderBy(a => a.Identity, StringComparer.Ordinal)
            .FirstOrDefault();
        return attribute is null
            ? null
            : $"the assembly-level attribute {attribute.Attribute} in {attribute.Assembly} hooks into the test framework ({attribute.Via}) and was not there at the start of the task; test setup code belongs in test files under {Folders(Gate.TestRoots)}";
    }

    // Null when the type is bound exactly as it was at run start (every type and member it, and
    // the code of the tree it calls, resolves to, and the documents of that code); otherwise why
    // it cannot be trusted, naming what changed.
    public string BindingChange(string assembly, string fullName)
    {
        if (Gate.RunStart.Failure is { } atStart)
        {
            return "what it calls cannot be compared with the start of the task (" + atStart + ")";
        }
        if (Now.Failure is { } failure)
        {
            return "what it calls cannot be read (" + failure + ")";
        }

        var before = Find(Gate.RunStart, assembly, fullName);
        var after = Find(Now, assembly, fullName);
        if (before is null || after is null)
        {
            return before is null ? "it was not built at the start of the task" : "its build cannot be read";
        }

        if (before.Targets.Concat(after.Targets).FirstOrDefault(t => t.StartsWith(AssemblyHookReader.UnreadableBinding, StringComparison.Ordinal)) is { } unreadable)
        {
            return "what it calls cannot be compared with the start of the task: " + unreadable[AssemblyHookReader.UnreadableBinding.Length..];
        }

        var was = before.Targets.ToHashSet(StringComparer.Ordinal);
        var now = after.Targets.ToHashSet(StringComparer.Ordinal);
        if (was.SetEquals(now))
        {
            return null;
        }

        var added = Plainest(after.Targets.Where(t => !was.Contains(t)));
        var removed = Plainest(before.Targets.Where(t => !now.Contains(t)));
        return "what it calls is bound differently from the start of the task: "
            + (added is null ? string.Empty : $"now '{added}'")
            + (added is not null && removed is not null ? ", " : string.Empty)
            + (removed is null ? string.Empty : $"at the start '{removed}'");
    }

    // What a type or member resolves to reads plainer than the code and documents behind it.
    private static string Plainest(IEnumerable<string> targets)
        => targets
            .OrderBy(t => t.StartsWith("code ", StringComparison.Ordinal) || t.StartsWith("method ", StringComparison.Ordinal) ? 2 : t.Contains("::", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(t => t, StringComparer.Ordinal)
            .FirstOrDefault();

    private static TypeBinding Find(AssemblyHookFacts facts, string assembly, string fullName)
        => facts.Bindings.FirstOrDefault(b => string.Equals(b.Assembly, assembly, StringComparison.OrdinalIgnoreCase) && string.Equals(b.FullName, fullName, StringComparison.Ordinal));

    private static string Folders(string roots)
        => string.Join(" or ", roots.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(r => r.EndsWith("**", StringComparison.Ordinal) ? r[..^"**".Length] : r));
}
