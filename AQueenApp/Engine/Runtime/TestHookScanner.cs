using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AQueen.App.Engine.Runtime;

// AB#889: counts the test-framework hooks (AssertionCanary.TestHookAttributes applied, and the
// xUnit fixture interfaces implemented) in C# source from its syntax tree, so line breaks,
// nested brackets, escapes and comments do not hide one. Names are not bound to types: an
// attribute counts when its name, after the using aliases of the compile scope (a file's own
// and every global one) and the types derived from a hook, is a hook name. The project's own
// type named like a hook therefore counts too, the safe side under add-only. Code in an #if
// region the parse leaves inactive counts by its names following '[', ',', ':', '.' or '::'.
// One counter for dispatch and grading; a file's facts are memoized by content hash.
internal static class TestHookScanner
{
    private const int MemoLimit = 50_000;
    private const int AliasDepth = 4;
    private const string AttributeSuffix = "Attribute";

    private static readonly ConcurrentDictionary<string, SourceFacts> Memo = new(StringComparer.Ordinal);

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    private static readonly SyntaxKind[] UsePrefixes =
        [SyntaxKind.OpenBracketToken, SyntaxKind.CommaToken, SyntaxKind.ColonToken, SyntaxKind.DotToken, SyntaxKind.ColonColonToken];

    // A name as written: its last identifier, and whether it stood alone (so an alias may stand
    // for it) rather than after a qualifier.
    internal readonly record struct NameRef(string Name, bool Simple);

    internal readonly record struct AliasDecl(string Name, string Target);

    internal readonly record struct DerivedType(string Name, NameRef Base);

    internal sealed record SourceFacts(
        IReadOnlyList<AliasDecl> GlobalAliases,
        IReadOnlyList<AliasDecl> LocalAliases,
        IReadOnlyList<DerivedType> DerivedTypes,
        IReadOnlyList<NameRef> AttributeUses,
        IReadOnlyList<NameRef> BaseTypeUses,
        IReadOnlyList<NameRef> InactiveUses);

