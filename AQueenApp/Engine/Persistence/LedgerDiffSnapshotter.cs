using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Persistence;

// IDiffSnapshotter implementation that derives a DiffSnapshot from the
// successful file mutations in an ExecutionLedger. Successive writes to the
// same path collapse to one DiffEntry whose BeforeContent is the FIRST
// before-image seen and AfterContent the LAST after-image seen.
//
// edit_file carries whole-file content in its input. replace_in_file carries
// only a snippet, so it is replayed (with the handler's own find/replace) on
// top of the last content known to be on disk for that path: a complete
// read_file output, an edit_file write, or an earlier replayed replace. A
// replace with no known base, or whose replay disagrees with what the handler
// reported writing, is skipped and invalidates the base until a new one appears
// — a missing entry is preferred over a fabricated one.
public sealed class LedgerDiffSnapshotter : IDiffSnapshotter
{
    public DiffSnapshot Compute(Ulid runId, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);

        var perPath = new Dictionary<string, (string FirstOld, string LastNew)>(StringComparer.Ordinal);
        var order = new List<string>();
        var knownContent = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var entry in ledger)
        {
            if (entry.ActualResult.Status != ActionResultStatus.Ok) { continue; }

            var input = entry.ChosenAction.Input;
            var output = entry.ActualResult.Output;
            var path = TryGetString(input, "path");
            if (path is null) { continue; }

            switch (entry.ChosenAction.Kind)
            {
                case ActionKind.ReadFile:
                    SetKnown(knownContent, path, CompleteReadContent(input, output));
                    break;

                case ActionKind.EditFile:
                    {
                        var oldContent = TryGetString(input, "oldContent") ?? string.Empty;
                        var newContent = TryGetString(input, "newContent") ?? string.Empty;
                        Record(perPath, order, path, oldContent, newContent);
                        SetKnown(knownContent, path, WrittenEditContent(knownContent, path, oldContent, newContent, output));
                        break;
                    }

                case ActionKind.ReplaceInFile:
                    {
                        if (!knownContent.TryGetValue(path, out var before)) { break; }
                        var after = ReplayReplace(before, input, output);
                        if (after is null)
                        {
                            knownContent.Remove(path);
                            break;
                        }
                        Record(perPath, order, path, before, after);
                        knownContent[path] = after;
                        break;
                    }
            }
        }

        var entries = new List<DiffEntry>(order.Count);
        foreach (var path in order)
        {
            var (firstOld, lastNew) = perPath[path];
            var status = ClassifyStatus(firstOld, lastNew);
            entries.Add(new DiffEntry(
                Path: path,
                Status: status,
                BeforeHash: HashContent(firstOld),
                AfterHash: HashContent(lastNew),
                BeforeContent: firstOld,
                AfterContent: lastNew));
        }

        return new DiffSnapshot(runId, entries, Truncated: false);
    }

    private static void Record(
        Dictionary<string, (string FirstOld, string LastNew)> perPath,
        List<string> order,
        string path,
        string before,
        string after)
    {
        if (perPath.TryGetValue(path, out var existing))
        {
            perPath[path] = (existing.FirstOld, after);
        }
        else
        {
            perPath[path] = (before, after);
            order.Add(path);
        }
    }

    private static void SetKnown(Dictionary<string, string> knownContent, string path, string? content)
    {
        if (content is null)
        {
            knownContent.Remove(path);
        }
        else
        {
            knownContent[path] = content;
        }
    }

    // Only an unqualified whole-file read is a usable base: any input beyond
    // "path" (a range/limit), a truncation flag, or a content length that
    // disagrees with bytesRead marks the read as partial.
    private static string? CompleteReadContent(JsonElement input, JsonElement output)
    {
        foreach (var property in input.EnumerateObject())
        {
            if (!string.Equals(property.Name, "path", StringComparison.Ordinal)) { return null; }
        }

        var content = TryGetString(output, "content");
        if (content is null) { return null; }
        if (output.TryGetProperty("truncated", out var truncated) && truncated.ValueKind != JsonValueKind.False) { return null; }
        if (TryGetInt32(output, "bytesRead") != content.Length) { return null; }
        return content;
    }

    // Reconstructs what EditFileHandler wrote: newContent re-shaped to the
    // on-disk formatting. The CAS only guarantees oldContent canonically equals
    // disk, so a known base is preferred as the formatting source; bytesWritten
    // confirms the result.
    private static string? WrittenEditContent(
        Dictionary<string, string> knownContent,
        string path,
        string oldContent,
        string newContent,
        JsonElement output)
    {
        var formatSource = oldContent;
        if (knownContent.TryGetValue(path, out var known)
            && string.Equals(FileEditing.Canonicalize(known), FileEditing.Canonicalize(oldContent), StringComparison.Ordinal))
        {
            formatSource = known;
        }

        var written = FileEditing.ReapplyFormatting(formatSource, newContent);
        return MatchesBytesWritten(output, written) ? written : null;
    }

    private static string? ReplayReplace(string before, JsonElement input, JsonElement output)
    {
        var oldString = TryGetString(input, "oldString");
        var newString = TryGetString(input, "newString");
        if (oldString is null || newString is null) { return null; }

        var replace = FileEditing.ReplaceExactlyOnce(before, oldString, newString);
        if (replace.MatchCount != 1 || replace.Content is null) { return null; }
        if (string.Equals(replace.Content, before, StringComparison.Ordinal)) { return null; }
        return MatchesBytesWritten(output, replace.Content) ? replace.Content : null;
    }

    private static bool MatchesBytesWritten(JsonElement output, string content)
        => TryGetInt32(output, "bytesWritten") == Encoding.UTF8.GetByteCount(content);

    private static DiffStatus ClassifyStatus(string before, string after)
    {
        var beforeEmpty = string.IsNullOrEmpty(before);
        var afterEmpty = string.IsNullOrEmpty(after);
        if (beforeEmpty && !afterEmpty) { return DiffStatus.Added; }
        if (!beforeEmpty && afterEmpty) { return DiffStatus.Deleted; }
        return DiffStatus.Modified;
    }

    private static string HashContent(string content)
    {
        if (string.IsNullOrEmpty(content)) { return string.Empty; }
        var bytes = Encoding.UTF8.GetBytes(content);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private static string? TryGetString(JsonElement input, string name)
    {
        if (input.ValueKind != JsonValueKind.Object) { return null; }
        if (input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString();
        }
        return null;
    }

    private static int? TryGetInt32(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) { return null; }
        if (element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var value))
        {
            return value;
        }
        return null;
    }
}
