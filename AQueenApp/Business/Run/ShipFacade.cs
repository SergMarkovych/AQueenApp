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
        internal const string RunTrailerKey = "AQueen-Run";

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

            var events = await ReadEventsAsync(record, runUlid, ct).ConfigureAwait(false);
            if (!events.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(events.Error.Code, events.Error.Message);
            }

            if (DiscardUnfinished(events.Value))
            {
                return Fail(RunErrorCodes.ShipDiscardUnfinished, "A Discard of this task did not finish, so some files may already be put back. Discard again to finish it.");
            }

            try
            {
                return await KeepCoreAsync(record, runUlid, files, PendingKeep(events.Value), confirm, ct).ConfigureAwait(false);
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

            var events = await ReadEventsAsync(record, runUlid, ct).ConfigureAwait(false);
            if (!events.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(events.Error.Code, events.Error.Message);
            }

            try
            {
                // A Keep the host did not finish is settled first: its commit makes this a
                // Discard of a kept task; an empty branch is undone before the restore.
                if (record.Ship is null && PendingKeep(events.Value) is { } pending)
                {
                    var (pendingGit, _) = await GitForAsync(record.WorkingDir, ct).ConfigureAwait(false);
                    var resolved = await ResolvePendingKeepAsync(pendingGit, record, runUlid, pending).ConfigureAwait(false);
                    if (resolved is { IsSuccess: false })
                    {
                        return resolved;
                    }

                    record = runIndex.Get(runId);
                }

                return record.Ship?.State == ShipState.Kept
                    ? await DiscardKeptAsync(record, runUlid, confirm, DiscardKeptUnfinished(events.Value), ct).ConfigureAwait(false)
                    : await RestoreAsync(record, runUlid, events.Value, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Discard of run {RunId} stopped: git did not answer.", runId);
                return Fail(RunErrorCodes.ShipGitFailed, "git did not answer in time, so nothing was discarded. Try again.");
            }
        }

        // ---- Keep ----

        private async Task<Result<RunShipMessage>> KeepCoreAsync(RunRecord record, Ulid runUlid, List<RunShipFile> files, KeepStart pending, bool confirm, CancellationToken ct)
        {
            var (git, hostConfig) = await GitForAsync(record.WorkingDir, ct).ConfigureAwait(false);
            var repo = await InspectRepoAsync(git, ct).ConfigureAwait(false);
            if (!repo.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(repo.Error.Code, repo.Error.Message);
            }

            // A Keep the host did not finish: adopt its commit, or undo its empty branch and go
            // back to the base it recorded, then start again from there.
            if (pending is not null)
            {
                var resolved = await ResolvePendingKeepAsync(git, record, runUlid, pending).ConfigureAwait(false);
                if (resolved is not null)
                {
                    return resolved;
                }

                repo = await InspectRepoAsync(git, ct).ConfigureAwait(false);
                if (!repo.IsSuccess)
                {
                    return Result<RunShipMessage>.Fail(repo.Error.Code, repo.Error.Message);
                }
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

            var identity = await IdentityAsync(git, hostConfig, ct).ConfigureAwait(false);
            var start = new KeepStart(branch.Value, repo.Value.Branch, repo.Value.Head, [.. files.Select(f => f.Path)], notTheTasks);

            // From here on the folder changes, so nothing cancels it: a client that goes away
            // must not leave the folder on an empty task branch. The started record lets the
            // next Keep or Discard finish or undo what a dead host left.
            await runStore.AppendShipEventAsync(runUlid, ShipLedger.KeepStarted, start.ToJson(), clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            try
            {
                var created = await git.RunAsync(["switch", "-q", "-c", start.Branch], CancellationToken.None).ConfigureAwait(false);
                if (created.ExitCode != 0)
                {
                    await AbandonKeepAsync(runUlid, start).ConfigureAwait(false);
                    return GitFailed($"Could not create the branch {start.Branch}", created);
                }

                var added = await git.RunAsync(["add", "--", .. start.Paths], CancellationToken.None).ConfigureAwait(false);
                var committed = added.ExitCode != 0
                    ? added
                    : await git.RunAsync(
                        ["commit", "--quiet", "--only", "--no-verify", "--no-gpg-sign", "--cleanup=whitespace", "-m", CommitSubject(record), "-m", RunTrailer(record), "--", .. start.Paths],
                        CancellationToken.None,
                        identity).ConfigureAwait(false);
                if (committed.ExitCode != 0)
                {
                    var resolved = await ResolvePendingKeepAsync(git, record, runUlid, start).ConfigureAwait(false);
                    return resolved is { IsSuccess: true } ? resolved : GitFailed("Could not commit the task's files", committed);
                }

                var commit = (await git.RunAsync(["rev-parse", "HEAD"], CancellationToken.None).ConfigureAwait(false)).Output.Trim();
                return await RecordKeptAsync(record, runUlid, start, commit).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                // git timed out (and was killed): the commit may or may not have landed. Settle it
                // now if git answers; otherwise the started record settles it on the next try.
                logger.LogWarning(ex, "Keep of run {RunId} stopped: git did not answer.", record.RunId);
                try
                {
                    var resolved = await ResolvePendingKeepAsync(git, record, runUlid, start).ConfigureAwait(false);
                    if (resolved is { IsSuccess: true })
                    {
                        return resolved;
                    }
                }
                catch (InvalidOperationException again)
                {
                    logger.LogWarning(again, "Undoing the unfinished Keep of run {RunId} also timed out; the next Keep finishes it.", record.RunId);
                }

                return Fail(RunErrorCodes.ShipGitFailed, "git did not answer in time, so the task was not kept. Try again.");
            }
        }

        private async Task<Result<RunShipMessage>> RecordKeptAsync(RunRecord record, Ulid runUlid, KeepStart start, string commit)
        {
            var now = clock.GetUtcNow();
            var payload = start.ToJsonObject();
            payload["commit"] = commit;
            await runStore.AppendShipEventAsync(runUlid, ShipLedger.Kept, JsonSerializer.SerializeToElement(payload), now, CancellationToken.None).ConfigureAwait(false);
            if (!runIndex.RecordShip(record.RunId, new RunShip(ShipState.Kept, start.Branch, start.BaseBranch, commit, now), expected: null))
            {
                logger.LogWarning("Run {RunId} was kept on {Branch}, but its ship state changed meanwhile.", record.RunId, LogText.Escape(start.Branch));
            }

            logger.LogInformation("Run {RunId} kept on {Branch} ({Commit}).", record.RunId, LogText.Escape(start.Branch), commit);
            return await CurrentAsync(runIndex.Get(record.RunId), Ulid.Parse(record.RunId), note: null, CancellationToken.None).ConfigureAwait(false);
        }

        // An unfinished Keep (its started record has no kept / abandoned after it), settled from
        // what git shows, never from where HEAD happens to be:
        //   - no branch: it never got one; abandoned;
        //   - branch at the base commit (no commit yet): the task's paths are unstaged, the folder
        //     goes back to the recorded base branch if it is on the task branch, the branch is
        //     deleted; abandoned. Null: the caller may start again.
        //   - tip whose parent is the base commit and whose AQueen-Run trailer names this run:
        //     that is Keep's commit; it is adopted (the 200 answer).
        //   - anything else: refused, nothing touched.
        // Not cancellable: it moves the folder.
        private async Task<Result<RunShipMessage>> ResolvePendingKeepAsync(Git git, RunRecord record, Ulid runUlid, KeepStart start)
        {
            var none = CancellationToken.None;
            var exists = (await git.RunAsync(["show-ref", "--verify", "--quiet", "refs/heads/" + start.Branch], none).ConfigureAwait(false)).ExitCode == 0;
            if (exists)
            {
                var tip = (await git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{start.Branch}^{{commit}}"], none).ConfigureAwait(false)).Output.Trim();
                if (!string.Equals(tip, start.BaseCommit, StringComparison.OrdinalIgnoreCase))
                {
                    var parent = (await git.RunAsync(["rev-parse", "--verify", "--quiet", tip + "^1"], none).ConfigureAwait(false)).Output.Trim();
                    var trailer = (await git.RunAsync(["log", "-1", "--format=%(trailers:key=AQueen-Run,valueonly)", tip], none).ConfigureAwait(false)).Output.Trim();
                    if (string.Equals(parent, start.BaseCommit, StringComparison.OrdinalIgnoreCase) && string.Equals(trailer, record.RunId, StringComparison.Ordinal))
                    {
                        logger.LogInformation("Run {RunId}: adopting the commit of a Keep that did not finish.", record.RunId);
                        return await RecordKeptAsync(record, runUlid, start, tip).ConfigureAwait(false);
                    }

                    return Fail(RunErrorCodes.ShipBranchMoved,
                        $"The branch {start.Branch} from a Keep of this task that did not finish has commits that are not the task's. Nothing was changed.");
                }

                var current = (await git.RunAsync(["symbolic-ref", "--quiet", "--short", "HEAD"], none).ConfigureAwait(false)).Output.Trim();
                if (string.Equals(current, start.Branch, StringComparison.Ordinal))
                {
                    // Per path: a created file the add never staged is unknown to git, and one
                    // unmatched path would make git skip the others.
                    foreach (var path in start.Paths)
                    {
                        await git.RunAsync(["restore", "--staged", "--", path], none).ConfigureAwait(false);
                    }

                    var back = await git.RunAsync(["switch", "-q", start.BaseBranch], none).ConfigureAwait(false);
                    if (back.ExitCode != 0)
                    {
                        return GitFailed($"A Keep of this task did not finish and left the folder on {start.Branch}; switching back to {start.BaseBranch} failed", back);
                    }
                }

                var deleted = await git.RunAsync(["branch", "-D", start.Branch], none).ConfigureAwait(false);
                if (deleted.ExitCode != 0)
                {
                    return GitFailed($"Could not delete the empty branch {start.Branch} an unfinished Keep left", deleted);
                }
            }

            await AbandonKeepAsync(runUlid, start).ConfigureAwait(false);
            return null;
        }

        private Task AbandonKeepAsync(Ulid runUlid, KeepStart start)
            => runStore.AppendShipEventAsync(runUlid, ShipLedger.KeepAbandoned, JsonSerializer.SerializeToElement(new JsonObject
            {
                ["branch"] = start.Branch,
                ["base_branch"] = start.BaseBranch,
            }), clock.GetUtcNow(), CancellationToken.None);

        // What a started Keep recorded, enough to finish or undo it later.
        private sealed record KeepStart(string Branch, string BaseBranch, string BaseCommit, IReadOnlyList<string> Paths, IReadOnlyList<string> IncludedOtherChanges)
        {
            public JsonObject ToJsonObject() => new()
            {
                ["branch"] = Branch,
                ["base_branch"] = BaseBranch,
                ["base_commit"] = BaseCommit,
                ["files"] = new JsonArray([.. Paths.Select(p => JsonValue.Create(p))]),
                ["included_other_changes"] = new JsonArray([.. IncludedOtherChanges.Select(p => JsonValue.Create(p))]),
            };

            public JsonElement ToJson() => JsonSerializer.SerializeToElement(ToJsonObject());

            public static KeepStart From(JsonElement payload)
            {
                static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                static List<string> List(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                    ? [.. v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())]
                    : [];

                if (payload.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var start = new KeepStart(Text(payload, "branch"), Text(payload, "base_branch"), Text(payload, "base_commit"), List(payload, "files"), List(payload, "included_other_changes"));
                return string.IsNullOrEmpty(start.Branch) || string.IsNullOrEmpty(start.BaseBranch) || string.IsNullOrEmpty(start.BaseCommit) || start.Paths.Count == 0
                    ? null
                    : start;
            }
        }

        // The latest started Keep with no kept, keep_abandoned or discarded after it.
        private static KeepStart PendingKeep(IReadOnlyList<ShipLedgerEntry> events)
        {
            KeepStart pending = null;
            foreach (var entry in events)
            {
                pending = entry.Event switch
                {
                    ShipLedger.KeepStarted => KeepStart.From(entry.Payload),
                    ShipLedger.Kept or ShipLedger.KeepAbandoned or ShipLedger.Discarded => null,
                    _ => pending,
                };
            }

            return pending;
        }

        // A discard_started with no discarded after it: a Discard the host did not finish.
        private static bool DiscardUnfinished(IReadOnlyList<ShipLedgerEntry> events)
        {
            var unfinished = false;
            foreach (var entry in events)
            {
                unfinished = entry.Event switch
                {
                    ShipLedger.DiscardStarted => true,
                    ShipLedger.Discarded => false,
                    _ => unfinished,
                };
            }

            return unfinished;
        }

        private async Task<Result<IReadOnlyList<ShipLedgerEntry>>> ReadEventsAsync(RunRecord record, Ulid runUlid, CancellationToken ct)
        {
            try
            {
                return Result<IReadOnlyList<ShipLedgerEntry>>.Ok(await runStore.ReadShipEventsAsync(runUlid, ct).ConfigureAwait(false));
            }
            catch (LedgerChainVerificationException ex) when (ex.LegacyUnbound)
            {
                logger.LogWarning(ex, "Ship ledger of run {RunId} rests on a legacy-unbound ledger.", record.RunId);
                return Result<IReadOnlyList<ShipLedgerEntry>>.Fail(RunErrorCodes.ShipRecordsUnverified, LegacyUnboundRefusal(record));
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogWarning(ex, "Ship ledger of run {RunId} does not verify.", record.RunId);
                return Result<IReadOnlyList<ShipLedgerEntry>>.Fail(RunErrorCodes.ShipRecordsUnverified,
                    "This task's records do not verify, so AQueen cannot tell which files are its own. Nothing was changed.");
            }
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
        private static string CommitSubject(RunRecord record)
        {
            var subject = string.Join(' ', (record.Goal ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            if (subject.Length > MaxSubjectLength)
            {
                subject = subject[..MaxSubjectLength].TrimEnd() + "...";
            }

            return $"{subject} (AQueen task {RunText.ShortId(record.RunId)})";
        }

        // The commit's last paragraph: how an unfinished Keep's commit is told apart from any other.
        private static string RunTrailer(RunRecord record) => $"{RunTrailerKey}: {record.RunId}";

        // The repo's own user.name / user.email, else the owner's global / system ones, else AQueen's.
        private static async Task<Dictionary<string, string>> IdentityAsync(Git git, IReadOnlyDictionary<string, string> hostConfig, CancellationToken ct)
        {
            var name = await ConfigValueAsync(git, "user.name", ct).ConfigureAwait(false)
                ?? hostConfig.GetValueOrDefault("user.name") ?? DefaultAuthorName;
            var email = await ConfigValueAsync(git, "user.email", ct).ConfigureAwait(false)
                ?? hostConfig.GetValueOrDefault("user.email") ?? DefaultAuthorEmail;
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

        // ---- Discard ----

        private async Task<Result<RunShipMessage>> RestoreAsync(RunRecord record, Ulid runUlid, IReadOnlyList<ShipLedgerEntry> events, CancellationToken ct)
        {
            var read = await ReadFilesAsync(record, runUlid, ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                return Result<RunShipMessage>.Fail(read.Error.Code, read.Error.Message);
            }

            var files = read.Value;
            var unfinished = DiscardUnfinished(events);
            var edited = new List<string>();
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

                foreach (var file in files)
                {
                    var current = await RunShipFiles.CurrentSha256Async(record.WorkingDir, file, ct).ConfigureAwait(false);
                    if (!file.EndKnown || !string.Equals(current, file.EndSha256, StringComparison.Ordinal))
                    {
                        edited.Add(file.Path);
                    }
                }
            }
            else
            {
                // Resuming a Discard that stopped part way: each file is in the end state, back
                // in its before state, or somewhere the replay itself passes through. Anything
                // else is an edit made since, which the replay must not overwrite.
                foreach (var file in files)
                {
                    var current = await RunShipFiles.CurrentSha256Async(record.WorkingDir, file, ct).ConfigureAwait(false);
                    if (!file.IsKnownState(current))
                    {
                        edited.Add(file.Path);
                    }
                }
            }

            if (edited.Count > 0)
            {
                return Fail(RunErrorCodes.ShipFilesEdited,
                    $"{Listed(edited)} changed after the task{(unfinished ? " (since a Discard that did not finish)" : string.Empty)}. Discard would overwrite those edits, so nothing was undone.");
            }

            var changed = files.Where(f => f.Changed).ToList();
            var payload = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["restored"] = new JsonArray([.. changed.Where(f => !f.Created).Select(f => JsonValue.Create(f.Path))]),
                ["deleted"] = new JsonArray([.. changed.Where(f => f.Created).Select(f => JsonValue.Create(f.Path))]),
            });

            // Past here the restore runs to the end: it is not cancellable. Each file is checked
            // again right before it is replaced or deleted, so an edit made while it runs is not
            // overwritten. A stop (a file held open, an edit, a dead host) leaves the started
            // event, and the next Discard resumes with the check above.
            if (!unfinished)
            {
                await runStore.AppendShipEventAsync(runUlid, ShipLedger.DiscardStarted, payload, clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            }

            var byKey = files.ToDictionary(f => f.Path, LedgerDiffSnapshotter.PathKeyComparer);
            await runStore.MarkCompensationStartedAsync(runUlid, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await compensator.RollbackGuardedAsync(runUlid, record.WorkingDir, (logPath, fullPath) => MayTouch(byKey, logPath, fullPath), CancellationToken.None).ConfigureAwait(false);
            }
            catch (CompensationBlockedException ex)
            {
                var path = LedgerDiffSnapshotter.NormalizePathKey(ex.FilePath);
                logger.LogWarning(ex, "Discard of run {RunId} stopped at {Path}.", record.RunId, LogText.Escape(path));
                return Fail(RunErrorCodes.ShipFilesEdited, ex.Locked
                    ? $"{path} is open in another program (an editor, antivirus or a sync client), so it could not be put back. Close it and Discard again to finish; files already put back stay put back."
                    : $"{path} changed while Discard ran, so it was left as it is. Discard again to see what is left.");
            }

            await runStore.MarkCompensationCompleteAsync(runUlid, CancellationToken.None).ConfigureAwait(false);

            var now = clock.GetUtcNow();
            await runStore.AppendShipEventAsync(runUlid, ShipLedger.Discarded, payload, now, CancellationToken.None).ConfigureAwait(false);
            runIndex.RecordShip(record.RunId, new RunShip(ShipState.Discarded, null, null, null, now), expected: null);
            logger.LogInformation("Run {RunId} discarded: {Count} file(s) restored or deleted.", record.RunId, changed.Count);
            return await CurrentAsync(runIndex.Get(record.RunId), runUlid, note: null, ct).ConfigureAwait(false);
        }

        // The guard the Compensator asks right before each replace or delete: the file must hold a
        // content the run itself produced. A file that cannot even be read counts as held open.
        private static bool MayTouch(Dictionary<string, RunShipFile> byKey, string logPath, string fullPath)
        {
            if (!byKey.TryGetValue(LedgerDiffSnapshotter.NormalizePathKey(logPath), out var file))
            {
                return false;
            }

            string current;
            try
            {
                current = File.Exists(fullPath) ? FileEditing.ContentSha256(File.ReadAllBytes(fullPath)) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CompensationBlockedException(logPath, locked: true, ex);
            }

            return file.IsKnownState(current);
        }

        // A discard_kept_started after the last kept with no discarded after it: the owner already
        // said yes and the host stopped part way, so the retry finishes without asking again.
        private static bool DiscardKeptUnfinished(IReadOnlyList<ShipLedgerEntry> events)
        {
            var unfinished = false;
            foreach (var entry in events)
            {
                unfinished = entry.Event switch
                {
                    ShipLedger.DiscardKeptStarted => true,
                    ShipLedger.Kept or ShipLedger.Discarded => false,
                    _ => unfinished,
                };
            }

            return unfinished;
        }

        private async Task<Result<RunShipMessage>> DiscardKeptAsync(RunRecord record, Ulid runUlid, bool confirm, bool resuming, CancellationToken ct)
        {
            var ship = record.Ship;
            var (git, _) = await GitForAsync(record.WorkingDir, ct).ConfigureAwait(false);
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
            if (!confirm && !resuming && (upstream.Length > 0 || otherChanges > 0 || ownEdits.Count > 0))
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

            // From here on nothing cancels: a client that goes away between the two steps must
            // not leave the task branch behind. The started record lets a retry finish what is
            // left (the checks above still guard it: on the base branch, tip still the commit).
            if (!resuming)
            {
                await runStore.AppendShipEventAsync(runUlid, ShipLedger.DiscardKeptStarted, JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["branch"] = ship.Branch,
                    ["base_branch"] = ship.BaseBranch,
                }), clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            }

            if (onTaskBranch)
            {
                var back = await git.RunAsync(["switch", "-q", ship.BaseBranch], CancellationToken.None).ConfigureAwait(false);
                if (back.ExitCode != 0)
                {
                    return GitFailed($"Could not switch back to {ship.BaseBranch}", back);
                }
            }

            if (branchExists)
            {
                var deleted = await git.RunAsync(["branch", "-D", ship.Branch], CancellationToken.None).ConfigureAwait(false);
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
            return await CurrentAsync(runIndex.Get(record.RunId), runUlid, note, CancellationToken.None).ConfigureAwait(false);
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
            catch (LedgerChainVerificationException ex) when (ex.LegacyUnbound)
            {
                logger.LogWarning(ex, "Ledger of run {RunId} is legacy-unbound; its files are not shipped.", record.RunId);
                return Result<IReadOnlyList<RunShipFile>>.Fail(RunErrorCodes.ShipRecordsUnverified, LegacyUnboundRefusal(record));
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogWarning(ex, "Ledger of run {RunId} does not verify; its files are not shipped.", record.RunId);
                return Result<IReadOnlyList<RunShipFile>>.Fail(RunErrorCodes.ShipRecordsUnverified,
                    "This task's records do not verify, so AQueen cannot tell which files are its own. Nothing was changed.");
            }
        }

        // AB#888: a run recorded before run binding has a ledger nothing ties to it, so its files and
        // ship records cannot be told apart from another run's; the owner settles it by hand.
        internal static string LegacyUnboundRefusal(RunRecord record)
        {
            var where = record.Ship?.Branch is { Length: > 0 } branch
                ? $"on branch {branch} in {record.WorkingDir}"
                : $"in the folder {record.WorkingDir}";
            return "This task was recorded before AB#888, so its ship records cannot be verified and AQueen will not keep or discard it. "
                + $"Keep or discard its changes by hand {where}. Nothing was changed.";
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
        // HostGit for this folder, plus the owner's line-ending settings from system / global
        // config (HostGit.ReadHostConfigAsync) as -c, but only for keys the repo's own config
        // does not set, so the repo still wins as it would for the owner's git. The identity
        // keys go to the commit's author instead (IdentityAsync).
        private async Task<(Git Git, IReadOnlyDictionary<string, string> HostConfig)> GitForAsync(string workingDir, CancellationToken ct)
        {
            var hostConfig = await HostGit.ReadHostConfigAsync(launcher, workingDir, GitTimeout, ct).ConfigureAwait(false);
            var plain = new Git(launcher, workingDir, []);
            var repoKeys = new HashSet<string>(StringComparer.Ordinal);
            var listed = await plain.RunAsync(["config", "--null", "--name-only", "--get-regexp", HostGit.HostConfigPattern], ct).ConfigureAwait(false);
            if (listed.ExitCode == 0)
            {
                repoKeys.UnionWith(listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(k => k.Trim().ToLowerInvariant()));
            }

            List<string> configArgs = [];
            foreach (var (key, value) in hostConfig)
            {
                if (key.StartsWith("core.", StringComparison.Ordinal) && !repoKeys.Contains(key))
                {
                    configArgs.Add("-c");
                    configArgs.Add($"{key}={value}");
                }
            }

            return (new Git(launcher, workingDir, configArgs), hostConfig);
        }

        private sealed class Git(IProcessLauncher launcher, string workingDir, IReadOnlyList<string> configArgs)
        {
            public async Task<HostGitResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct, IReadOnlyDictionary<string, string> extra = null)
            {
                var environment = extra is null
                    ? LiteralPathspecs
                    : new Dictionary<string, string>(extra.Concat(LiteralPathspecs), StringComparer.Ordinal);
                try
                {
                    return await HostGit.ExecuteAsync(launcher, workingDir, [.. configArgs, .. arguments], GitTimeout, environment, ct).ConfigureAwait(false)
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
