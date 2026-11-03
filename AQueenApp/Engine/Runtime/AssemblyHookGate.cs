using System.Text.RegularExpressions;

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

    public AssemblyHookReading Read(string tree, string ignoredDir) => new(this, Check.Read(tree, TestRoots, ignoredDir), tree);

    // Builds the copy for testCommand and reads it before any of its tests run; the caller runs
    // the command with --no-build afterwards and passes its output to AssemblyHookReading.Ran.
    public async Task<AssemblyHookReading> BuildAndReadAsync(string testCommand, string tree, string ignoredDir, TimeSpan timeout, CancellationToken ct)
        => new(this, await Check.BuildAndReadAsync(testCommand, tree, TestRoots, ignoredDir, timeout, ct).ConfigureAwait(false), tree);
}

// One read of a built copy, judged against run start.
public sealed class AssemblyHookReading
{
    private const string CannotRuleOut = "test setup code outside the test folders cannot be ruled out: ";

    // The lines `dotnet test` writes naming each test assembly it runs: "Test run for <path>.dll
    // (<framework>)" before its tests in the default mode; in the testing-platform mode a global.json
    // `test.runner` selects (AB#895), "Running tests from <path>.dll (<framework>|<arch>)" and a
    // result line starting with the full path, which an app that exits early writes alone.
    private static readonly Regex TestRunFor = new(
        @"^\s*(?:Test run for |Running tests from )(?<path>.+?\.dll) \(|^\s*(?<path>(?:[A-Za-z]:[\\/]|[\\/]).+?\.dll) \([^()\r\n]*\) \S",
        RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(1));

    private readonly string _tree;

    internal AssemblyHookReading(AssemblyHookGate gate, AssemblyHookFacts now, string tree = null)
    {
        Gate = gate;
        Now = now;
        _tree = tree;
    }

    public AssemblyHookGate Gate { get; }

    public AssemblyHookFacts Now { get; }

    // Null when no definition or assembly-level attribute outside the test roots hooks into a test
    // framework unless it was there at run start; otherwise a plain reason naming the first one.
    // Facts that could not be read, now or at run start, fail closed.
    public string Violation() => Violation([]);

    // AB#894: hookedEdits: the C# files outside the test roots that had test hooks by syntax at run
    // start and were changed or removed (TestEditSnapshot.HookedEdits), which this reading vouches
    // for. Beyond Violation(): such an edit is refused when the file held a framework hook at run
    // start, or when an assembly-level hook attribute that was there at run start is gone (it has
    // no source file to tie it to the edit).
    public string Violation(IReadOnlyCollection<string> hookedEdits)
    {
        ArgumentNullException.ThrowIfNull(hookedEdits);
        if (Gate.RunStart.Failure is { } atStart)
        {
            return CannotRuleOut + "the test assemblies from the start of the task could not be read (" + atStart + ")";
        }
        if (Now.Failure is { } failure)
        {
            return CannotRuleOut + failure;
        }

        var edited = hookedEdits.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var held = Gate.RunStart.Definitions
            .Select(d => (Definition: d, File: d.Documents?.Where(p => p is not null).Order(StringComparer.Ordinal).FirstOrDefault(edited.Contains)))
            .Where(h => h.File is not null)
            .OrderBy(h => h.File, StringComparer.Ordinal)
            .ThenBy(h => h.Definition.FullName, StringComparer.Ordinal)
            .FirstOrDefault();
        if (held.Definition is not null)
        {
            return $"'{held.File}' holds test setup code ({held.Definition.FullName}, which hooks into the test framework ({held.Definition.Via})) and is frozen during a feature task; add new test files under {Folders(Gate.TestRoots)} instead";
        }

        // A run-start hook that cannot be tied to its files may be the edited file's: a removal
        // leaves no new identity behind, so it is refused rather than missed.
        var untied = edited.Count == 0
            ? null
            : Gate.RunStart.Definitions
                .Where(d => d.Documents is not { Count: > 0 } || d.Documents.Any(p => p is null))
                .OrderBy(d => d.FullName, StringComparer.Ordinal)
                .FirstOrDefault();
        if (untied is not null)
        {
            return CannotRuleOut + $"{untied.FullName} in {untied.Assembly} hooks into the test framework ({untied.Via}) and not all of its source files can be placed in the tree, so it cannot be told whether the edit to '{hookedEdits.Order(StringComparer.Ordinal).First()}' changed or removed it";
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
        if (attribute is not null)
        {
            return $"the assembly-level attribute {attribute.Attribute} in {attribute.Assembly} hooks into the test framework ({attribute.Via}) and was not there at the start of the task; test setup code belongs in test files under {Folders(Gate.TestRoots)}";
        }
        if (edited.Count == 0)
        {
            return null;
        }

        var now = Now.AssemblyAttributes.Select(a => a.Identity).ToHashSet(StringComparer.Ordinal);
        var gone = Gate.RunStart.AssemblyAttributes
            .Where(a => !now.Contains(a.Identity))
            .OrderBy(a => a.Identity, StringComparer.Ordinal)
            .FirstOrDefault();
        return gone is null
            ? null
            : $"the assembly-level attribute {gone.Attribute} in {gone.Assembly} hooks into the test framework ({gone.Via}) and is gone since the start of the task, while '{hookedEdits.Order(StringComparer.Ordinal).First()}', which had test setup code then, was changed; files with test setup code outside the test folders are frozen during a feature task";
    }

    // (c) Null when every test assembly the --no-build run of the copy names in its output
    // (TestRunFor) is one this reading read; otherwise why not. An output naming none fails
    // too: what ran cannot be told. Only meaningful when the facts were read (else Violation fails).
    public string Ran(string output)
    {
        if (Now.Failure is not null)
        {
            return null;
        }

        var ran = TestRunFor.Matches(output ?? string.Empty).Select(m => m.Groups["path"].Value.Trim()).ToList();
        if (ran.Count == 0)
        {
            return CannotRuleOut + "the test run's output names no test assembly it ran, so it cannot be told that the assemblies read are the ones tested";
        }

        var read = new HashSet<string>(Now.Assemblies ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var path in ran)
        {
            var relative = _tree is not null && Path.IsPathFullyQualified(path)
                ? Path.GetRelativePath(_tree, Path.GetFullPath(path)).Replace('\\', '/')
                : path.Replace('\\', '/');
            if (!read.Contains(relative))
            {
                return CannotRuleOut + $"the test run ran '{relative}', which is not among the assemblies built from the tree that were read";
            }
        }
        return null;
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
