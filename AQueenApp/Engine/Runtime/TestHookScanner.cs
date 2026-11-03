using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AQueen.App.Engine.Runtime;

// AB#889: counts the test-framework hooks (AssertionCanary.TestHookAttributes applied, and the
// AssertionCanary.TestHookBaseTypes implemented or derived from) in C# source from its syntax
// tree, so line breaks, nested brackets, escapes and comments do not hide one. Names are not
// bound to types: a use counts when its name, after the using aliases of the compile scope (a
// file's own and every global one, chains followed to the end) and the types derived from a
// hook, is a hook name. The project's own type named like a hook therefore counts too, the
// safe side under add-only. Code in an #if region the parse leaves inactive, and tokens the
// parser skipped, count by their names following '[', ',', ':', '.' or '::'.
// One counter for dispatch and grading. A file's facts are memoized by content hash, and for
// dispatch also by path, size and write time; the memos are trimmed only between passes.
internal static class TestHookScanner
{
    private const string AttributeSuffix = "Attribute";

    // Every C# file read from disk (a diagnostic for the dispatch cost).
    internal static long FileReads;

    private static readonly ConcurrentDictionary<string, SourceFacts> Memo = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, FileStamp> Files = new(StringComparer.Ordinal);

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    private static readonly Regex InactiveSourceMap = new(@"^\s*#\s*(?:line\b(?!\s*(?:default|hidden)\b)|pragma\s+checksum\b)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // The same directives anywhere on a line, to the line's end.
    private static readonly Regex MarkupSourceMap = new(@"#[^\S\r\n]*(?:line\b(?![^\S\r\n]*(?:default|hidden)\b)|pragma[^\S\r\n]+checksum\b)[^\r\n]*", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly SyntaxKind[] UsePrefixes =
        [SyntaxKind.OpenBracketToken, SyntaxKind.CommaToken, SyntaxKind.ColonToken, SyntaxKind.DotToken, SyntaxKind.ColonColonToken];

    // A name as written: its last identifier, and whether it stood alone (so an alias may stand
    // for it) rather than after a qualifier.
    internal readonly record struct NameRef(string Name, bool Simple);

    internal readonly record struct AliasDecl(string Name, string Target);

    internal readonly record struct DerivedType(string Name, NameRef Base);

    private sealed record FileStamp(long Length, DateTime WrittenUtc, SourceFacts Facts);

    internal sealed record SourceFacts(
        IReadOnlyList<AliasDecl> GlobalAliases,
        IReadOnlyList<AliasDecl> LocalAliases,
        IReadOnlyList<DerivedType> DerivedTypes,
        IReadOnlyList<NameRef> AttributeUses,
        IReadOnlyList<NameRef> BaseTypeUses,
        IReadOnlyList<NameRef> InactiveUses,
        IReadOnlyList<string> SourceMaps);

    // Called before a pass over a tree, never during one: one pass sees at most
    // WorkingTree.MaxEntries files, so a pass never loses the memo it is filling.
    internal static void TrimMemos()
    {
        if (Memo.Count > WorkingTree.MaxEntries)
        {
            Memo.Clear();
        }
        if (Files.Count > WorkingTree.MaxEntries)
        {
            Files.Clear();
        }
    }

    internal static SourceFacts Facts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return Memo.TryGetValue(key, out var facts) ? facts : Memo.GetOrAdd(key, Scan(text));
    }

    // AB#895: a Razor source (TestEditRules.IsRazor). The C# of its code blocks reaches the
    // generated sources, where a directive also starts after a markup-to-code transition in the
    // middle of a line, so every #line / #pragma checksum in its text counts, wherever it stands;
    // nothing else is read from it (the assembly check sees the hooks its code compiles to).
    internal static SourceFacts MarkupFacts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var key = "markup:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return Memo.TryGetValue(key, out var facts)
            ? facts
            : Memo.GetOrAdd(key, new SourceFacts([], [], [], [], [], [], [.. MarkupSourceMap.Matches(text).Select(m => Collapse(m.Value))]));
    }

