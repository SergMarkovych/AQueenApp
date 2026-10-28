using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Messages;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging;

namespace AQueen.App.Business.Run
{
    // ADR-0025 D0 Ship (AB#857 part 2). Keep and Discard of a finished run.
    //
    // The file set is the run's own records (RunShipFiles: compensation log + ledger), never
    // git status, so the owner's other uncommitted changes are never committed, restored or
    // switched away. Every git command goes through HostGit (AB#850: no repo hooks, fsmonitor,
    // filters, pager, signing; no global or system config), with literal pathspecs. Nothing
    // here runs add -A, stash, reset --hard, clean, a forced checkout or a merge.
    //
    // One request per folder at a time (IShipFolderGate). The ship state lives on the run row
    // (IRunIndex.RecordShip, a compare on the previous state); each action is also recorded in
    // the run's ship ledger. Scoped: it uses the scoped ICompensator.
    public sealed class ShipFacade(
        IRunIndex runIndex,
        RunStore runStore,
        ICompensator compensator,
        IShipFolderGate folderGate,
        IProcessLauncher launcher,
        TimeProvider clock,
        ILogger<ShipFacade> logger) : IShipFacade
    {
        internal const string BranchPrefix = "aqueen/";
        internal const string DefaultAuthorName = "AQueen";
        internal const string DefaultAuthorEmail = "aqueen@localhost";

        private const int MaxSlugLength = 40;
        private const int MaxSubjectLength = 200;
        private const int MaxListedFiles = 10;
        private const int MaxNumberedSuffix = 9;

        private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

        // Pathspecs are the run's file paths; none of them is a glob or a magic pathspec.
        private static readonly Dictionary<string, string> LiteralPathspecs = new(StringComparer.Ordinal) { ["GIT_LITERAL_PATHSPECS"] = "1" };

        private static readonly string[] OperationInProgressMarkers = ["MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply"];

        public async Task<Result<RunShipMessage>> GetShipAsync(string runId, CancellationToken ct = default)
        {
            if (!TryFind(runId, out var record, out var runUlid))
            {
                return NotFound(runId);
            }

            var files = await ReadFilesAsync(record, runUlid, ct).ConfigureAwait(false);
            return files.IsSuccess
                ? Result<RunShipMessage>.Ok(ToMessage(record, files.Value))
                : Result<RunShipMessage>.Fail(files.Error.Code, files.Error.Message);
        }

        public async Task<Result<RunShipMessage>> KeepAsync(string runId, bool confirm, CancellationToken ct = default)
        {
            if (!TryFind(runId, out var record, out var runUlid))
            {
                return NotFound(runId);
            }

            if (Refusal(record) is { } refused)
            {
                return refused;
            }

            using var gate = await folderGate.EnterAsync(record.WorkingDir, ct).ConfigureAwait(false);
            record = runIndex.Get(runId);
            if (record.Ship?.State == ShipState.Kept)
            {
                return await CurrentAsync(record, runUlid, note: null, ct).ConfigureAwait(false);
            }

            if (record.Ship?.State == ShipState.Discarded)
            {
                return Fail(RunErrorCodes.Conflict, "This task was discarded, so there is nothing to keep.");
            }

            if (FolderBusy(record) is { } busy)
            {
                return busy;
            }

            var read = await ReadFilesAsync(record, runUlid, ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(read.Error.Code, read.Error.Message);
            }

            var files = read.Value.Where(f => f.Changed).ToList();
            if (files.Count == 0)
            {
                return Fail(RunErrorCodes.ShipNothingChanged, "The task did not leave any change to keep.");
            }

            try
            {
                return await KeepCoreAsync(record, runUlid, files, confirm, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Keep of run {RunId} stopped: git did not answer.", runId);
                return Fail(RunErrorCodes.ShipGitFailed, "git did not answer in time, so the task was not kept. Try again.");
            }
        }

        public async Task<Result<RunShipMessage>> DiscardAsync(string runId, bool confirm, CancellationToken ct = default)
        {
            if (!TryFind(runId, out var record, out var runUlid))
            {
                return NotFound(runId);
            }

            if (Refusal(record) is { } refused)
            {
                return refused;
            }

            using var gate = await folderGate.EnterAsync(record.WorkingDir, ct).ConfigureAwait(false);
            record = runIndex.Get(runId);
            if (record.Ship?.State == ShipState.Discarded)
            {
                return await CurrentAsync(record, runUlid, note: null, ct).ConfigureAwait(false);
            }

            if (FolderBusy(record) is { } busy)
            {
                return busy;
            }

            try
            {
                return record.Ship?.State == ShipState.Kept
                    ? await DiscardKeptAsync(record, runUlid, confirm, ct).ConfigureAwait(false)
                    : await RestoreAsync(record, runUlid, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Discard of run {RunId} stopped: git did not answer.", runId);
                return Fail(RunErrorCodes.ShipGitFailed, "git did not answer in time, so nothing was discarded. Try again.");
            }
        }

        // ---- Keep ----

        private async Task<Result<RunShipMessage>> KeepCoreAsync(RunRecord record, Ulid runUlid, List<RunShipFile> files, bool confirm, CancellationToken ct)
        {
            var git = new Git(launcher, record.WorkingDir);
            var repo = await InspectRepoAsync(git, ct).ConfigureAwait(false);
            if (!repo.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(repo.Error.Code, repo.Error.Message);
            }

            var missing = new List<string>();
            var notTheTasks = new List<string>();
            foreach (var file in files)
            {
                var current = await RunShipFiles.CurrentSha256Async(record.WorkingDir, file, ct).ConfigureAwait(false);
                if (current is null)
                {
                    missing.Add(file.Path);
                }
                else if (!file.EndKnown || !string.Equals(current, file.EndSha256, StringComparison.Ordinal)
                    || await HadOwnerChangesBeforeAsync(git, file, ct).ConfigureAwait(false))
                {
                    notTheTasks.Add(file.Path);
                }
            }

            if (missing.Count > 0)
            {
                return Fail(RunErrorCodes.ShipFilesEdited,
                    $"{Listed(missing)} {(missing.Count == 1 ? "was" : "were")} deleted after the task, so there is nothing to commit for {(missing.Count == 1 ? "it" : "them")}. Put {(missing.Count == 1 ? "it" : "them")} back, or Discard the task.");
            }

            if (notTheTasks.Count > 0 && !confirm)
            {
                return Fail(RunErrorCodes.ShipConfirmRequired,
                    $"{Listed(notTheTasks)} also {(notTheTasks.Count == 1 ? "holds" : "hold")} changes that are not the task's (yours, from before or after it). Keep would commit them too.");
            }

            var branch = await PickBranchAsync(git, record, ct).ConfigureAwait(false);
            if (!branch.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(branch.Error.Code, branch.Error.Message);
            }

            var paths = files.Select(f => f.Path).ToList();
            var identity = await IdentityAsync(git, ct).ConfigureAwait(false);
            var created = await git.RunAsync(["switch", "-c", branch.Value], ct).ConfigureAwait(false);
            if (created.ExitCode != 0)
            {
                return GitFailed($"Could not create the branch {branch.Value}", created);
            }

            var added = await git.RunAsync(["add", "--", .. paths], ct).ConfigureAwait(false);
            var committed = added.ExitCode != 0
                ? added
                : await git.RunAsync(
                    ["commit", "--only", "--no-verify", "--no-gpg-sign", "--cleanup=whitespace", "-m", CommitMessage(record), "--", .. paths],
                    ct,
                    identity).ConfigureAwait(false);
            if (committed.ExitCode != 0)
            {
                await UndoBranchAsync(git, repo.Value.Branch, branch.Value, paths, ct).ConfigureAwait(false);
                return GitFailed("Could not commit the task's files", committed);
            }

            var commit = (await git.RunAsync(["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Output.Trim();
            var now = clock.GetUtcNow();
            await runStore.AppendShipEventAsync(runUlid, ShipLedger.Kept, JsonSerializer.SerializeToElement(new JsonObject
            {
                ["branch"] = branch.Value,
                ["base_branch"] = repo.Value.Branch,
                ["base_commit"] = repo.Value.Head,
                ["commit"] = commit,
                ["files"] = new JsonArray([.. paths.Select(p => JsonValue.Create(p))]),
                ["included_other_changes"] = new JsonArray([.. notTheTasks.Select(p => JsonValue.Create(p))]),
            }), now, CancellationToken.None).ConfigureAwait(false);

            if (!runIndex.RecordShip(record.RunId, new RunShip(ShipState.Kept, branch.Value, repo.Value.Branch, commit, now), expected: null))
            {
                logger.LogWarning("Run {RunId} was kept on {Branch}, but its ship state changed meanwhile.", record.RunId, LogText.Escape(branch.Value));
            }

            logger.LogInformation("Run {RunId} kept on {Branch} ({Commit}).", record.RunId, LogText.Escape(branch.Value), commit);
            return await CurrentAsync(runIndex.Get(record.RunId), runUlid, note: null, ct).ConfigureAwait(false);
        }

        // A file the owner had changed (or not committed at all) before the task started: its
        // before-image is not HEAD's blob. Line endings and a BOM are ignored, as git's own
        // conversion may differ from the working tree's; a difference counts as a change.
        private static async Task<bool> HadOwnerChangesBeforeAsync(Git git, RunShipFile file, CancellationToken ct)
        {
            var blob = await git.RunAsync(["cat-file", "blob", "HEAD:./" + file.Path], ct).ConfigureAwait(false);
            if (file.Created)
            {
                return blob.ExitCode == 0;
            }

            return blob.ExitCode != 0
                || !string.Equals(Normalized(Encoding.UTF8.GetString(file.Before)), Normalized(blob.Output), StringComparison.Ordinal);
        }

        private static string Normalized(string text) => text.TrimStart('﻿').Replace("\r", string.Empty, StringComparison.Ordinal);

        // aqueen/<slug>; taken -> aqueen/<slug>-<short id>; then -2 .. -9.
        private static async Task<Result<string>> PickBranchAsync(Git git, RunRecord record, CancellationToken ct)
        {
            var name = BranchPrefix + Slug(record.Goal);
            var withId = $"{name}-{RunText.ShortId(record.RunId).ToLowerInvariant()}";
            string[] candidates =
            [
                name,
                withId,
                .. Enumerable.Range(2, MaxNumberedSuffix - 1).Select(n => $"{withId}-{n.ToString(CultureInfo.InvariantCulture)}"),
            ];
            foreach (var candidate in candidates)
            {
                var exists = await git.RunAsync(["show-ref", "--verify", "--quiet", "refs/heads/" + candidate], ct).ConfigureAwait(false);
                if (exists.ExitCode == 1)
                {
                    return Result<string>.Ok(candidate);
                }

                if (exists.ExitCode != 0)
                {
                    return Result<string>.Fail(RunErrorCodes.ShipGitFailed, $"Could not check the branch name {candidate}: {FirstLine(exists)}");
                }
            }

            return Result<string>.Fail(RunErrorCodes.ShipGitFailed, $"The branch names {name} and {withId} (and its numbered variants) are all taken. Delete one and try again.");
        }

        internal static string Slug(string goal)
        {
            var slug = new StringBuilder();
            foreach (var c in (goal ?? string.Empty).ToLowerInvariant())
            {
                if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                {
                    slug.Append(c);
                }
                else if (slug.Length > 0 && slug[^1] != '-')
                {
                    slug.Append('-');
                }
            }

            var text = slug.ToString().Trim('-');
            if (text.Length > MaxSlugLength)
            {
                var cut = text.LastIndexOf('-', MaxSlugLength);
                text = text[..(cut > 0 ? cut : MaxSlugLength)].Trim('-');
            }

            return text.Length == 0 ? "task" : text;
        }

        // "<goal> (AQueen task <short id>)": the goal on one line, capped.
        private static string CommitMessage(RunRecord record)
        {
            var subject = string.Join(' ', (record.Goal ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (subject.Length > MaxSubjectLength)
            {
                subject = subject[..MaxSubjectLength].TrimEnd() + "...";
            }

            return $"{subject} (AQueen task {RunText.ShortId(record.RunId)})";
        }

        // The repo's own user.name / user.email (global and system config are off), else AQueen's.
        private static async Task<Dictionary<string, string>> IdentityAsync(Git git, CancellationToken ct)
        {
            var name = await ConfigValueAsync(git, "user.name", ct).ConfigureAwait(false) ?? DefaultAuthorName;
            var email = await ConfigValueAsync(git, "user.email", ct).ConfigureAwait(false) ?? DefaultAuthorEmail;
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GIT_AUTHOR_NAME"] = name,
                ["GIT_AUTHOR_EMAIL"] = email,
                ["GIT_COMMITTER_NAME"] = name,
                ["GIT_COMMITTER_EMAIL"] = email,
            };
        }

        private static async Task<string> ConfigValueAsync(Git git, string key, CancellationToken ct)
        {
            var value = await git.RunAsync(["config", "--get", key], ct).ConfigureAwait(false);
            var text = value.ExitCode == 0 ? value.Output.Trim() : null;
            return string.IsNullOrEmpty(text) ? null : text;
        }

        // A failed commit leaves the folder as Keep found it: the task's paths unstaged, back on
        // the base branch, and the new branch (still at the base commit) deleted.
        private async Task UndoBranchAsync(Git git, string baseBranch, string branch, List<string> paths, CancellationToken ct)
        {
            var unstaged = await git.RunAsync(["restore", "--staged", "--", .. paths], ct).ConfigureAwait(false);
            var back = await git.RunAsync(["switch", baseBranch], ct).ConfigureAwait(false);
            var deleted = back.ExitCode == 0 ? await git.RunAsync(["branch", "-D", branch], ct).ConfigureAwait(false) : back;
            if (unstaged.ExitCode != 0 || deleted.ExitCode != 0)
            {
                logger.LogWarning("Undoing a failed Keep left the folder partly changed: {Error}", LogText.Escape(FirstLine(deleted.ExitCode != 0 ? deleted : unstaged)));
            }
        }

        // ---- Discard ----

        private async Task<Result<RunShipMessage>> RestoreAsync(RunRecord record, Ulid runUlid, CancellationToken ct)
        {
            IReadOnlyList<ShipLedgerEntry> events;
            try
            {
                events = await runStore.ReadShipEventsAsync(runUlid, ct).ConfigureAwait(false);
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogWarning(ex, "Ship ledger of run {RunId} does not verify.", record.RunId);
                return Fail(RunErrorCodes.ShipRecordsUnverified, "This task's records do not verify, so AQueen cannot tell which files are its own. Nothing was changed.");
            }

            var read = await ReadFilesAsync(record, runUlid, ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(read.Error.Code, read.Error.Message);
            }

            var files = read.Value;
            var unfinished = events.Count > 0 && events[^1].Event == ShipLedger.DiscardStarted;
            if (!unfinished)
            {
                if (runStore.CompensationStarted(runUlid))
                {
                    return Fail(RunErrorCodes.ShipNothingChanged, "The task already put its files back when it stopped, so there is nothing to discard.");
                }

                if (!files.Any(f => f.Changed))
                {
                    return Fail(RunErrorCodes.ShipNothingChanged, "The task did not leave any change to discard.");
                }

                var edited = new List<string>();
                foreach (var file in files)
                {
                    var current = await RunShipFiles.CurrentSha256Async(record.WorkingDir, file, ct).ConfigureAwait(false);
                    if (!file.EndKnown || !string.Equals(current, file.EndSha256, StringComparison.Ordinal))
                    {
                        edited.Add(file.Path);
                    }
                }

                if (edited.Count > 0)
                {
                    return Fail(RunErrorCodes.ShipFilesEdited,
                        $"{Listed(edited)} changed after the task. Discard would overwrite those edits, so nothing was undone.");
                }
            }

            var changed = files.Where(f => f.Changed).ToList();
            var payload = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["restored"] = new JsonArray([.. changed.Where(f => !f.Created).Select(f => JsonValue.Create(f.Path))]),
                ["deleted"] = new JsonArray([.. changed.Where(f => f.Created).Select(f => JsonValue.Create(f.Path))]),
            });

            // Past here the restore runs to the end: a half-restored folder is worse than either
            // state, so it is not cancellable. A host stopped part way leaves the started event,
            // and the next Discard finishes it (the rollback is idempotent).
            if (!unfinished)
            {
                await runStore.AppendShipEventAsync(runUlid, ShipLedger.DiscardStarted, payload, clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            }

            await runStore.MarkCompensationStartedAsync(runUlid, CancellationToken.None).ConfigureAwait(false);
            await compensator.RollbackAsync(runUlid, record.WorkingDir, CancellationToken.None).ConfigureAwait(false);
            await runStore.MarkCompensationCompleteAsync(runUlid, CancellationToken.None).ConfigureAwait(false);

            var now = clock.GetUtcNow();
            await runStore.AppendShipEventAsync(runUlid, ShipLedger.Discarded, payload, now, CancellationToken.None).ConfigureAwait(false);
            runIndex.RecordShip(record.RunId, new RunShip(ShipState.Discarded, null, null, null, now), expected: null);
            logger.LogInformation("Run {RunId} discarded: {Count} file(s) restored or deleted.", record.RunId, changed.Count);
            return await CurrentAsync(runIndex.Get(record.RunId), runUlid, note: null, ct).ConfigureAwait(false);
        }

        private async Task<Result<RunShipMessage>> DiscardKeptAsync(RunRecord record, Ulid runUlid, bool confirm, CancellationToken ct)
        {
            var ship = record.Ship;
            var git = new Git(launcher, record.WorkingDir);
            var repo = await InspectRepoAsync(git, ct).ConfigureAwait(false);
            if (!repo.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(repo.Error.Code, repo.Error.Message);
            }

            var onTaskBranch = string.Equals(repo.Value.Branch, ship.Branch, StringComparison.Ordinal);
            if (!onTaskBranch && !string.Equals(repo.Value.Branch, ship.BaseBranch, StringComparison.Ordinal))
            {
                return Fail(RunErrorCodes.Conflict,
                    $"The folder is on {repo.Value.Branch}, not on the task's branch {ship.Branch}. Switch back to {ship.Branch} (or {ship.BaseBranch}) and try again.");
            }

            var branchExists = (await git.RunAsync(["show-ref", "--verify", "--quiet", "refs/heads/" + ship.Branch], ct).ConfigureAwait(false)).ExitCode == 0;
            var upstream = string.Empty;
            if (branchExists)
            {
                var tip = await git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{ship.Branch}^{{commit}}"], ct).ConfigureAwait(false);
                if (!string.Equals(tip.Output.Trim(), ship.Commit, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail(RunErrorCodes.ShipBranchMoved,
                        $"The branch {ship.Branch} has commits that are not the task's, so AQueen will not delete it. Nothing was changed.");
                }

                upstream = (await git.RunAsync(["for-each-ref", "--format=%(upstream:short)", "refs/heads/" + ship.Branch], ct).ConfigureAwait(false)).Output.Trim();
            }

            var otherChanges = 0;
            if (onTaskBranch)
            {
                var baseExists = (await git.RunAsync(["show-ref", "--verify", "--quiet", "refs/heads/" + ship.BaseBranch], ct).ConfigureAwait(false)).ExitCode == 0;
                if (!baseExists)
                {
                    return Fail(RunErrorCodes.ShipGitFailed, $"The branch {ship.BaseBranch} the folder was on before Keep no longer exists. Nothing was changed.");
                }

                var read = await ReadFilesAsync(record, runUlid, ct).ConfigureAwait(false);
                if (!read.IsSuccess)
                {
                    return Result<RunShipMessage>.Fail(read.Error.Code, read.Error.Message);
                }

                var paths = read.Value.Where(f => f.Changed).Select(f => f.Path).ToList();
                var taskStatus = await git.RunAsync(["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=dirty", "--", .. paths], ct).ConfigureAwait(false);
                var edited = StatusPaths(taskStatus.Output);
                if (taskStatus.ExitCode != 0 || edited.Count > 0)
                {
                    return Fail(RunErrorCodes.ShipFilesEdited,
                        $"{Listed(edited.Count > 0 ? edited : paths)} changed after Keep. Switching back would overwrite those edits, so nothing was changed. Commit or undo them first.");
                }

                var allStatus = await git.RunAsync(["status", "--porcelain=v1", "-z", "--untracked-files=normal", "--ignore-submodules=dirty"], ct).ConfigureAwait(false);
                otherChanges = StatusPaths(allStatus.Output).Count;
            }

            var ownEdits = onTaskBranch && branchExists ? await OwnerEditsKeptAsync(runUlid, ct).ConfigureAwait(false) : [];
            if (!confirm && (upstream.Length > 0 || otherChanges > 0 || ownEdits.Count > 0))
            {
                var reasons = new List<string>();
                if (ownEdits.Count > 0)
                {
                    reasons.Add($"Keep also committed your own edits in {Listed(ownEdits)}. Discarding removes them from the folder with the branch.");
                }

                if (upstream.Length > 0)
                {
                    reasons.Add($"{ship.Branch} was pushed ({upstream}). AQueen deletes only your local branch; the pushed copy and any pull request stay until you remove them.");
                }

                if (otherChanges > 0)
                {
                    reasons.Add($"The folder has {otherChanges} other uncommitted {(otherChanges == 1 ? "change" : "changes")}; {(otherChanges == 1 ? "it carries" : "they carry")} over to {ship.BaseBranch} unchanged.");
                }

                return Fail(RunErrorCodes.ShipConfirmRequired, string.Join(' ', reasons));
            }

            if (onTaskBranch)
            {
                var back = await git.RunAsync(["switch", ship.BaseBranch], ct).ConfigureAwait(false);
                if (back.ExitCode != 0)
                {
                    return GitFailed($"Could not switch back to {ship.BaseBranch}", back);
                }
            }

            if (branchExists)
            {
                var deleted = await git.RunAsync(["branch", "-D", ship.Branch], ct).ConfigureAwait(false);
                if (deleted.ExitCode != 0)
                {
                    return GitFailed($"The folder is back on {ship.BaseBranch}, but the branch {ship.Branch} could not be deleted", deleted);
                }
            }

            var now = clock.GetUtcNow();
            await runStore.AppendShipEventAsync(runUlid, ShipLedger.Discarded, JsonSerializer.SerializeToElement(new JsonObject
            {
                ["branch"] = ship.Branch,
                ["base_branch"] = ship.BaseBranch,
                ["commit"] = ship.Commit,
                ["switched_back"] = onTaskBranch,
                ["deleted_branch"] = branchExists,
                ["upstream"] = upstream.Length > 0 ? upstream : null,
            }), now, CancellationToken.None).ConfigureAwait(false);
            runIndex.RecordShip(record.RunId, ship with { State = ShipState.Discarded, ShippedAt = now }, expected: ShipState.Kept);
            logger.LogInformation("Kept run {RunId} discarded: back on {Base}, {Branch} deleted.", record.RunId, LogText.Escape(ship.BaseBranch), LogText.Escape(ship.Branch));

            var note = upstream.Length > 0 ? $"The pushed copy {upstream} was not deleted." : null;
            return await CurrentAsync(runIndex.Get(record.RunId), runUlid, note, ct).ConfigureAwait(false);
        }

        // The owner's own edits a confirmed Keep included (its ship.kept event). Records that do
        // not verify fail closed: the owner is asked, naming that it cannot be told.
        private async Task<List<string>> OwnerEditsKeptAsync(Ulid runUlid, CancellationToken ct)
        {
            IReadOnlyList<ShipLedgerEntry> events;
            try
            {
                events = await runStore.ReadShipEventsAsync(runUlid, ct).ConfigureAwait(false);
            }
            catch (LedgerChainVerificationException)
            {
                return ["(unknown: this task's ship records do not verify)"];
            }

            var kept = events.LastOrDefault(e => e.Event == ShipLedger.Kept);
            return kept is not null
                && kept.Payload.ValueKind == JsonValueKind.Object
                && kept.Payload.TryGetProperty("included_other_changes", out var included)
                && included.ValueKind == JsonValueKind.Array
                    ? [.. included.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString())]
                    : [];
        }

        // Paths in `git status --porcelain=v1 -z` output ("XY path", renames add the old path).
        private static List<string> StatusPaths(string output)
        {
            var paths = new List<string>();
            var parts = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length > 3)
                {
                    paths.Add(parts[i][3..]);
                    if (parts[i][0] is 'R' or 'C')
                    {
                        i++;
                    }
                }
            }

            return paths;
        }

        // ---- shared ----

        private sealed record RepoState(string Branch, string Head);

        private static async Task<Result<RepoState>> InspectRepoAsync(Git git, CancellationToken ct)
        {
            var top = await git.RunAsync(["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
            if (top.ExitCode != 0)
            {
                return Result<RepoState>.Fail(RunErrorCodes.ShipNotGitRepo,
                    "This folder is not a git repository, so there is no branch to keep the changes on. Discard still works.");
            }

            var gitDir = (await git.RunAsync(["rev-parse", "--absolute-git-dir"], ct).ConfigureAwait(false)).Output.Trim();
            var marker = OperationInProgressMarkers.FirstOrDefault(m => gitDir.Length > 0 && Path.Exists(Path.Combine(gitDir, m)));
            if (marker is not null)
            {
                var what = marker switch
                {
                    "MERGE_HEAD" => "A merge",
                    "CHERRY_PICK_HEAD" => "A cherry-pick",
                    "REVERT_HEAD" => "A revert",
                    _ => "A rebase",
                };
                return Result<RepoState>.Fail(RunErrorCodes.ShipGitBusy, $"{what} is in progress in this folder. Finish or abort it first.");
            }

            var branch = await git.RunAsync(["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
            if (branch.ExitCode != 0)
            {
                return Result<RepoState>.Fail(RunErrorCodes.ShipDetachedHead,
                    "The folder is not on a branch (detached HEAD), so there is no branch to start from. Check out a branch first.");
            }

            var head = await git.RunAsync(["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], ct).ConfigureAwait(false);
            if (head.ExitCode != 0)
            {
                return Result<RepoState>.Fail(RunErrorCodes.ShipNoCommit,
                    "The folder's repository has no commit yet. Make a first commit, then Keep.");
            }

            return Result<RepoState>.Ok(new RepoState(branch.Output.Trim(), head.Output.Trim()));
        }

        private async Task<Result<IReadOnlyList<RunShipFile>>> ReadFilesAsync(RunRecord record, Ulid runUlid, CancellationToken ct)
        {
            try
            {
                return Result<IReadOnlyList<RunShipFile>>.Ok(await RunShipFiles.ReadAsync(runStore, runUlid, record.WorkingDir, ct).ConfigureAwait(false));
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogWarning(ex, "Ledger of run {RunId} does not verify; its files are not shipped.", record.RunId);
                return Result<IReadOnlyList<RunShipFile>>.Fail(RunErrorCodes.ShipRecordsUnverified,
                    "This task's records do not verify, so AQueen cannot tell which files are its own. Nothing was changed.");
            }
        }

        private Result<RunShipMessage> Refusal(RunRecord record)
        {
            if (RunInterruption.IsUnfinished(record.Status, record.Error))
            {
                return Fail(RunErrorCodes.ShipRunActive, "The task has not finished yet. Keep or Discard it once it has.");
            }

            return Directory.Exists(record.WorkingDir)
                ? null
                : Fail(RunErrorCodes.WorkingDirNotFound, "The task's folder no longer exists.");
        }

        private Result<RunShipMessage> FolderBusy(RunRecord record)
        {
            var other = runIndex.GetAll().FirstOrDefault(r => !string.Equals(r.RunId, record.RunId, StringComparison.Ordinal)
                && RunInterruption.IsUnfinished(r.Status, r.Error)
                && ShipFolderGate.SameFolder(r.WorkingDir, record.WorkingDir));
            return other is null
                ? null
                : Fail(RunErrorCodes.ShipFolderBusy, $"Another task ({RunText.ShortId(other.RunId)}) is still working in this folder. Wait for it to finish.");
        }

        private async Task<Result<RunShipMessage>> CurrentAsync(RunRecord record, Ulid runUlid, string note, CancellationToken ct)
        {
            var files = await ReadFilesAsync(record, runUlid, ct).ConfigureAwait(false);
            var message = ToMessage(record, files.IsSuccess ? files.Value : []);
            message.Note = note;
            return Result<RunShipMessage>.Ok(message);
        }

        private static RunShipMessage ToMessage(RunRecord record, IReadOnlyList<RunShipFile> files)
        {
            var ship = record.Ship;
            var kept = ship?.State == ShipState.Kept;
            return new RunShipMessage
            {
                RunId = record.RunId,
                State = ship?.State,
                Branch = ship?.Branch,
                BaseBranch = ship?.BaseBranch,
                Commit = ship?.Commit,
                ShippedAt = ship?.ShippedAt,
                Files = [.. files.Where(f => f.Changed).Select(f => new RunShipFileMessage { Path = f.Path, Kind = f.Created ? ShipFileKind.Created : ShipFileKind.Changed })],
                PushCommand = kept ? $"git push -u origin {ship.Branch}" : null,
                PullRequestCommand = kept ? $"gh pr create --base {ship.BaseBranch} --head {ship.Branch} --fill" : null,
            };
        }

        private bool TryFind(string runId, out RunRecord record, out Ulid runUlid)
        {
            record = null;
            runUlid = default;
            if (string.IsNullOrWhiteSpace(runId) || !Ulid.TryParse(runId, out runUlid))
            {
                return false;
            }

            record = runIndex.Get(runId);
            return record is not null;
        }

        private static string Listed(IReadOnlyList<string> paths)
            => paths.Count <= MaxListedFiles
                ? string.Join(", ", paths)
                : string.Join(", ", paths.Take(MaxListedFiles)) + $" and {(paths.Count - MaxListedFiles).ToString(CultureInfo.InvariantCulture)} more";

        private Result<RunShipMessage> GitFailed(string what, HostGitResult result)
        {
            logger.LogWarning("Ship git step failed ({What}): exit {ExitCode}, {Error}", what, result.ExitCode, LogText.Escape(result.Error));
            return Fail(RunErrorCodes.ShipGitFailed, $"{what}. git said: {FirstLine(result)}");
        }

        private static string FirstLine(HostGitResult result)
        {
            var text = (result.Error.Length > 0 ? result.Error : result.Output).Trim();
            var line = text.Split('\n', 2)[0].Trim();
            return line.Length > 0 ? line : $"exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}";
        }

        private static Result<RunShipMessage> NotFound(string runId)
            => Result<RunShipMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");

        private static Result<RunShipMessage> Fail(string code, string message) => Result<RunShipMessage>.Fail(code, message);

        // HostGit in one folder with literal pathspecs. A missing git (null) is an exit code of -1.
        private sealed class Git(IProcessLauncher launcher, string workingDir)
        {
            public async Task<HostGitResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct, IReadOnlyDictionary<string, string> extra = null)
            {
                var environment = extra is null
                    ? LiteralPathspecs
                    : new Dictionary<string, string>(extra.Concat(LiteralPathspecs), StringComparer.Ordinal);
                try
                {
                    return await HostGit.ExecuteAsync(launcher, workingDir, arguments, GitTimeout, environment, ct).ConfigureAwait(false)
                        ?? new HostGitResult(-1, string.Empty, "git is not available on this host.");
                }
                catch (Win32Exception ex)
                {
                    return new HostGitResult(-1, string.Empty, ex.Message);
                }
            }
        }
    }
}
