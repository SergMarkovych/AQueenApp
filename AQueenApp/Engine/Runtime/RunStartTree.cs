using System.Security.Cryptography;
using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.Runtime;

// The run-start tree rebuilt on the host (AB#875, the feature proof's red copy; AB#863, the
// reference suite's expected test ids), from the step-0 manifest of every file's run-start hash
// and the compensation log. A file the end state still holds unchanged is copied; one the run
// changed or deleted is put back from its first before-image, and only when that image hashes to
// the manifest's entry, so a file changed outside the log makes the copy unavailable. Files not
// in the manifest are left out unless the caller keeps them.
internal static class RunStartTree
{
    // The step-0 journal kind of the manifest.
    internal const string ManifestKind = "run-start-files";

    // AB#863: the manifest a run journaled at step 0, null when it recorded none.
    public static IReadOnlyDictionary<string, string> ManifestOf(IReadOnlyList<ActivityJournalEntry> journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var entry = journal.LastOrDefault(e => e is not null && e.StepNumber == 0 && string.Equals(e.Kind, ManifestKind, StringComparison.Ordinal));
        return entry is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(entry.ResultJson, AQueenJson.Options);
    }

    // AB#913: how the end state holds path against the run-start manifest: null when it holds it
    // unchanged, otherwise "created", "changed" or "deleted". The feature proof's change reading and
    // the "Clean up code" production-change check share it.
    public static string ChangeOf(FileBaseline manifest, FileBaseline now, string path)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(now);
        var had = manifest.Hashes.TryGetValue(path, out var startHash);
        var has = now.Hashes.TryGetValue(path, out var endHash);
        if (had && has && string.Equals(startHash, endHash, StringComparison.Ordinal))
        {
            return null;
        }
        return !had ? "created" : has ? "changed" : "deleted";
    }

    // AB#913: every path the end state holds differently from the run-start manifest, in ordinal order.
    public static IEnumerable<(string Path, string What)> Changes(FileBaseline manifest, FileBaseline now)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(now);
        return manifest.Hashes.Keys
            .Union(now.Hashes.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(path => (Path: path, What: ChangeOf(manifest, now, path)))
            .Where(change => change.What is not null);
    }

    // The first compensation-log entry of each path, by normalized path key.
    public static async Task<Dictionary<string, CompensationEntry>> FirstLoggedAsync(RunStore runStore, Ulid runId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        return FirstLogged(await runStore.ReadCompensationLogAsync(runId, ct).ConfigureAwait(false));
    }

    // The first entry of each path in a compensation log, by normalized path key.
    public static Dictionary<string, CompensationEntry> FirstLogged(IEnumerable<CompensationEntry> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var first = new Dictionary<string, CompensationEntry>(LedgerDiffSnapshotter.PathKeyComparer);
        foreach (var entry in log.Where(e => !string.IsNullOrEmpty(e.FilePath)))
        {
            var key = LedgerDiffSnapshotter.NormalizePathKey(entry.FilePath);
            if (key.Length > 0)
            {
                first.TryAdd(key, entry);
            }
        }
        return first;
    }

    // keep: the paths (as WorkingTree lists them) copied from the end state: the manifest's, plus
    // any the caller adds. Each manifest file the end state does not hold as recorded is put back.
    public static async Task<(HostTreeCopy Copy, string Failure)> CopyAsync(
        string workingDir,
        string prefix,
        FileBaseline manifest,
        FileBaseline now,
        IReadOnlyDictionary<string, CompensationEntry> firstLogged,
        Func<string, bool> keep,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(firstLogged);
        ArgumentNullException.ThrowIfNull(keep);
        var restore = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, hash) in manifest.Hashes.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (now.Hashes.TryGetValue(path, out var current) && string.Equals(current, hash, StringComparison.Ordinal))
            {
                continue;
            }

            var before = VerifiedBeforeImage(firstLogged, path, hash);
            if (before is null)
            {
                return (null, NotUndoable(path));
            }

            restore[path] = before;
        }

        var copy = HostTreeCopy.Create(workingDir, prefix, path => !keep(path), out var failure);
        if (copy is null)
        {
            return (null, "the code from before the change could not be copied: " + failure);
        }

        var written = await WriteIntoAsync(copy, restore.Select(e => (e.Key, e.Value)), ct).ConfigureAwait(false);
        return written is null ? (copy, null) : (null, "the code from before the change could not be put back" + written);
    }

    internal static string NotUndoable(string path)
        => $"'{path}' changed in a way the task's records cannot undo (it is not as it was at the start), so the code from before the change cannot be rebuilt";

    // The first before-image the compensation log holds for path when it hashes to the manifest's
    // entry; null otherwise (no image, the file did not exist then, unreadable, or different).
    public static byte[] VerifiedBeforeImage(IReadOnlyDictionary<string, CompensationEntry> firstLogged, string path, string hash)
    {
        ArgumentNullException.ThrowIfNull(firstLogged);
        if (!firstLogged.TryGetValue(path, out var logged) || !logged.ExistedBefore)
        {
            return null;
        }

        byte[] before;
        try
        {
            before = logged.PriorContentBase64 is null ? [] : Convert.FromBase64String(logged.PriorContentBase64);
        }
        catch (FormatException)
        {
            return null;
        }

        return string.Equals(Convert.ToHexString(SHA256.HashData(before)), hash, StringComparison.Ordinal) ? before : null;
    }

    // Writes each file into the copy; null when all were written, else why not (the copy is
    // disposed then).
    public static async Task<string> WriteIntoAsync(HostTreeCopy copy, IEnumerable<(string Path, byte[] Bytes)> files, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(copy);
        ArgumentNullException.ThrowIfNull(files);
        try
        {
            foreach (var (path, bytes) in files)
            {
                if (!FileEditing.TryEnsureContained(copy.Tree, path, out var target, out _))
                {
                    copy.Dispose();
                    return $" ('{path}' is outside the folder)";
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                await File.WriteAllBytesAsync(target, bytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            copy.Dispose();
            return ": " + ex.Message;
        }

        return null;
    }
}