    // The facts of the file at fullPath (markup: a Razor source). trustStamp (dispatch only): a
    // file with the size and write time it had when last read is not read again. Grading passes
    // false and reads every file, as test code can write a file and set its write time back.
    internal static SourceFacts FactsOfFile(string fullPath, bool trustStamp, bool markup = false)
    {
        var info = new FileInfo(fullPath);
        var (length, written) = (info.Length, info.LastWriteTimeUtc);
        if (trustStamp && Files.TryGetValue(fullPath, out var stamp) && stamp.Length == length && stamp.WrittenUtc == written)
        {
            return stamp.Facts;
        }

        Interlocked.Increment(ref FileReads);
        var text = File.ReadAllText(fullPath);
        var facts = markup ? MarkupFacts(text) : Facts(text);
        Files[fullPath] = new FileStamp(length, written, facts);
        return facts;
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
        var types = new HashSet<string>(AssertionCanary.TestHookBaseTypes, StringComparer.Ordinal);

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
            bool IsHook(string name) => types.Contains(name) || attributes.Contains(Strip(name));
            counts[path] =
                facts.AttributeUses.Count(u => Resolve(u, local, global, asAttribute: true).Any(IsHook))
                + facts.BaseTypeUses.Count(u => Resolve(u, local, global, asAttribute: false).Any(n => types.Contains(n) || (n.EndsWith(AttributeSuffix, StringComparison.Ordinal) && attributes.Contains(Strip(n)))))
                + facts.InactiveUses.Count(u => Resolve(u, local, global, asAttribute: true).Any(IsHook));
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

        // Disabled text one region at a time; skipped tokens come one per trivia, so they are
        // joined to keep a name next to the '[' or ':' before it.
        var inactive = new List<NameRef>();
        var trivia = root.DescendantTrivia().ToList();
        var texts = trivia.Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)).Select(t => t.ToFullString()).ToList();
        var skipped = string.Join('\n', trivia.Where(t => t.IsKind(SyntaxKind.SkippedTokensTrivia)).Select(t => t.ToFullString()));
        if (skipped.Length > 0)
        {
            texts.Add(skipped);
        }
        foreach (var inactiveText in texts)
        {
            Declarations(SyntaxFactory.ParseCompilationUnit(inactiveText, options: ParseOptions), globalAliases, localAliases, derived);
            var previous = SyntaxKind.None;
            foreach (var token in SyntaxFactory.ParseTokens(inactiveText, options: ParseOptions))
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
            inactive,
            SourceMaps(root, texts));
    }

    // AB#891: the directives that change which file, line or checksum the compiler records for the
    // code after them (#line other than default / hidden, #line spans, #pragma checksum), each as
    // written with its whitespace collapsed: active ones from the syntax tree, and any in a region
    // this parse leaves inactive (its symbols are not the build's), read from the line.
    private static List<string> SourceMaps(CompilationUnitSyntax root, IEnumerable<string> inactiveTexts)
    {
        var maps = new List<string>();
        foreach (var directive in root.DescendantTrivia().Select(t => t.GetStructure()).OfType<DirectiveTriviaSyntax>())
        {
            if (directive is LineDirectiveTriviaSyntax line && !line.Line.IsKind(SyntaxKind.DefaultKeyword) && !line.Line.IsKind(SyntaxKind.HiddenKeyword)
                || directive is LineSpanDirectiveTriviaSyntax or PragmaChecksumDirectiveTriviaSyntax)
            {
                maps.Add(Collapse(directive.ToString()));
            }
        }
        foreach (var text in inactiveTexts)
        {
            maps.AddRange(text.Split('\n').Where(l => InactiveSourceMap.IsMatch(l)).Select(Collapse));
        }
        return maps;
    }

    private static string Collapse(string text) => Whitespace.Replace(text.Trim(), " ");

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
    // what an alias of that name targets, followed until no new name appears (a set bounded by
    // the aliases in scope, so a chain of any length ends). Wider than the compiler, never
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
        while (frontier.Count > 0)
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
