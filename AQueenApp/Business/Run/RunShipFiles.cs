using System.Text.Json;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.App.Business.Run
{
    // ADR-0025 Ship: one file the run touched, from its own records. Path is the folder-relative
    // path with '/' separators. Before is the compensation log's first before-image (null when
    // the file did not exist). EndSha256 is the content the run left: the hash its last
    // successful write reported, or the before-image's when no write to it succeeded; null
    // means "absent". EndKnown is false when a write succeeded but reported no hash, so the
    // end state cannot be checked. Changed is false when the run left the file as it found it.
    internal sealed record RunShipFile(string Path, byte[] Before, string EndSha256, bool EndKnown, bool Changed)
    {
        public bool Created => Before is null;
    }

    internal static class RunShipFiles
    {
        // Every contained path in the compensation log, in first-touch order. The ledger is read
        // verified, so a tampered ledger throws LedgerChainVerificationException.
        public static async Task<IReadOnlyList<RunShipFile>> ReadAsync(RunStore runStore, Ulid runId, string workingDir, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(runStore);
            var compensation = await runStore.ReadCompensationLogAsync(runId, ct).ConfigureAwait(false);
            if (compensation.Count == 0)
            {
                return [];
            }

            var ledger = await runStore.ReadLedgerAsync(runId, ct).ConfigureAwait(false);
            var lastWrite = LastWrites(ledger);

            var seen = new HashSet<string>(LedgerDiffSnapshotter.PathKeyComparer);
            var files = new List<RunShipFile>();
            foreach (var entry in compensation)
            {
                if (string.IsNullOrEmpty(entry.FilePath))
                {
                    continue;
                }

                var key = LedgerDiffSnapshotter.NormalizePathKey(entry.FilePath);
                if (key.Length == 0 || !seen.Add(key) || !FileEditing.TryEnsureContained(workingDir, entry.FilePath, out _, out _))
                {
                    continue;
                }

                var before = entry.ExistedBefore
                    ? entry.PriorContentBase64 is null ? [] : Convert.FromBase64String(entry.PriorContentBase64)
                    : null;
                var beforeSha = before is null ? null : FileEditing.ContentSha256(before);
                if (!lastWrite.TryGetValue(key, out var written))
                {
                    files.Add(new RunShipFile(key, before, beforeSha, EndKnown: true, Changed: false));
                    continue;
                }

                var changed = written is null || !string.Equals(beforeSha, written, StringComparison.Ordinal);
                files.Add(new RunShipFile(key, before, written, EndKnown: written is not null, changed));
            }

            return files;
        }

        // The hash each path's last successful write reported; a null value is a write
        // with no reported hash.
        private static Dictionary<string, string> LastWrites(IReadOnlyList<ExecutionLedgerEntry> ledger)
        {
            var writes = new Dictionary<string, string>(LedgerDiffSnapshotter.PathKeyComparer);
            foreach (var entry in ControlPlaneLedger.ExecutionSteps(ledger))
            {
                if (entry.ActualResult.Status != ActionResultStatus.Ok
                    || entry.ChosenAction.Kind is not (ActionKind.EditFile or ActionKind.ReplaceInFile)
                    || entry.ChosenAction.Input.ValueKind != JsonValueKind.Object
                    || !entry.ChosenAction.Input.TryGetProperty("path", out var path)
                    || path.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var output = entry.ActualResult.Output;
                var sha = output.ValueKind == JsonValueKind.Object
                    && output.TryGetProperty("sha256", out var reported)
                    && reported.ValueKind == JsonValueKind.String
                        ? reported.GetString()
                        : null;
                writes[LedgerDiffSnapshotter.NormalizePathKey(path.GetString())] = sha;
            }

            return writes;
        }

        // The current content's hash, or null when the file is absent.
        public static async Task<string> CurrentSha256Async(string workingDir, RunShipFile file, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(file);
            if (!FileEditing.TryEnsureContained(workingDir, file.Path, out var fullPath, out _) || !File.Exists(fullPath))
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            return FileEditing.ContentSha256(bytes);
        }
    }
}
