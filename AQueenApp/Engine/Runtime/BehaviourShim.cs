using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D1 (AB#890): the neutralised-behaviour shim of one production C# file. A deterministic
// syntax rewrite of the run's own change, no model call: FeatureProof uses it to rebuild the end
// state without the new behaviour when the new tests do not compile on the run-start code, and
// to know which executable lines the run added or changed (the coverage half).
internal interface IBehaviourShim
{
    // runStartText: the file as the run-start manifest records it, null when the run created it.
    ShimmedFile Neutralise(string path, string runStartText, string endText);
}

// Text: endText with the body of every member the run added or changed neutralised; null when
// the file cannot be neutralised, with Unsupported saying why. ChangedLines: the 1-based lines of
// endText holding executable code inside a member the run added or changed (statements and
// expression bodies; declarations and constants hold none), filled whether or not the shim can
// be built.
internal sealed record ShimmedFile(string Text, string Unsupported, IReadOnlyList<int> ChangedLines);

// A member is matched to its run-start twin by its containing namespaces and types, its kind, name,
// arity and parameter types; it is unchanged when its tokens are (trivia and comments do not
// count). An added or changed member with a body gets a neutral one: a value-returning body
// returns default, a void one does nothing, an iterator yields nothing, an async Task / Task<T> /
// ValueTask / ValueTask<T> returns a completed task of default (the async modifier is dropped),
// out parameters are assigned default, a constructor's body is emptied. Its constructor
// initializer (": base(...)" / ": this(...)") is kept when it is the run-start one or passes only
// the constructor's own parameters. Declarations without behaviour stay as written: new fields
// and auto-properties without initializers, new constants and enum members, new types, delegates,
// using directives. What the shim cannot take the behaviour out of leaves the file unsupported:
// a changed type declaration (kind, modifiers, attributes, base types, primary-constructor
// parameters, constraints), changed generic constraints of a member, a field, property or event
// initializer the run added or changed, a changed constant or enum value, attributes on an added
// or changed member, a static constructor, a partial member, top-level statements, assembly
// attributes, by-reference returns, async iterators, a constructor initializer computing its
// arguments, #if regions (the parse cannot tell which branch the build takes) and a member
// declared twice under one name.
internal sealed class BehaviourShim : IBehaviourShim
{
    private const string Default = "default!";

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    public ShimmedFile Neutralise(string path, string runStartText, string endText)
    {
        ArgumentNullException.ThrowIfNull(endText);
        var end = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(endText, ParseOptions, path ?? string.Empty).GetRoot();
        var lines = new SortedSet<int>();
        if (end.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return new ShimmedFile(null, $"'{path}' does not parse as C#", []);
        }

        var start = runStartText is null ? null : (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(runStartText, ParseOptions).GetRoot();
        var before = Index(start);
        var after = Index(end);
        var edits = new List<TextChange>();
        string unsupported = null;
        void Refuse(string why) => unsupported ??= why;

        if (end.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.IfDirectiveTrivia)))
        {
            Refuse($"'{path}' has #if regions, and the shim cannot tell which of them the build compiles");
        }
        if (!SameTokens(start?.AttributeLists, end.AttributeLists))
        {
            Refuse($"the assembly attributes in '{path}' changed");
        }

        foreach (var (key, members) in after)
        {
            before.TryGetValue(key, out var twins);
            if (members.Count > 1 || twins is { Count: > 1 })
            {
                if (twins is null || twins.Count != members.Count || members.Where((m, i) => !SameMember(twins[i], m)).Any())
                {
                    Refuse($"{Describe(members[0])} in '{path}' is declared more than once under one name, so the shim cannot tell which one changed");
                    foreach (var member in members.Where((m, i) => twins is null || i >= twins.Count || !SameMember(twins[i], m)))
                    {
                        AddExecutableLines(member, lines);
                    }
                }
                continue;
            }

            var current = members[0];
            var twin = twins?[0];
            if (twin is not null && SameMember(twin, current))
            {
                continue;
            }

            AddExecutableLines(current, lines);
            if (Check(current, twin) is { } why)
            {
                Refuse($"{why} in '{path}'");
                continue;
            }
            var memberEdits = Neutral(current, twin, out var refusal);
            if (refusal is null)
            {
                edits.AddRange(memberEdits);
            }
            else
            {
                Refuse($"{refusal} in '{path}'");
            }
        }

        if (unsupported is not null)
        {
            return new ShimmedFile(null, unsupported, [.. lines]);
        }

        var text = SourceText.From(endText).WithChanges(edits.OrderBy(e => e.Span.Start)).ToString();
        return CSharpSyntaxTree.ParseText(text, ParseOptions).GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)
            ? new ShimmedFile(null, $"the shim of '{path}' does not parse as C#", [.. lines])
            : new ShimmedFile(text, null, [.. lines]);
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
    // declarations without a body hold none.
    private static void AddExecutableLines(MemberDeclarationSyntax member, SortedSet<int> lines)
    {
        var tree = member.SyntaxTree;
        void Add(TextSpan span)
        {
            var at = tree.GetLineSpan(span);
            for (var line = at.StartLinePosition.Line; line <= at.EndLinePosition.Line; line++)
            {
                lines.Add(line + 1);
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

    // Every member of the file by its key (see the class comment), in document order; a key
    // declared more than once holds each declaration. A type's key holds the type itself (its
    // header is compared) and its members are keyed under it.
    private static Dictionary<string, List<MemberDeclarationSyntax>> Index(CompilationUnitSyntax root)
    {
        var index = new Dictionary<string, List<MemberDeclarationSyntax>>(StringComparer.Ordinal);
        if (root is null)
        {
            return index;
        }

        void Add(string key, MemberDeclarationSyntax member)
        {
            if (!index.TryGetValue(key, out var list))
            {
                index[key] = list = [];
            }
            list.Add(member);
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
