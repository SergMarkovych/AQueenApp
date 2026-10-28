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

    public Task RollbackAsync(Ulid runId, string workingDir, CancellationToken ct)
        => ReplayAsync(runId, workingDir, mayTouch: null, ct);

    public Task RollbackGuardedAsync(Ulid runId, string workingDir, Func<string, string, bool> mayTouch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mayTouch);
        return ReplayAsync(runId, workingDir, mayTouch, ct);
    }

    // mayTouch null: the AB#529 rollback, unchanged (failures surface as they are). Set: it is
    // asked right before each rewrite or delete, and a failed replace or delete is reported
    // as CompensationBlockedException naming the file. A replace that fails never leaves its
    // .comp.tmp behind.
    private async Task ReplayAsync(Ulid runId, string workingDir, Func<string, string, bool> mayTouch, CancellationToken ct)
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

            if (!entry.ExistedBefore && !File.Exists(fullPath))
            {
                continue;
            }

            if (mayTouch is not null && !mayTouch(entry.FilePath, fullPath))
            {
                throw new CompensationBlockedException(entry.FilePath, locked: false);
            }

            try
            {
                if (entry.ExistedBefore)
                {
                    await RestoreAsync(entry, fullPath, ct).ConfigureAwait(false);
                }
                else
                {
                    File.Delete(fullPath);
                }
            }
            catch (Exception ex) when (mayTouch is not null && ex is IOException or UnauthorizedAccessException)
            {
                throw new CompensationBlockedException(entry.FilePath, locked: true, ex);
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

    private static async Task RestoreAsync(CompensationEntry entry, string fullPath, CancellationToken ct)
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
        try
        {
            File.Move(tmp, fullPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(tmp);
            }
            catch (IOException)
            {
                // The original failure is the one to report.
            }

            throw;
        }
    }
}
