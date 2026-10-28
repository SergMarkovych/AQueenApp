using AQueen.App.Engine.Persistence;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Ants.Ide;

// AB#529 saga compensation: restores files to their before-image after a failure
// trigger. Reads the durable compensation log (survives a process kill) and
// replays it in REVERSE order. For each entry: ExistedBefore -> rewrite the
// captured raw before-image bytes; else -> delete the file if it is present.
// Naturally idempotent — rewriting identical bytes and deleting an absent file
// are both no-ops — so calling RollbackAsync twice yields the same final state.
public sealed class Compensator : ICompensator
{
    private readonly RunStore _runStore;

    public Compensator(RunStore runStore)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        _runStore = runStore;
    }

    public async Task RollbackAsync(Ulid runId, string workingDir, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(workingDir);

        var log = await _runStore.ReadCompensationLogAsync(runId, ct).ConfigureAwait(false);

        for (var i = log.Count - 1; i >= 0; i--)
        {
            var entry = log[i];

            if (!FileEditing.TryEnsureContained(workingDir, entry.FilePath, out var fullPath, out _))
            {
                continue;
            }

            if (entry.ExistedBefore)
            {
                var bytes = entry.PriorContentBase64 is null
                    ? Array.Empty<byte>()
                    : Convert.FromBase64String(entry.PriorContentBase64);
                var dir = Path.GetDirectoryName(fullPath);
                if (dir != null)
                {
                    Directory.CreateDirectory(dir);
                }

                var tmp = Path.Combine(
                    Path.GetDirectoryName(fullPath)!,
                    $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.comp.tmp");
                await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
                File.Move(tmp, fullPath, overwrite: true);
            }
            else if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            RemoveCreatedDirectories(workingDir, entry.CreatedDirectories);
        }
    }

    // AB#867: the directories the snapshot found missing (so the action created them),
    // deepest first. Each is removed only while it is empty and inside the working dir;
    // one that now holds anything, or existed before, is never in the list or is kept.
    private static void RemoveCreatedDirectories(string workingDir, IReadOnlyList<string>? createdDirectories)
    {
        if (createdDirectories is null)
        {
            return;
        }

        foreach (var relative in createdDirectories)
        {
            if (string.IsNullOrEmpty(relative)
                || !FileEditing.TryEnsureContained(workingDir, relative, out var fullDir, out _)
                || !Directory.Exists(fullDir)
                || Directory.EnumerateFileSystemEntries(fullDir).Any())
            {
                continue;
            }

            try
            {
                Directory.Delete(fullDir, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
