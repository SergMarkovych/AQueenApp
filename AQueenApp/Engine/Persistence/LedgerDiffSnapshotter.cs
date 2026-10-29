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
// before-image seen and AfterContent the LAST after-image seen. Paths are
// grouped by a normalized key (separators, "." segments, and case on Windows)
// so aliases of one file share state; DiffEntry.Path keeps the first spelling.
//
// edit_file and create_file carry whole-file content in their input. replace_in_file carries
// only a snippet, so it is replayed (with the handler's own find/replace) on
// top of the last content known to be on disk for that path: a complete
// read_file output, an edit_file write, or an earlier replayed replace. A
// replace with no known base, or whose replay disagrees with what the handler
// reported writing, is skipped and invalidates the base until a new one appears.
// A skipped replace still changed the file, so it also marks the path stale:
// an entry still stale at the end is dropped rather than reporting an
// AfterContent that is no longer what is on disk — a missing entry is preferred
// over a fabricated one.
public sealed class LedgerDiffSnapshotter : IDiffSnapshotter
{
    internal static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public DiffSnapshot Compute(Ulid runId, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);

        var perPath = new Dictionary<string, (string Path, string FirstOld, string LastNew)>(PathKeyComparer);
        var order = new List<string>();
        var knownContent = new Dictionary<string, string>(PathKeyComparer);
        var stale = new HashSet<string>(PathKeyComparer);

        foreach (var entry in ledger)
        {
            if (entry.ActualResult.Status != ActionResultStatus.Ok) { continue; }

            var input = entry.ChosenAction.Input;
            var output = entry.ActualResult.Output;
            var path = TryGetString(input, "path");
            if (path is null) { continue; }
            var key = NormalizePathKey(path);

            switch (entry.ChosenAction.Kind)
            {
                case ActionKind.ReadFile:
                    SetKnown(knownContent, key, CompleteReadContent(input, output));
                    break;

                case ActionKind.EditFile:
                    {
                        var oldContent = TryGetString(input, "oldContent") ?? string.Empty;
                        var newContent = TryGetString(input, "newContent") ?? string.Empty;
                        Record(perPath, order, stale, key, path, oldContent, newContent);
                        SetKnown(knownContent, key, WrittenEditContent(knownContent, key, oldContent, newContent, output));
                        break;
                    }

                // AB#867: the file did not exist, so it is Added from an empty before-image.
                // The created content is checked against the handler's reported hash, and
                // a mismatch drops the entry rather than reporting content not on disk.
                case ActionKind.CreateFile:
                    {
                        var content = TryGetString(input, "content");
                        if (content is null || !MatchesWritten(output, content))
                        {
                            knownContent.Remove(key);
                            stale.Add(key);
                            break;
                        }
                        Record(perPath, order, stale, key, path, string.Empty, content);
                        knownContent[key] = content;
                        break;
                    }

                case ActionKind.ReplaceInFile:
                    {
                        var after = knownContent.TryGetValue(key, out var before)
                            ? ReplayReplace(before, input, output)
                            : null;
                        if (after is null)
                        {
                            knownContent.Remove(key);
                            stale.Add(key);
                            break;
                        }
                        Record(perPath, order, stale, key, path, before, after);
                        knownContent[key] = after;
                        break;
                    }
            }
        }

        var entries = new List<DiffEntry>(order.Count);
        foreach (var key in order)
        {
            if (stale.Contains(key)) { continue; }

            var (path, firstOld, lastNew) = perPath[key];
            // A write later reverted leaves no net change; reporting it as Modified with
            // identical images reads as a change that is "missing" from the diff.
            if (string.Equals(firstOld, lastNew, StringComparison.Ordinal)) { continue; }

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

    // A successful write (edit_file's whole-file content or a verified replay)
    // re-establishes the after-image, so it clears the stale mark.
    private static void Record(
        Dictionary<string, (string Path, string FirstOld, string LastNew)> perPath,
        List<string> order,
        HashSet<string> stale,
        string key,
        string path,
        string before,
        string after)
    {
        stale.Remove(key);
        if (perPath.TryGetValue(key, out var existing))
        {
            perPath[key] = (existing.Path, existing.FirstOld, after);
        }
        else
        {
            perPath[key] = (path, before, after);
            order.Add(key);
        }
    }

    // Only lexical aliases are folded; ".." never reaches here because the
    // dispatcher rejects traversal before a handler runs.
    internal static string NormalizePathKey(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (!string.Equals(segment, ".", StringComparison.Ordinal))
            {
                kept.Add(segment);
            }
        }
        return string.Join('/', kept);
    }

    private static void SetKnown(Dictionary<string, string> knownContent, string key, string? content)
    {
        if (content is null)
        {
            knownContent.Remove(key);
        }
        else
        {
            knownContent[key] = content;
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
    // disk, so a known base is preferred as the formatting source; the handler's
    // sha256 confirms the result.
    private static string? WrittenEditContent(
        Dictionary<string, string> knownContent,
        string key,
        string oldContent,
        string newContent,
        JsonElement output)
    {
        var formatSource = oldContent;
        if (knownContent.TryGetValue(key, out var known)
            && string.Equals(FileEditing.Canonicalize(known), FileEditing.Canonicalize(oldContent), StringComparison.Ordinal))
        {
            formatSource = known;
        }

        var written = FileEditing.ReapplyFormatting(formatSource, newContent);
        return MatchesWritten(output, written) ? written : null;
    }

    private static string? ReplayReplace(string before, JsonElement input, JsonElement output)
    {
        var oldString = TryGetString(input, "oldString");
        var newString = TryGetString(input, "newString");
        if (oldString is null || newString is null) { return null; }

        var replace = FileEditing.ReplaceExactlyOnce(before, oldString, newString);
        if (replace.MatchCount != 1 || replace.Content is null) { return null; }
        if (string.Equals(replace.Content, before, StringComparison.Ordinal)) { return null; }
        return MatchesWritten(output, replace.Content) ? replace.Content : null;
    }

    // A same-length change made outside the ledger between the base and the write
    // passes a byte-count check, so a reported hash is authoritative. Outputs
    // recorded before handlers reported sha256 (replayed from the journal on resume)
    // fall back to the byte count.
    private static bool MatchesWritten(JsonElement output, string content)
    {
        if (output.ValueKind == JsonValueKind.Object && output.TryGetProperty("sha256", out _))
        {
            return TryGetString(output, "sha256") is { } sha256
                && string.Equals(sha256, FileEditing.ContentSha256(Encoding.UTF8.GetBytes(content)), StringComparison.Ordinal);
        }
        return TryGetInt32(output, "bytesWritten") == Encoding.UTF8.GetByteCount(content);
    }

    private static DiffStatus ClassifyStatus(string before, string after)
    {
        var beforeEmpty = string.IsNullOrEmpty(before);
        var afterEmpty = string.IsNullOrEmpty(after);
        if (beforeEmpty && !afterEmpty) { return DiffStatus.Added; }
        if (!beforeEmpty && afterEmpty) { return DiffStatus.Deleted; }
        return DiffStatus.Modified;
    }

    internal static string HashContent(string content)
    {
        if (string.IsNullOrEmpty(content)) { return string.Empty; }
        return FileEditing.ContentSha256(Encoding.UTF8.GetBytes(content));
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
