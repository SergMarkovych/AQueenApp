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
    //
    // KnownStates: every content the run itself left this file in at some point: the end state
    // and each before-image the log holds for it (Absent for "no file"). A reverse replay
    // passes through these states only, so a content outside them is someone else's edit.
    internal sealed record RunShipFile(string Path, byte[] Before, string EndSha256, bool EndKnown, bool Changed, IReadOnlySet<string> KnownStates)
    {
        public const string Absent = "";

        public bool Created => Before is null;

        public bool IsKnownState(string currentSha256) => KnownStates.Contains(currentSha256 ?? Absent);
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

            // AB#888: with a signer, the only ledger the chain check lets through unsigned is one
            // with no signed line at all, and anyone can write that one: its writes are not trusted.
            if (runStore.HasLedgerSigner && ledger.Any(e => e.EntryHmac is null))
            {
                throw new LedgerChainVerificationException($"Ledger of run {runId.Value} has unsigned entries; its writes are not trusted.");
            }

            var lastWrite = LastWrites(ledger);

            var order = new List<string>();
            var firstBefore = new Dictionary<string, byte[]>(LedgerDiffSnapshotter.PathKeyComparer);
            var states = new Dictionary<string, HashSet<string>>(LedgerDiffSnapshotter.PathKeyComparer);
            foreach (var entry in compensation)
            {
                if (string.IsNullOrEmpty(entry.FilePath))
                {
                    continue;
                }

                var key = LedgerDiffSnapshotter.NormalizePathKey(entry.FilePath);
                if (key.Length == 0 || !FileEditing.TryEnsureContained(workingDir, entry.FilePath, out _, out _))
                {
                    continue;
                }

                var before = entry.ExistedBefore
                    ? entry.PriorContentBase64 is null ? [] : Convert.FromBase64String(entry.PriorContentBase64)
                    : null;
                if (!states.TryGetValue(key, out var known))
                {
                    known = new HashSet<string>(StringComparer.Ordinal);
                    states[key] = known;
                    firstBefore[key] = before;
                    order.Add(key);
                }

                known.Add(before is null ? RunShipFile.Absent : FileEditing.ContentSha256(before));
            }

            var files = new List<RunShipFile>(order.Count);
            foreach (var key in order)
            {
                var before = firstBefore[key];
                var beforeSha = before is null ? null : FileEditing.ContentSha256(before);
                var known = states[key];
                if (!lastWrite.TryGetValue(key, out var written))
                {
                    files.Add(new RunShipFile(key, before, beforeSha, EndKnown: true, Changed: false, known));
                    continue;
                }

                if (written is not null)
                {
                    known.Add(written);
                }

                var changed = written is null || !string.Equals(beforeSha, written, StringComparison.Ordinal);
                files.Add(new RunShipFile(key, before, written, EndKnown: written is not null, changed, known));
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
                    || entry.ChosenAction.Kind is not (ActionKind.EditFile or ActionKind.ReplaceInFile or ActionKind.CreateFile)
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
