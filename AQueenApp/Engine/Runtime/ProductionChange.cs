using System.Text;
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
// changed C# file counts only when its syntax differs from the run-start one ignoring trivia
// (comments, whitespace, directives), or when its run-start content cannot be read back from the
// log (then the change is counted, not failed). A created C# file counts when it declares a type or
// member; a deleted one counts. Links never count.
internal static class ProductionChange
{
    internal const string NoChange = "No production file changed, so nothing was cleaned up.";

    private const string LinkHashPrefix = "link:";

    private static readonly string[] SourceExtensions = [".cs", ".fs", ".vb", ".razor", ".cshtml"];

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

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
            && !GlobMatcher.Matches(path, testGlob)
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
        if (what == "deleted" || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var end = ReadText(workingDir, path);
        if (end is null)
        {
            return false;
        }
        var endTree = CSharpSyntaxTree.ParseText(end, ParseOptions);
        if (what == "created")
        {
            return endTree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>().Any();
        }

        var start = RunStartTree.VerifiedBeforeImage(agentWrites, path, startHash);
        return start is null || !SyntaxFactory.AreEquivalent(CSharpSyntaxTree.ParseText(Decode(start), ParseOptions), endTree, topLevel: false);
    }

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
