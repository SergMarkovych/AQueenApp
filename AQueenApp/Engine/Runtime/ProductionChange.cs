using System.Text;
using System.Text.RegularExpressions;
using AQueen.Types.Contracts;
using AQueen.Types.Ledger;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 D2 (AB#913): the "Clean up code" proof that the run changed code. A path counts when
// (a) an agent write tool touched it (the run's compensation log holds it), (b) it lies outside the
// frozen tests and build configuration (the check's TestGlob, TestEditRules.IsFrozenBuildConfig),
// (c) it is a source file, and (d) it differs from the run-start manifest (RunStartTree.Changes). A
// changed C# file counts only when its syntax differs from the run-start one ignoring comments and
// whitespace, or its preprocessor directives or #if-disabled code differ (whitespace collapsed), or
// when its run-start content cannot be read back from the log (then the change is counted, not
// failed). A created C# file counts when it declares a type or member; a deleted one counts. A
// .razor / .cshtml file counts when its text differs with whitespace runs collapsed. An F# or VB
// file counts only in a repo whose run-start manifest holds a project of that language, and never
// when created. Links never count. The proof is syntactic, not semantic.
internal static class ProductionChange
{
    internal const string NoChange = "No production file changed, so nothing was cleaned up.";

    private const string LinkHashPrefix = "link:";

    private static readonly string[] SourceExtensions = [".cs", ".fs", ".vb", ".razor", ".cshtml"];

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);

    // Null when the run shows a production change; otherwise why not, in plain words.
    public static string Failure(ProductionChangedCheck check, IReadOnlyDictionary<string, string> runStartFiles, IReadOnlyDictionary<string, CompensationEntry> agentWrites, string workingDir)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (string.IsNullOrWhiteSpace(check.TestGlob))
        {
            return "the check names no test folder";
        }
        if (runStartFiles is null)
        {
            return "the task did not record its files at the start, so a change to them cannot be shown";
        }
        if (agentWrites is null)
        {
            return "the task's record of its own edits is not available, so a change by it cannot be shown";
        }

        var manifest = FileBaseline.FromHashes(runStartFiles);
        var now = FileBaseline.Capture(workingDir, _ => true);
        if (manifest.IsOverEntryLimit || now.IsOverEntryLimit)
        {
            return "the folder has too many files to tell which ones changed";
        }

        foreach (var (path, what) in RunStartTree.Changes(manifest, now))
        {
            if (agentWrites.ContainsKey(path) && IsProductionSource(check.TestGlob, path) && ChangesCode(path, what, manifest, now, agentWrites, workingDir))
            {
                return null;
            }
        }
        return NoChange;
    }

    internal static bool IsProductionSource(string testGlob, string path)
        => SourceExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            && !GlobMatcher.Matches(path, testGlob, anyDepthNames: true)
            && !TestEditRules.IsUnderRoots(testGlob, path)
            && !TestEditRules.IsFrozenBuildConfig(path);

    private static bool ChangesCode(
        string path,
        string what,
        FileBaseline manifest,
        FileBaseline now,
        IReadOnlyDictionary<string, CompensationEntry> agentWrites,
        string workingDir)
    {
        manifest.Hashes.TryGetValue(path, out var startHash);
        now.Hashes.TryGetValue(path, out var endHash);
        if ((startHash?.StartsWith(LinkHashPrefix, StringComparison.Ordinal) ?? false) || (endHash?.StartsWith(LinkHashPrefix, StringComparison.Ordinal) ?? false))
        {
            return false;
        }
        if (Is(path, ".fs") || Is(path, ".vb"))
        {
            var project = Is(path, ".fs") ? ".fsproj" : ".vbproj";
            return what != "created" && manifest.Hashes.Keys.Any(key => Is(key, project));
        }
        if (what == "deleted")
        {
            return true;
        }

        var end = ReadText(workingDir, path);
        if (end is null)
        {
            return false;
        }
        var start = what == "created" ? null : RunStartTree.VerifiedBeforeImage(agentWrites, path, startHash);
        if (what != "created" && start is null)
        {
            return true;
        }
        if (!Is(path, ".cs"))
        {
            return !string.Equals(Collapsed(start is null ? string.Empty : Decode(start)), Collapsed(end), StringComparison.Ordinal);
        }

        var endTree = CSharpSyntaxTree.ParseText(end, ParseOptions);
        if (start is null)
        {
            return endTree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>()
                .Any(member => member is not (BaseNamespaceDeclarationSyntax or GlobalStatementSyntax or IncompleteMemberSyntax));
        }

        var startTree = CSharpSyntaxTree.ParseText(Decode(start), ParseOptions);
        return !SyntaxFactory.AreEquivalent(startTree, endTree, topLevel: false)
            || !string.Equals(DirectivesAndDisabledCode(startTree), DirectivesAndDisabledCode(endTree), StringComparison.Ordinal);
    }

    // The preprocessor directives and the code they disable (trivia AreEquivalent does not compare).
    private static string DirectivesAndDisabledCode(SyntaxTree tree)
        => Collapsed(string.Concat(tree.GetRoot().DescendantTrivia(descendIntoTrivia: true)
            .Where(trivia => trivia.IsDirective || trivia.IsKind(SyntaxKind.DisabledTextTrivia))
            .Select(trivia => trivia.ToFullString())));

    private static string Collapsed(string text) => WhitespaceRun.Replace(text, " ").Trim();

    private static bool Is(string path, string extension) => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    private static string ReadText(string workingDir, string path)
    {
        try
        {
            return Decode(File.ReadAllBytes(Path.Combine(workingDir, path)));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