    internal static SourceFacts Facts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        if (Memo.TryGetValue(key, out var facts))
        {
            return facts;
        }
        if (Memo.Count >= MemoLimit)
        {
            Memo.Clear();
        }
        return Memo.GetOrAdd(key, Scan(text));
    }

    // The hook count of each source counted selects; aliases and derived hook types come from
    // every source, as all of them may share one assembly.
    internal static Dictionary<string, int> Count(IReadOnlyDictionary<string, SourceFacts> sources, Func<string, bool> counted)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(counted);
        var global = Lookup(sources.Values.SelectMany(f => f.GlobalAliases));
        var locals = sources.ToDictionary(e => e.Key, e => Lookup(e.Value.LocalAliases), StringComparer.OrdinalIgnoreCase);
        var attributes = new HashSet<string>(AssertionCanary.TestHookAttributes, StringComparer.Ordinal);
        var types = new HashSet<string>(AssertionCanary.TestFixtureInterfaces, StringComparer.Ordinal);

        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (path, facts) in sources)
            {
                foreach (var derived in facts.DerivedTypes)
                {
                    var bases = Resolve(derived.Base, locals[path], global, asAttribute: false);
                    if (bases.Any(b => attributes.Contains(Strip(b))))
                    {
                        changed |= attributes.Add(Strip(derived.Name));
                    }
                    if (bases.Any(types.Contains))
                    {
                        changed |= types.Add(derived.Name);
                    }
                }
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, facts) in sources.Where(e => counted(e.Key)))
        {
            var local = locals[path];
            counts[path] =
                facts.AttributeUses.Count(u => Resolve(u, local, global, asAttribute: true).Any(n => attributes.Contains(Strip(n))))
                + facts.BaseTypeUses.Count(u => Resolve(u, local, global, asAttribute: false).Any(n => types.Contains(n) || (n.EndsWith(AttributeSuffix, StringComparison.Ordinal) && attributes.Contains(Strip(n)))))
                + facts.InactiveUses.Count(u => Resolve(u, local, global, asAttribute: true).Any(n => types.Contains(n) || attributes.Contains(Strip(n))));
        }
        return counts;
    }

    private static SourceFacts Scan(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text, ParseOptions).GetCompilationUnitRoot();
        var globalAliases = new List<AliasDecl>();
        var localAliases = new List<AliasDecl>();
        var derived = new List<DerivedType>();
        Declarations(root, globalAliases, localAliases, derived);

        var inactive = new List<NameRef>();
        foreach (var trivia in root.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            var disabled = trivia.ToFullString();
            Declarations(SyntaxFactory.ParseCompilationUnit(disabled, options: ParseOptions), globalAliases, localAliases, derived);
            var previous = SyntaxKind.None;
            foreach (var token in SyntaxFactory.ParseTokens(disabled, options: ParseOptions))
            {
                if (token.IsKind(SyntaxKind.IdentifierToken) && UsePrefixes.Contains(previous))
                {
                    inactive.Add(new NameRef(token.ValueText, previous is not (SyntaxKind.DotToken or SyntaxKind.ColonColonToken)));
                }
                previous = token.Kind();
            }
        }

        return new SourceFacts(
            globalAliases,
            localAliases,
            derived,
            [.. root.DescendantNodes().OfType<AttributeSyntax>().Select(a => RefOf(a.Name)).OfType<NameRef>()],
            [.. root.DescendantNodes().OfType<BaseTypeSyntax>().Select(b => RefOf(b.Type)).OfType<NameRef>()],
            inactive);
    }

    private static void Declarations(CompilationUnitSyntax root, List<AliasDecl> globalAliases, List<AliasDecl> localAliases, List<DerivedType> derived)
    {
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (directive.Alias is { } alias && RefOf(directive.NamespaceOrType) is { } target)
            {
                var declaration = new AliasDecl(alias.Name.Identifier.ValueText, target.Name);
                (directive.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword) ? globalAliases : localAliases).Add(declaration);
            }
        }
        foreach (var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Where(t => t.BaseList is not null))
        {
            foreach (var baseType in type.BaseList.Types)
            {
                if (RefOf(baseType.Type) is { } name)
                {
                    derived.Add(new DerivedType(type.Identifier.ValueText, name));
                }
            }
        }
    }

    private static NameRef? RefOf(TypeSyntax type) => type switch
    {
        SimpleNameSyntax simple => new NameRef(simple.Identifier.ValueText, Simple: true),
        QualifiedNameSyntax qualified => new NameRef(qualified.Right.Identifier.ValueText, Simple: false),
        AliasQualifiedNameSyntax aliased => new NameRef(aliased.Name.Identifier.ValueText, Simple: false),
        _ => null,
    };

    private static Dictionary<string, List<string>> Lookup(IEnumerable<AliasDecl> aliases)
    {
        var lookup = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var alias in aliases)
        {
            if (!lookup.TryGetValue(alias.Name, out var targets))
            {
                targets = [];
                lookup[alias.Name] = targets;
            }
            targets.Add(alias.Target);
        }
        return lookup;
    }

    // The names a use may stand for: itself, and for an attribute its "Attribute" form, then
    // what an alias of that name targets, a few levels deep. Wider than the compiler, never
    // narrower.
    private static HashSet<string> Resolve(NameRef use, Dictionary<string, List<string>> local, Dictionary<string, List<string>> global, bool asAttribute)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { use.Name };
        if (asAttribute)
        {
            names.Add(use.Name + AttributeSuffix);
        }
        if (!use.Simple)
        {
            return names;
        }

        var frontier = names.ToList();
        for (var depth = 0; depth < AliasDepth && frontier.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var name in frontier)
            {
                foreach (var target in Targets(local, name).Concat(Targets(global, name)))
                {
                    if (names.Add(target))
                    {
                        next.Add(target);
                    }
                }
            }
            frontier = next;
        }
        return names;
    }

    private static IEnumerable<string> Targets(Dictionary<string, List<string>> aliases, string name)
        => aliases.TryGetValue(name, out var targets) ? targets : [];

    private static string Strip(string name)
        => name.EndsWith(AttributeSuffix, StringComparison.Ordinal) && name.Length > AttributeSuffix.Length ? name[..^AttributeSuffix.Length] : name;
}
