using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Persistence;

// IDiffSnapshotter implementation that derives a DiffSnapshot from the
// edit_file actions in an ExecutionLedger. Last-write-wins per path —
// successive edits to the same file collapse to one DiffEntry whose
// BeforeHash is the FIRST oldContent seen and AfterHash is the LAST
// newContent seen.
public sealed class LedgerDiffSnapshotter : IDiffSnapshotter
{
    public DiffSnapshot Compute(Ulid runId, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);

        var perPath = new Dictionary<string, (string FirstOld, string LastNew)>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var entry in ledger)
        {
            if (entry.ChosenAction.Kind != ActionKind.EditFile) { continue; }
            if (entry.ActualResult.Status != ActionResultStatus.Ok) { continue; }

            var path = TryGetString(entry.ChosenAction.Input, "path");
            if (path is null) { continue; }
            var oldContent = TryGetString(entry.ChosenAction.Input, "oldContent") ?? string.Empty;
            var newContent = TryGetString(entry.ChosenAction.Input, "newContent") ?? string.Empty;

            if (perPath.TryGetValue(path, out var existing))
            {
                perPath[path] = (existing.FirstOld, newContent);
            }
            else
            {
                perPath[path] = (oldContent, newContent);
                order.Add(path);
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
}
