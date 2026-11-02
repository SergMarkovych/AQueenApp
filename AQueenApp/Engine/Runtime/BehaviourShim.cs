using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 (AB#890): the shim of the run's change to its production C# files: the end state
// with the run-start behaviour and only the new API surface. A deterministic syntax rewrite, no
// model call: FeatureProof uses it as the red half when the new tests do not compile on the
// run-start code, and to know which executable lines the run added or changed (the coverage half).
internal interface IBehaviourShim
{
    // Every production C# file the run created, changed or deleted, each once.
    // unchangedTexts: every other run-start production C# file, read only to know what old call
    // sites could bind to.
    ShimmedChange Neutralise(IReadOnlyList<ShimSource> sources, IReadOnlyList<string> unchangedTexts = null);
}

// StartText: the file as the run-start manifest records it, null when the run created it.
// EndText: the file at the end, null when the run deleted it.
internal sealed record ShimSource(string Path, string StartText, string EndText);

// Text: EndText rewritten (see BehaviourShim); null when the file cannot be, with Unsupported
// saying why. ChangedLines: the 1-based lines of EndText holding executable code the run added
// or changed: every executable line of an added member, and the executable lines of a changed
// member that differ from its run-start twin (statements and expression bodies; declarations and
// constants hold none); filled whether or not the shim can be built. Restored: the members whose
// run-start bodies the shim put back, with their lines in Text, so a build error there can be
// named.
internal sealed record ShimmedFile(string Path, string Text, string Unsupported, IReadOnlyList<int> ChangedLines, IReadOnlyList<RestoredMember> Restored);

internal sealed record RestoredMember(string Name, int StartLine, int EndLine, bool Delegated = false);

// Files: one per source with an EndText. Unsupported: the first reason any file cannot be shimmed.
internal sealed record ShimmedChange(IReadOnlyList<ShimmedFile> Files)
{
    public string Unsupported => Files.Select(f => f.Unsupported).FirstOrDefault(u => u is not null);
}

// A member is matched to its run-start twin by its containing namespaces and types, its kind, name,
// arity and parameter types, in the same file. A member the end state has under a key no file
// had (a changed signature, a member moved between files) is matched to the one run-start
// member that lost its key with the same container, kind and name (parameters aside), in any of
// the run's files; when that is not one-to-one the shim refuses. A member is unchanged when its
// tokens are (trivia and comments do not count).
//
// A CHANGED member keeps its end-state signature and gets its twin's run-start body back
// (constructor initializer, body or expression body, accessors; the async modifier follows the
// twin): the shim has the run-start behaviour. A body that does not compile in the new signature
// (a renamed parameter, a member it used gone) makes the shim not build; the proof names the
// member then. An ADDED member gets a neutral body: a value-returning body returns default, a void
// one does nothing, an iterator yields nothing, an async Task / Task<T> / ValueTask / ValueTask<T>
// returns a completed task of default (the async modifier is dropped), out parameters are
// assigned default, a constructor's body is emptied and its initializer kept only when it passes
// the constructor's own parameters. An ADDED member that takes over what the run-start code
// dispatched or bound to does not get a neutral body: an override, or a member hiding an
// inherited one with new, delegates to the base member (DelegateToBase); an added method,
// constructor, operator or conversion that old call sites could now bind to is refused
// (RunStartFacts.CapturesOldCalls). Declarations without behaviour stay as written: new fields and
// auto-properties without initializers, new constants and enum members, new types, delegates,
// using directives. What the shim cannot handle leaves the file unsupported: a changed type
// declaration (kind, modifiers, attributes, base types, primary-constructor parameters,
// constraints), changed generic constraints of a member, a field, property or event initializer
// the run added or changed, a changed constant or enum value, attributes on an added or changed
// member, a static constructor, a partial member, top-level statements, assembly attributes,
// by-reference returns, async iterators, #if regions (the parse cannot tell which branch the build
// takes) and a member declared twice under one name.
internal sealed class BehaviourShim : IBehaviourShim
{
    private const string Default = "default!";

    // A changed member longer than this many lines on either side is not line-diffed; none of its
    // lines count as changed (fail closed: a test then has to run another changed line).
    private const int MaxDiffLines = 2000;

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    // One member as the index sees it: its key, its key without parameters, the file it is in.
    private sealed record Entry(string Key, string Loose, string Path, MemberDeclarationSyntax Member);

    private sealed class FileState(ShimSource source)
    {
        public ShimSource Source { get; } = source;

        public CompilationUnitSyntax Start { get; set; }

        public CompilationUnitSyntax End { get; set; }

        public List<Entry> Before { get; set; } = [];

        public List<Entry> After { get; set; } = [];

        public string Unsupported { get; set; }

        public SortedSet<int> Lines { get; } = [];

        public List<TextChange> Edits { get; } = [];

        public HashSet<string> RestoredKeys { get; } = new(StringComparer.Ordinal);

        public HashSet<string> DelegatedKeys { get; } = new(StringComparer.Ordinal);

        public void Refuse(string why) => Unsupported ??= why;
    }

    public ShimmedChange Neutralise(IReadOnlyList<ShimSource> sources, IReadOnlyList<string> unchangedTexts = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var files = sources.Select(s => new FileState(s)).ToList();
        foreach (var file in files)
        {
            var path = file.Source.Path;
            if (file.Source.StartText is not null)
            {
                file.Start = Parse(file.Source.StartText, path);
                file.Before = Index(file.Start, path);
            }
            if (file.Source.EndText is null)
            {
                continue;
            }

            file.End = Parse(file.Source.EndText, path);
            file.After = Index(file.End, path);
            if (file.End.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                file.Refuse($"'{path}' does not parse as C#");
            }
            if (file.End.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.IfDirectiveTrivia)))
            {
                file.Refuse($"'{path}' has #if regions, and the shim cannot tell which of them the build compiles");
            }
            if (!SameTokens(file.Start?.AttributeLists, file.End.AttributeLists))
            {
                file.Refuse($"the assembly attributes in '{path}' changed");
            }
        }

        // Same-file twins by key; what is left on either side is matched across signatures and files.
        var twins = new Dictionary<Entry, Entry>();
        var unmatchedBefore = new List<Entry>();
        var unmatchedAfter = new List<(FileState File, Entry Entry)>();
        foreach (var file in files)
        {
            var before = file.Before.ToLookup(e => e.Key, StringComparer.Ordinal);
            var after = file.After.ToLookup(e => e.Key, StringComparer.Ordinal);
            unmatchedBefore.AddRange(file.Before.Where(e => !after.Contains(e.Key)));
            foreach (var group in after)
            {
                var members = group.ToList();
                var old = before[group.Key].ToList();
                if (members.Count > 1 || old.Count > 1)
                {
                    if (old.Count != members.Count || members.Where((m, i) => !SameMember(old[i].Member, m.Member)).Any())
                    {
                        file.Refuse($"{Describe(members[0].Member)} in '{file.Source.Path}' is declared more than once under one name, so the shim cannot tell which one changed");
                        foreach (var member in members)
                        {
                            AddExecutableLines(member.Member, null, file.Lines);
                        }
                    }
                    continue;
                }
                if (old.Count == 1)
                {
                    twins[members[0]] = old[0];
                }
                else
                {
                    unmatchedAfter.Add((file, members[0]));
                }
            }
        }

        var claimants = unmatchedAfter
            .SelectMany(a => Candidates(a.Entry, unmatchedBefore).Select(b => (Before: b, After: a.Entry)))
            .ToLookup(p => p.Before);
        var added = new HashSet<Entry>();
        foreach (var (file, entry) in unmatchedAfter)
        {
            var candidates = Candidates(entry, unmatchedBefore);
            if (candidates.Count == 0)
            {
                added.Add(entry);
                continue;
            }
            if (candidates.Count > 1 || claimants[candidates[0]].Count() > 1)
            {
                file.Refuse($"{Describe(entry.Member)} in '{file.Source.Path}' replaces a member the run removed or moved, and the shim cannot tell which one");
                AddExecutableLines(entry.Member, null, file.Lines);
                continue;
            }
            twins[entry] = candidates[0];
        }

        var facts = new RunStartFacts([
            .. files.SelectMany(f => f.Before),
            .. (unchangedTexts ?? []).SelectMany(t => Index(Parse(t, null), null))]);
        foreach (var file in files.Where(f => f.End is not null))
        {
            foreach (var entry in file.After)
            {
                twins.TryGetValue(entry, out var twinEntry);
                var twin = twinEntry?.Member;
                if (twin is null && !added.Contains(entry))
                {
                    continue;
                }
                if (twin is not null && SameMember(twin, entry.Member))
                {
                    continue;
                }

                AddExecutableLines(entry.Member, twin, file.Lines);
                if (Check(entry.Member, twin) is { } why)
                {
                    file.Refuse($"{why} in '{file.Source.Path}'");
                    continue;
                }

                string refusal;
                List<TextChange> edits;
                if (twin is not null && BodyRegion(entry.Member) is not null && BodyRegion(twin) is not null)
                {
                    edits = Restore(entry.Member, twin);
                    refusal = null;
                    file.RestoredKeys.Add(entry.Key);
                }
                else if (twin is null && (entry.Member.Modifiers.Any(SyntaxKind.OverrideKeyword) || entry.Member.Modifiers.Any(SyntaxKind.NewKeyword)))
                {
                    edits = DelegateToBase(entry, facts, out refusal);
                    if (refusal is null && edits.Count > 0)
                    {
                        file.DelegatedKeys.Add(entry.Key);
                    }
                }
                else if (twin is null && facts.CapturesOldCalls(entry) is { } capture)
                {
                    edits = null;
                    refusal = capture;
                }
                else
                {
                    edits = Neutral(entry.Member, twin, out refusal);
                }

                if (refusal is null)
                {
                    file.Edits.AddRange(edits);
                }
                else
                {
                    file.Refuse($"{refusal} in '{file.Source.Path}'");
                }
            }
        }

        return new ShimmedChange([.. files.Where(f => f.End is not null).Select(Result)]);
    }

    private static ShimmedFile Result(FileState file)
    {
        var path = file.Source.Path;
        if (file.Unsupported is not null)
        {
            return new ShimmedFile(path, null, file.Unsupported, [.. file.Lines], []);
        }

        var text = SourceText.From(file.Source.EndText).WithChanges(file.Edits.OrderBy(e => e.Span.Start)).ToString();
        var shim = Parse(text, path);
        if (shim.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return new ShimmedFile(path, null, $"the shim of '{path}' does not parse as C#", [.. file.Lines], []);
        }

        var restored = Index(shim, path)
            .Where(e => file.RestoredKeys.Contains(e.Key) || file.DelegatedKeys.Contains(e.Key))
            .Select(e => e.Member.SyntaxTree.GetLineSpan(e.Member.Span) is var at
                ? new RestoredMember(Describe(e.Member), at.StartLinePosition.Line + 1, at.EndLinePosition.Line + 1, file.DelegatedKeys.Contains(e.Key))
                : null)
            .ToList();
        return new ShimmedFile(path, text, null, [.. file.Lines], restored);
    }

    private static CompilationUnitSyntax Parse(string text, string path)
        => (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(text, ParseOptions, path ?? string.Empty).GetRoot();

    // The run-start members entry may replace: same container, kind and name; when more than one,
    // the one with entry's exact key.
    private static List<Entry> Candidates(Entry entry, List<Entry> unmatchedBefore)
    {
        var loose = unmatchedBefore.Where(b => string.Equals(b.Loose, entry.Loose, StringComparison.Ordinal)).ToList();
        return loose.Count <= 1 ? loose : [.. loose.Where(b => string.Equals(b.Key, entry.Key, StringComparison.Ordinal))];
    }

    // The part of a member that holds its behaviour: a constructor's initializer and body, a
    // method's body or expression body, a property's, indexer's or event's accessors or
    // expression body. Null when it has none.
    private static TextSpan? BodyRegion(MemberDeclarationSyntax member) => member switch
    {
        ConstructorDeclarationSyntax c when (c.Initializer ?? (SyntaxNode)c.Body ?? c.ExpressionBody) is { } first => TextSpan.FromBounds(first.SpanStart, c.Span.End),
        BaseMethodDeclarationSyntax m when ((SyntaxNode)m.Body ?? m.ExpressionBody) is { } first => TextSpan.FromBounds(first.SpanStart, m.Span.End),
        PropertyDeclarationSyntax { AccessorList: { } accessors } => accessors.Span,
        PropertyDeclarationSyntax { ExpressionBody: { } arrow } p => TextSpan.FromBounds(arrow.SpanStart, p.Span.End),
        IndexerDeclarationSyntax { AccessorList: { } accessors } => accessors.Span,
        IndexerDeclarationSyntax { ExpressionBody: { } arrow } i => TextSpan.FromBounds(arrow.SpanStart, i.Span.End),
        EventDeclarationSyntax { AccessorList: { } accessors } => accessors.Span,
        _ => null,
    };

    // Round-2 critic: an ADDED override, or an added member that hides an inherited one with new,
    // takes over calls the run-start code dispatched or bound to the base member. Its shim body
    // delegates to that base member with the same arguments, which is what the run-start code
    // did: a method returns (or calls) base.M(args), async dropped; property and indexer
    // accessors get and set base.P / base[args]; event accessors add to and remove from base.E.
    // Refused when there is nothing to delegate to or the shape does not allow it: a static or
    // field-like member, a type, a by-reference return, an override of a record's
    // compiler-made members, a base member the run-start code declares abstract.
    private static List<TextChange> DelegateToBase(Entry entry, RunStartFacts facts, out string refusal)
    {
        string problem = null;
        var edits = DelegateEdits(entry, facts, why => problem = why);
        refusal = problem;
        return edits;
    }

    private static List<TextChange> DelegateEdits(Entry entry, RunStartFacts facts, Action<string> refused)
    {
        var member = entry.Member;
        var name = Describe(member);
        var verb = member.Modifiers.Any(SyntaxKind.OverrideKeyword) ? "overrides" : "hides";
        List<TextChange> Refuse(string why)
        {
            refused($"{name} {verb} an inherited member, and {why}");
            return null;
        }

        if (member.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            return Refuse("the shim cannot delegate a static member to its base");
        }
        if (member is BaseTypeDeclarationSyntax or BaseFieldDeclarationSyntax or DelegateDeclarationSyntax)
        {
            return Refuse("a type, field or field-like event cannot delegate to the member it replaces");
        }
        if (member.Parent is RecordDeclarationSyntax && member is MethodDeclarationSyntax { Identifier.ValueText: "ToString" or "Equals" or "GetHashCode" or "PrintMembers" })
        {
            return Refuse("the base of a record's own ToString, Equals, GetHashCode or PrintMembers is not what the record did before");
        }
        if (member.Modifiers.Any(SyntaxKind.OverrideKeyword) && facts.IsAbstractInBase(entry))
        {
            return Refuse("the base member is abstract, so the code from before the change had no behaviour to delegate to");
        }

        var region = BodyRegion(member);
        if (region is null)
        {
            return [];
        }

        string Arguments(BaseParameterListSyntax parameters)
            => string.Join(", ", parameters.Parameters.Select(p => string.Concat(p.Modifiers.Where(m => m.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword).Select(m => m.ValueText + " ")) + p.Identifier.ValueText));

        switch (member)
        {
            case MethodDeclarationSyntax m:
                if (m.ReturnType is RefTypeSyntax)
                {
                    return Refuse("it returns by reference");
                }

                var typeArguments = m.TypeParameterList is null ? string.Empty : "<" + string.Join(", ", m.TypeParameterList.Parameters.Select(p => p.Identifier.ValueText)) + ">";
                var call = $"base.{m.Identifier.ValueText}{typeArguments}({Arguments(m.ParameterList)})";
                var isVoid = m.ReturnType is PredefinedTypeSyntax p && p.Keyword.IsKind(SyntaxKind.VoidKeyword);
                var edits = new List<TextChange> { new(region.Value, isVoid ? "{ " + call + "; }" : "=> " + call + "!;") };
                var async = m.Modifiers.FirstOrDefault(k => k.IsKind(SyntaxKind.AsyncKeyword));
                if (async.IsKind(SyntaxKind.AsyncKeyword))
                {
                    edits.Add(new TextChange(TextSpan.FromBounds(async.SpanStart, async.FullSpan.End), string.Empty));
                }
                return edits;
            case PropertyDeclarationSyntax or IndexerDeclarationSyntax or EventDeclarationSyntax:
                var property = (BasePropertyDeclarationSyntax)member;
                if (property.Type is RefTypeSyntax)
                {
                    return Refuse("it returns by reference");
                }

                var target = member switch
                {
                    IndexerDeclarationSyntax i => $"base[{Arguments(i.ParameterList)}]",
                    PropertyDeclarationSyntax pr => "base." + pr.Identifier.ValueText,
                    EventDeclarationSyntax e => "base." + e.Identifier.ValueText,
                    _ => null,
                };
                if (property.AccessorList is null)
                {
                    return [new TextChange(region.Value, "=> " + target + "!;")];
                }

                var accessors = property.AccessorList.Accessors.Select(a => string.Concat(a.Modifiers.Select(k => k.ValueText + " ")) + a.Keyword.ValueText + " => " + a.Kind() switch
                {
                    SyntaxKind.GetAccessorDeclaration => target + "!",
                    SyntaxKind.AddAccessorDeclaration => target + " += value",
                    SyntaxKind.RemoveAccessorDeclaration => target + " -= value",
                    _ => target + " = value",
                } + ";");
                return [new TextChange(region.Value, "{ " + string.Join(" ", accessors) + " }")];
            default:
                return Refuse("the shim cannot delegate this kind of member to its base");
        }
    }

    // What the run-start code declared, to know what its call sites could bind to.
    private sealed class RunStartFacts
    {
        private readonly HashSet<string> _types = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(int Min, int Max)>> _methods = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(int Min, int Max)>> _constructors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _abstract = new(StringComparer.Ordinal);

        public RunStartFacts(IReadOnlyList<Entry> runStart)
        {
            foreach (var entry in runStart)
            {
                switch (entry.Member)
                {
                    case BaseTypeDeclarationSyntax type:
                        _types.Add(entry.Key);
                        if (type is TypeDeclarationSyntax declared and not InterfaceDeclarationSyntax)
                        {
                            var ctors = runStart.Where(e => e.Member is ConstructorDeclarationSyntax c && !c.Modifiers.Any(SyntaxKind.StaticKeyword) && ContainerOf(e) == entry.Key)
                                .Select(e => Arity(((ConstructorDeclarationSyntax)e.Member).ParameterList, extension: false))
                                .ToList();
                            if (declared.ParameterList is { } primary)
                            {
                                ctors.Add(Arity(primary, extension: false));
                            }
                            if ((ctors.Count == 0 && !declared.Modifiers.Any(SyntaxKind.StaticKeyword)) || declared is StructDeclarationSyntax || (declared is RecordDeclarationSyntax r && r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword)))
                            {
                                ctors.Add((0, 0));
                            }
                            _constructors[entry.Key] = ctors;
                        }
                        break;
                    case MethodDeclarationSyntax m:
                        Add(_methods, m.Identifier.ValueText, Arity(m.ParameterList, IsExtension(m)));
                        if (m.Modifiers.Any(SyntaxKind.AbstractKeyword) || m.Parent is InterfaceDeclarationSyntax)
                        {
                            AbstractIn(entry);
                        }
                        break;
                    case BasePropertyDeclarationSyntax p when p.Modifiers.Any(SyntaxKind.AbstractKeyword):
                        AbstractIn(entry);
                        break;
                }
            }
        }

        // Why an added member could capture calls the run-start code made, null when it cannot: a
        // method on a type that existed at the start (or an extension method) callable with an
        // argument count some run-start method of that name accepts; a constructor of such a type
        // callable with an argument count one of its run-start constructors accepts; an operator
        // or conversion on such a type. A member of a type the run added cannot be named by old code.
        public string CapturesOldCalls(Entry entry)
        {
            var name = Describe(entry.Member);
            var existed = _types.Contains(ContainerOf(entry));
            switch (entry.Member)
            {
                case MethodDeclarationSyntax m when existed || IsExtension(m):
                    var arity = Arity(m.ParameterList, IsExtension(m));
                    return _methods.TryGetValue(m.Identifier.ValueText, out var old) && old.Any(o => Overlaps(o, arity))
                        ? $"the new {name} can be called with the same number of arguments as a '{m.Identifier.ValueText}' the code from before the change has, so old calls could now bind to it"
                        : null;
                case ConstructorDeclarationSyntax c when existed && !c.Modifiers.Any(SyntaxKind.StaticKeyword):
                    var ctor = Arity(c.ParameterList, extension: false);
                    return _constructors.TryGetValue(ContainerOf(entry), out var ctors) && ctors.Any(o => Overlaps(o, ctor))
                        ? $"the new {name} can be called with the same number of arguments as one from before the change, so old 'new' expressions could now bind to it"
                        : null;
                case OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax when existed:
                    return $"the new {name} is on a type from before the change, so old expressions could now bind to it";
                default:
                    return null;
            }
        }

        // The run-start base type of entry's type (by its first base type's simple name) declares
        // entry's member abstract.
        public bool IsAbstractInBase(Entry entry)
            => entry.Member.Parent is TypeDeclarationSyntax { BaseList.Types: [var first, ..] }
                && SimpleName(first.Type) is { } baseName
                && _abstract.TryGetValue(baseName, out var members)
                && members.Contains(entry.Loose[(entry.Loose.LastIndexOf('/') + 1)..]);

        private void AbstractIn(Entry entry)
        {
            if (entry.Member.Parent is BaseTypeDeclarationSyntax type)
            {
                if (!_abstract.TryGetValue(type.Identifier.ValueText, out var members))
                {
                    _abstract[type.Identifier.ValueText] = members = new HashSet<string>(StringComparer.Ordinal);
                }
                members.Add(entry.Loose[(entry.Loose.LastIndexOf('/') + 1)..]);
            }
        }

        private static void Add(Dictionary<string, List<(int Min, int Max)>> map, string key, (int Min, int Max) arity)
        {
            if (!map.TryGetValue(key, out var list))
            {
                map[key] = list = [];
            }
            list.Add(arity);
        }

        private static string ContainerOf(Entry entry) => entry.Key[..Math.Max(0, entry.Key.LastIndexOf('/'))];

        private static bool IsExtension(MethodDeclarationSyntax m)
            => m.ParameterList.Parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) ?? false;

        private static bool Overlaps((int Min, int Max) a, (int Min, int Max) b) => a.Min <= b.Max && b.Min <= a.Max;

        // The argument counts a call can pass: the required parameters up to all of them (any
        // number with params); an extension method's receiver is not an argument.
        private static (int Min, int Max) Arity(BaseParameterListSyntax parameters, bool extension)
        {
            var all = parameters?.Parameters ?? default;
            var min = all.Count(p => p.Default is null && !p.Modifiers.Any(SyntaxKind.ParamsKeyword));
            var max = all.Any(p => p.Modifiers.Any(SyntaxKind.ParamsKeyword)) ? int.MaxValue : all.Count;
            return extension ? (Math.Max(0, min - 1), max == int.MaxValue ? max : Math.Max(0, max - 1)) : (min, max);
        }

        private static string SimpleName(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
            SimpleNameSyntax s => s.Identifier.ValueText,
            _ => null,
        };
    }

    // A changed member with its twin's run-start body in its end-state signature; a method's async
    // modifier follows the twin, as the body was written for it.
    private static List<TextChange> Restore(MemberDeclarationSyntax member, MemberDeclarationSyntax twin)
    {
        var region = BodyRegion(member).Value;
        var old = BodyRegion(twin).Value;
        var edits = new List<TextChange> { new(region, twin.SyntaxTree.GetText().ToString(old)) };
        if (member is MethodDeclarationSyntax m && twin is MethodDeclarationSyntax t)
        {
            var async = m.Modifiers.FirstOrDefault(k => k.IsKind(SyntaxKind.AsyncKeyword));
            var wasAsync = t.Modifiers.Any(SyntaxKind.AsyncKeyword);
            if (async.IsKind(SyntaxKind.AsyncKeyword) && !wasAsync)
            {
                edits.Add(new TextChange(TextSpan.FromBounds(async.SpanStart, async.FullSpan.End), string.Empty));
            }
            else if (!async.IsKind(SyntaxKind.AsyncKeyword) && wasAsync)
            {
                edits.Add(new TextChange(new TextSpan(m.ReturnType.SpanStart, 0), "async "));
            }
        }
        return edits;
    }

    // Why an added (twin null) or changed member cannot be neutralised, null when it can.
    private static string Check(MemberDeclarationSyntax member, MemberDeclarationSyntax twin)
    {
        var name = Describe(member);
        if (member is BaseTypeDeclarationSyntax)
        {
            return CheckType(member, twin, name);
        }
        if (!SameTokens(twin?.AttributeLists, member.AttributeLists))
        {
            return $"the attributes of {name} changed";
        }
        if (member.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return $"{name} is a partial member, whose parts the shim cannot see together";
        }

        return member switch
        {
            GlobalStatementSyntax => "the top-level statements changed",
            IncompleteMemberSyntax => $"{name} is incomplete",
            ConstructorDeclarationSyntax c when c.Modifiers.Any(SyntaxKind.StaticKeyword) => $"{name} is a static constructor, which runs on its own",
            BaseFieldDeclarationSyntax f when f.Modifiers.Any(SyntaxKind.ConstKeyword)
                => twin is null || SameInitializers(twin, f) ? null : $"the value of constant {name} changed",
            BaseFieldDeclarationSyntax f when !SameInitializers(twin, f) => $"{name} has an initializer the run added or changed",
            EnumMemberDeclarationSyntax e when twin is EnumMemberDeclarationSyntax old && !SameTokens(old.EqualsValue, e.EqualsValue) => $"the value of enum member {name} changed",
            PropertyDeclarationSyntax p when p.Initializer is not null && !(twin is PropertyDeclarationSyntax { Initializer: { } old } && SameTokens(old, p.Initializer))
                => $"{name} has an initializer the run added or changed",
            MethodDeclarationSyntax m when twin is MethodDeclarationSyntax old && !SameTokens(old.ConstraintClauses, m.ConstraintClauses) => $"the generic constraints of {name} changed",
            _ => null,
        };
    }

    // Each variable of field either has no initializer or the one its run-start twin has.
    private static bool SameInitializers(MemberDeclarationSyntax twin, BaseFieldDeclarationSyntax field)
    {
        var before = (twin as BaseFieldDeclarationSyntax)?.Declaration.Variables
            .GroupBy(v => v.Identifier.ValueText, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Initializer, StringComparer.Ordinal) ?? [];
        return field.Declaration.Variables.All(v => v.Initializer is null
            || (before.TryGetValue(v.Identifier.ValueText, out var old) && SameTokens(old, v.Initializer)));
    }

    // A type's own declaration, without its members: a changed one changes the type's shape. A
    // new type is a declaration; only its attributes and a primary-constructor base call that
    // computes its arguments carry behaviour the shim cannot take out.
    private static string CheckType(MemberDeclarationSyntax type, MemberDeclarationSyntax twin, string name)
    {
        if (twin is not null)
        {
            return string.Equals(Header(twin), Header(type), StringComparison.Ordinal)
                ? null
                : $"the declaration of {name} changed (its kind, modifiers, attributes, base types, parameters or constraints)";
        }
        if (type.AttributeLists.Count > 0)
        {
            return $"the new {name} has attributes";
        }

        return type is TypeDeclarationSyntax { BaseList: { } bases, ParameterList: { } parameters }
            && bases.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any(b => !OnlyParameters(b.ArgumentList, parameters))
                ? $"the new {name} passes computed arguments to its base type"
                : null;
    }

    // The edits that neutralise an added or changed member; null with refusal when it cannot be.
    private static List<TextChange> Neutral(MemberDeclarationSyntax member, MemberDeclarationSyntax twin, out string refusal)
    {
        refusal = null;
        var name = Describe(member);
        var edits = new List<TextChange>();
        switch (member)
        {
            case MethodDeclarationSyntax m:
                return NeutralMethod(m, name, edits, out refusal) ? edits : null;
            case OperatorDeclarationSyntax o:
                if (o.ReturnType is RefTypeSyntax)
                {
                    refusal = $"{name} returns by reference";
                    return null;
                }
                NeutralBody(o.Body, o.ExpressionBody, o, Default, [], edits);
                return edits;
            case ConversionOperatorDeclarationSyntax c:
                NeutralBody(c.Body, c.ExpressionBody, c, Default, [], edits);
                return edits;
            case ConstructorDeclarationSyntax c:
                if (c.Initializer is { } initializer
                    && !(twin is ConstructorDeclarationSyntax { Initializer: { } old } && SameTokens(old, initializer))
                    && !OnlyParameters(initializer.ArgumentList, c.ParameterList))
                {
                    refusal = $"{name} passes computed arguments to {initializer.ThisOrBaseKeyword.ValueText}(...)";
                    return null;
                }
                NeutralBody(c.Body, c.ExpressionBody, c, null, OutAssignments(c.ParameterList), edits);
                return edits;
            case DestructorDeclarationSyntax d:
                NeutralBody(d.Body, d.ExpressionBody, d, null, [], edits);
                return edits;
            case BasePropertyDeclarationSyntax p:
                if (p.Type is RefTypeSyntax)
                {
                    refusal = $"{name} returns by reference";
                    return null;
                }
                NeutralProperty(p, edits);
                return edits;
            default:
                return edits;
        }
    }

    private static bool NeutralMethod(MethodDeclarationSyntax m, string name, List<TextChange> edits, out string refusal)
    {
        refusal = null;
        if (m.Body is null && m.ExpressionBody is null)
        {
            return true;
        }
        if (m.ReturnType is RefTypeSyntax)
        {
            refusal = $"{name} returns by reference";
            return false;
        }

        var outs = OutAssignments(m.ParameterList);
        var isVoid = m.ReturnType is PredefinedTypeSyntax p && p.Keyword.IsKind(SyntaxKind.VoidKeyword);
        var async = m.Modifiers.FirstOrDefault(t => t.IsKind(SyntaxKind.AsyncKeyword));
        var iterator = m.Body is not null && IsIterator(m.Body);
        if (async.IsKind(SyntaxKind.AsyncKeyword))
        {
            if (iterator)
            {
                refusal = $"{name} is an async iterator";
                return false;
            }

            var completed = isVoid ? null : CompletedTask(m.ReturnType);
            if (!isVoid && completed is null)
            {
                refusal = $"{name} is async and returns {m.ReturnType}, which the shim cannot complete";
                return false;
            }

            edits.Add(new TextChange(TextSpan.FromBounds(async.SpanStart, async.FullSpan.End), string.Empty));
            NeutralBody(m.Body, m.ExpressionBody, m, completed, outs, edits);
            return true;
        }
        if (iterator)
        {
            edits.Add(new TextChange(m.Body.Span, "{ yield break; }"));
            return true;
        }

        NeutralBody(m.Body, m.ExpressionBody, m, isVoid ? null : Default, outs, edits);
        return true;
    }

    // Replaces a member's body: an expression body keeps its form when it returns a value and
    // has no out parameter to assign; otherwise a block. returns: null for a member that returns
    // nothing.
    private static void NeutralBody(BlockSyntax body, ArrowExpressionClauseSyntax arrow, SyntaxNode member, string returns, IReadOnlyList<string> outs, List<TextChange> edits)
    {
        var block = "{ " + string.Concat(outs.Select(o => o + " = default!; ")) + (returns is null ? string.Empty : "return " + returns + "; ") + "}";
        if (body is not null)
        {
            edits.Add(new TextChange(body.Span, block));
        }
        else if (arrow is not null)
        {
            if (returns is not null && outs.Count == 0)
            {
                edits.Add(new TextChange(arrow.Expression.Span, returns));
            }
            else
            {
                var semicolon = member.ChildTokens().LastOrDefault(t => t.IsKind(SyntaxKind.SemicolonToken));
                var endAt = semicolon.IsKind(SyntaxKind.SemicolonToken) ? semicolon.Span.End : arrow.Span.End;
                edits.Add(new TextChange(TextSpan.FromBounds(arrow.SpanStart, endAt), block));
            }
        }
    }

    private static void NeutralProperty(BasePropertyDeclarationSyntax property, List<TextChange> edits)
    {
        var arrow = property switch
        {
            PropertyDeclarationSyntax p => p.ExpressionBody,
            IndexerDeclarationSyntax i => i.ExpressionBody,
            _ => null,
        };
        if (arrow is not null)
        {
            edits.Add(new TextChange(arrow.Expression.Span, Default));
            return;
        }

        foreach (var accessor in property.AccessorList?.Accessors ?? default)
        {
            if (accessor.Body is null && accessor.ExpressionBody is null)
            {
                continue;
            }
            if (accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
            {
                if (accessor.Body is not null && IsIterator(accessor.Body))
                {
                    edits.Add(new TextChange(accessor.Body.Span, "{ yield break; }"));
                    continue;
                }
                NeutralBody(accessor.Body, accessor.ExpressionBody, accessor, Default, [], edits);
            }
            else
            {
                NeutralBody(accessor.Body, accessor.ExpressionBody, accessor, null, [], edits);
            }
        }
    }

    // A completed task of default for the async return types the shim knows; null for others.
    private static string CompletedTask(TypeSyntax returnType)
    {
        var simple = returnType switch
        {
            QualifiedNameSyntax q => q.Right,
            AliasQualifiedNameSyntax a => a.Name,
            SimpleNameSyntax s => s,
            _ => null,
        };
        return simple switch
        {
            IdentifierNameSyntax { Identifier.ValueText: "Task" } => "global::System.Threading.Tasks.Task.CompletedTask",
            GenericNameSyntax { Identifier.ValueText: "Task", TypeArgumentList.Arguments: [var t] } => $"global::System.Threading.Tasks.Task.FromResult<{t}>(default!)",
            IdentifierNameSyntax { Identifier.ValueText: "ValueTask" } => "default",
            GenericNameSyntax { Identifier.ValueText: "ValueTask", TypeArgumentList.Arguments.Count: 1 } => "default",
            _ => null,
        };
    }

    private static List<string> OutAssignments(BaseParameterListSyntax parameters)
        => parameters is null
            ? []
            : [.. parameters.Parameters.Where(p => p.Modifiers.Any(SyntaxKind.OutKeyword)).Select(p => p.Identifier.ValueText)];

    // A yield in the body itself, not in a local function or lambda inside it.
    private static bool IsIterator(BlockSyntax body)
        => body.DescendantNodes(n => n is not LocalFunctionStatementSyntax and not AnonymousFunctionExpressionSyntax).OfType<YieldStatementSyntax>().Any();

    // Every argument is one of the constructor's own parameters, as written.
    private static bool OnlyParameters(ArgumentListSyntax arguments, ParameterListSyntax parameters)
    {
        var names = parameters.Parameters.Select(p => p.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        return arguments.Arguments.All(a => a.RefKindKeyword.IsKind(SyntaxKind.None) && a.Expression is IdentifierNameSyntax id && names.Contains(id.Identifier.ValueText));
    }

    // The executable lines of a member with a body: each statement's lines (a compound statement
    // only its header up to the closing parenthesis), each expression body's, a constructor
    // initializer's. Blocks, local function headers, labels, try / checked / unsafe headers and
    // declarations without a body hold none. With a twin (a changed member), only those of its
    // lines that the line diff against the twin does not match.
    private static void AddExecutableLines(MemberDeclarationSyntax member, MemberDeclarationSyntax twin, SortedSet<int> lines)
    {
        var tree = member.SyntaxTree;
        var differs = twin is null ? null : DifferingLines(member, twin);
        void Add(TextSpan span)
        {
            var at = tree.GetLineSpan(span);
            for (var line = at.StartLinePosition.Line; line <= at.EndLinePosition.Line; line++)
            {
                if (differs is null || differs.Contains(line + 1))
                {
                    lines.Add(line + 1);
                }
            }
        }

        void Body(SyntaxNode body)
        {
            switch (body)
            {
                case ArrowExpressionClauseSyntax arrow:
                    Add(arrow.Expression.Span);
                    break;
                case BlockSyntax block:
                    foreach (var statement in block.DescendantNodes().OfType<StatementSyntax>())
                    {
                        if (Header(statement) is { } header)
                        {
                            Add(header);
                        }
                    }
                    foreach (var local in block.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Where(l => l.ExpressionBody is not null))
                    {
                        Add(local.ExpressionBody.Expression.Span);
                    }
                    break;
            }
        }

        switch (member)
        {
            case BaseMethodDeclarationSyntax method:
                Body(method.Body);
                Body(method.ExpressionBody);
                if (method is ConstructorDeclarationSyntax { Initializer: { } initializer })
                {
                    Add(initializer.Span);
                }
                break;
            case BasePropertyDeclarationSyntax property:
                Body((property as PropertyDeclarationSyntax)?.ExpressionBody ?? (property as IndexerDeclarationSyntax)?.ExpressionBody);
                foreach (var accessor in property.AccessorList?.Accessors ?? default)
                {
                    Body(accessor.Body);
                    Body(accessor.ExpressionBody);
                }
                break;
        }
    }

    // The 1-based lines of member (in its file) that a longest-common-subsequence diff of its
    // lines against twin's (each trimmed) does not match. Empty when either side is longer than
    // MaxDiffLines.
    private static HashSet<int> DifferingLines(MemberDeclarationSyntax member, MemberDeclarationSyntax twin)
    {
        static (int First, string[] Lines) LinesOf(MemberDeclarationSyntax node)
        {
            var text = node.SyntaxTree.GetText();
            var at = text.Lines.GetLinePositionSpan(node.Span);
            return (at.Start.Line, [.. Enumerable.Range(at.Start.Line, at.End.Line - at.Start.Line + 1).Select(i => text.Lines[i].ToString().Trim())]);
        }

        var (first, now) = LinesOf(member);
        var (_, was) = LinesOf(twin);
        if (now.Length > MaxDiffLines || was.Length > MaxDiffLines)
        {
            return [];
        }

        var lcs = new int[now.Length + 1][];
        for (var i = 0; i <= now.Length; i++)
        {
            lcs[i] = new int[was.Length + 1];
        }
        for (var i = now.Length - 1; i >= 0; i--)
        {
            for (var j = was.Length - 1; j >= 0; j--)
            {
                lcs[i][j] = string.Equals(now[i], was[j], StringComparison.Ordinal) ? lcs[i + 1][j + 1] + 1 : Math.Max(lcs[i + 1][j], lcs[i][j + 1]);
            }
        }

        var differs = new HashSet<int>();
        int a = 0, b = 0;
        while (a < now.Length)
        {
            if (b < was.Length && string.Equals(now[a], was[b], StringComparison.Ordinal))
            {
                a++;
                b++;
            }
            else if (b < was.Length && lcs[a][b + 1] >= lcs[a + 1][b])
            {
                b++;
            }
            else
            {
                differs.Add(first + a + 1);
                a++;
            }
        }
        return differs;
    }

    // The executable span of a statement; null for one that holds none of its own.
    private static TextSpan? Header(StatementSyntax statement) => statement switch
    {
        BlockSyntax or LocalFunctionStatementSyntax or LabeledStatementSyntax or TryStatementSyntax or CheckedStatementSyntax or UnsafeStatementSyntax => null,
        IfStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.Span.End),
        WhileStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.Span.End),
        DoStatementSyntax s => TextSpan.FromBounds(s.WhileKeyword.SpanStart, s.CloseParenToken.Span.End),
        ForStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.Span.End),
        CommonForEachStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.Span.End),
        UsingStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.Span.End),
        LockStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.Span.End),
        FixedStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.Span.End),
        SwitchStatementSyntax s => TextSpan.FromBounds(s.SpanStart, s.CloseParenToken.IsKind(SyntaxKind.None) ? s.Expression.Span.End : s.CloseParenToken.Span.End),
        _ => statement.Span,
    };

    // Every member of the file with its key (see the class comment), in document order; a key may
    // be declared more than once. A type's entry is the type itself (its header is compared) and
    // its members are keyed under it.
    private static List<Entry> Index(CompilationUnitSyntax root, string path)
    {
        var index = new List<Entry>();
        if (root is null)
        {
            return index;
        }

        void Add(string key, MemberDeclarationSyntax member)
        {
            var prefix = key[..(key.LastIndexOf('/') + 1)];
            index.Add(new Entry(key, prefix + LooseKey(member, key[prefix.Length..]), path, member));
        }

        void Walk(string prefix, IEnumerable<MemberDeclarationSyntax> members)
        {
            foreach (var member in members)
            {
                switch (member)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                        Walk(prefix + "N:" + Tokens(ns.Name) + "/", ns.Members);
                        break;
                    case TypeDeclarationSyntax type:
                        var typeKey = prefix + TypeKey(type);
                        Add(typeKey, type);
                        Walk(typeKey + "/", type.Members);
                        break;
                    case EnumDeclarationSyntax e:
                        var enumKey = prefix + "T:" + e.Identifier.ValueText;
                        Add(enumKey, e);
                        foreach (var value in e.Members)
                        {
                            Add(enumKey + "/EM:" + value.Identifier.ValueText, value);
                        }
                        break;
                    default:
                        Add(prefix + MemberKey(member), member);
                        break;
                }
            }
        }

        Walk(string.Empty, root.Members);
        return index;
    }

    // A member's own key without its parameter list (a signature change keeps it); key otherwise.
    private static string LooseKey(MemberDeclarationSyntax member, string key) => member switch
    {
        MethodDeclarationSyntax m => "M:" + Explicit(m.ExplicitInterfaceSpecifier) + m.Identifier.ValueText + "`"
            + (m.TypeParameterList?.Parameters.Count ?? 0).ToString(CultureInfo.InvariantCulture),
        ConstructorDeclarationSyntax c => c.Modifiers.Any(SyntaxKind.StaticKeyword) ? "C:static" : "C:",
        OperatorDeclarationSyntax o => "O:" + Explicit(o.ExplicitInterfaceSpecifier) + o.OperatorToken.ValueText + o.CheckedKeyword.ValueText,
        IndexerDeclarationSyntax i => "I:" + Explicit(i.ExplicitInterfaceSpecifier),
        _ => key,
    };

    private static string TypeKey(TypeDeclarationSyntax type)
        => type is ExtensionBlockDeclarationSyntax extension
            ? "T:extension" + Parameters(extension.ParameterList)
            : "T:" + type.Identifier.ValueText + "`" + (type.TypeParameterList?.Parameters.Count ?? 0).ToString(CultureInfo.InvariantCulture);

    private static string MemberKey(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax m => "M:" + Explicit(m.ExplicitInterfaceSpecifier) + m.Identifier.ValueText + "`"
            + (m.TypeParameterList?.Parameters.Count ?? 0).ToString(CultureInfo.InvariantCulture) + Parameters(m.ParameterList),
        ConstructorDeclarationSyntax c => (c.Modifiers.Any(SyntaxKind.StaticKeyword) ? "C:static" : "C:") + Parameters(c.ParameterList),
        DestructorDeclarationSyntax => "D:",
        OperatorDeclarationSyntax o => "O:" + Explicit(o.ExplicitInterfaceSpecifier) + o.OperatorToken.ValueText + o.CheckedKeyword.ValueText + Parameters(o.ParameterList),
        ConversionOperatorDeclarationSyntax c => "X:" + Explicit(c.ExplicitInterfaceSpecifier) + c.ImplicitOrExplicitKeyword.ValueText + ":" + Tokens(c.Type) + Parameters(c.ParameterList),
        PropertyDeclarationSyntax p => "P:" + Explicit(p.ExplicitInterfaceSpecifier) + p.Identifier.ValueText,
        IndexerDeclarationSyntax i => "I:" + Explicit(i.ExplicitInterfaceSpecifier) + Parameters(i.ParameterList),
        EventDeclarationSyntax e => "E:" + Explicit(e.ExplicitInterfaceSpecifier) + e.Identifier.ValueText,
        EventFieldDeclarationSyntax e => "EF:" + string.Join(",", e.Declaration.Variables.Select(v => v.Identifier.ValueText)),
        FieldDeclarationSyntax f => "F:" + string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.ValueText)),
        DelegateDeclarationSyntax d => "DL:" + d.Identifier.ValueText + "`" + (d.TypeParameterList?.Parameters.Count ?? 0).ToString(CultureInfo.InvariantCulture),
        GlobalStatementSyntax => "G:",
        _ => "?:" + Tokens(member),
    };

    private static string Explicit(ExplicitInterfaceSpecifierSyntax specifier)
        => specifier is null ? string.Empty : Tokens(specifier.Name) + ".";

    private static string Parameters(BaseParameterListSyntax parameters)
        => parameters is null
            ? "()"
            : "(" + string.Join(",", parameters.Parameters.Select(p => string.Concat(p.Modifiers.Where(m => !m.IsKind(SyntaxKind.ParamsKeyword)).Select(m => m.ValueText + " ")) + Tokens(p.Type))) + ")";

    private static bool SameMember(MemberDeclarationSyntax before, MemberDeclarationSyntax after)
        => after is BaseTypeDeclarationSyntax
            ? string.Equals(Header(before), Header(after), StringComparison.Ordinal)
            : SameTokens(before, after);

    // A type's declaration without its members, its own braces, closing semicolon and the commas
    // between enum members.
    private static string Header(MemberDeclarationSyntax type)
        => string.Join("\u0001", type
            .DescendantTokens(n => n == type || !(n is MemberDeclarationSyntax && n.Parent == type))
            .Where(t => t.Parent != type || t.Kind() is not (SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken or SyntaxKind.CommaToken))
            .Select(t => t.Text));

    private static bool SameTokens(SyntaxNode before, SyntaxNode after)
        => before is null ? after is null : after is not null && string.Equals(Tokens(before), Tokens(after), StringComparison.Ordinal);

    private static bool SameTokens<T>(SyntaxList<T>? before, SyntaxList<T> after)
        where T : SyntaxNode
        => string.Equals(string.Join("\u0002", (before ?? default).Select(Tokens)), string.Join("\u0002", after.Select(Tokens)), StringComparison.Ordinal);

    private static string Tokens(SyntaxNode node)
        => node is null ? string.Empty : string.Join("\u0001", node.DescendantTokens().Select(t => t.Text));

    // A plain name for a reason: the containing types and the member.
    private static string Describe(MemberDeclarationSyntax member)
    {
        var types = member.Ancestors().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText).ToList();
        var own = member switch
        {
            BaseTypeDeclarationSyntax t => (t is EnumDeclarationSyntax ? "enum " : "type ") + string.Join(".", [.. types, t.Identifier.ValueText]),
            MethodDeclarationSyntax m => string.Join(".", [.. types, m.Identifier.ValueText]) + "()",
            ConstructorDeclarationSyntax => "the constructor of " + string.Join(".", types),
            DestructorDeclarationSyntax => "the finalizer of " + string.Join(".", types),
            OperatorDeclarationSyntax o => "operator " + o.OperatorToken.ValueText + " of " + string.Join(".", types),
            ConversionOperatorDeclarationSyntax c => "the conversion to " + c.Type + " of " + string.Join(".", types),
            PropertyDeclarationSyntax p => string.Join(".", [.. types, p.Identifier.ValueText]),
            IndexerDeclarationSyntax => "the indexer of " + string.Join(".", types),
            EventDeclarationSyntax e => string.Join(".", [.. types, e.Identifier.ValueText]),
            BaseFieldDeclarationSyntax f => string.Join(".", [.. types, string.Join(",", f.Declaration.Variables.Select(v => v.Identifier.ValueText))]),
            EnumMemberDeclarationSyntax e => string.Join(".", [.. types, e.Identifier.ValueText]),
            DelegateDeclarationSyntax d => string.Join(".", [.. types, d.Identifier.ValueText]),
            _ => "a member",
        };
        return "'" + own + "'";
    }
}
