namespace AQueen.App.Business.Run
{
    // Result error codes the run facade returns where the controller must pick a
    // distinct HTTP status (AB#805). Codes without a mapping here surface as 400.
    public static class RunErrorCodes
    {
        public const string NotFound = "ERRRUN404";

        public const string Conflict = "ERRRUN409";

        public const string WorkingDirNotFound = "ERRRUN002";

        public const string AnswerRequired = "ERRRUN003";

        // AB#809: workingDir exists but is outside RunWorkspace:AllowedWorkingRoots.
        public const string WorkingDirNotAllowed = "ERRRUN004";

        public const string UnknownRunMode = "ERRRUN005";

        // AB#821: GET /api/runs?status= names a filter other than "active".
        public const string UnknownStatusFilter = "ERRRUN006";

        // ADR-0021 D2: the inbound /goal already started a run (a replay or a concurrent
        // duplicate delivery); no second run was created.
        public const string DuplicateInboundMessage = "ERRRUN007";

        // AB#839: GET /api/runs?verdict= names no acceptance verdict.
        public const string UnknownVerdictFilter = "ERRRUN008";

        // AB#813: the run exists but the requested artifact is not written yet
        // (or never is for its mode) — surfaces as 204 No Content.
        public const string NotAvailable = "ERRRUN204";

        // ADR-0022 Phase 4: the run waits on a compile clarify, which only the run's owner
        // channel may answer; the HTTP API has no auth yet (403).
        public const string OwnerChannelOnly = "ERRRUN403";

        // AB#857: an Idempotency-Key reused for a different request, or after its window (409).
        public const string IdempotencyKeyConflict = "ERRRUN009";

        // AB#857: an Idempotency-Key that is not 8-64 letters, digits, '-' or '_'.
        public const string InvalidIdempotencyKey = "ERRRUN010";

        // AB#857: followsRunId names no run.
        public const string FollowsRunNotFound = "ERRRUN011";

        // ADR-0025 Ship refusals (all 409): the request is valid, the folder or run is not in a
        // state to Keep / Discard. Each message says why in plain words.
        public const string ShipRunActive = "ERRRUN012";

        public const string ShipNothingChanged = "ERRRUN013";

        public const string ShipNotGitRepo = "ERRRUN014";

        public const string ShipDetachedHead = "ERRRUN015";

        // A merge, rebase, cherry-pick or revert is in progress.
        public const string ShipGitBusy = "ERRRUN016";

        public const string ShipNoCommit = "ERRRUN017";

        // The owner must say yes first; repeat the request with confirm: true.
        public const string ShipConfirmRequired = "ERRRUN018";

        // A task file changed since the task (Discard), or after Keep (Discard of a kept task).
        public const string ShipFilesEdited = "ERRRUN019";

        // Another task is running in the same folder.
        public const string ShipFolderBusy = "ERRRUN020";

        // A git command failed; the message carries git's own first line.
        public const string ShipGitFailed = "ERRRUN021";

        // The run's ledger or ship ledger does not verify, so its file list is not trusted.
        public const string ShipRecordsUnverified = "ERRRUN022";

        // The task branch has commits that are not Keep's.
        public const string ShipBranchMoved = "ERRRUN023";

        // A Keep or Discard holds the folder, so a task cannot start in it now (POST /api/runs, 409).
        public const string ShipInProgress = "ERRRUN024";

        // A Discard of this task did not finish; it must be finished before a Keep.
        public const string ShipDiscardUnfinished = "ERRRUN025";

        // ADR-0025: kind is neither "fix-bug" nor "add-feature" (400).
        public const string UnknownTaskKind = "ERRRUN026";

        // ADR-0025: kind "add-feature" while FeatureTasks:Enabled is off (400).
        public const string FeatureTasksOff = "ERRRUN027";

        // ADR-0025 D2 (AB#884): kind "add-feature" in a folder with no discoverable test project,
        // or one whose projects cannot be read, so the feature could never be proven (400).
        // AB#829: also "fix-bug" in a folder with no test project, whose tests could never run (400).
        public const string NoTestProject = "ERRRUN028";

        // AB#875: the run's ledger does not verify, so its feature proof is not served (409).
        public const string ProofUnverified = "ERRRUN029";

        // AB#820: workingDir is, contains, or sits inside the runs root, so a run there could
        // edit its own records (400; also refused for a project's folder and before a resumed drive).
        public const string WorkingDirHoldsRunRecords = "ERRRUN030";

        // AB#829: the folder holds no .sln, .slnx or .csproj; only .NET projects can be built and
        // tested, so any task there could never pass (400).
        public const string NotDotNetProject = "ERRRUN031";

        // AB#820: workingDir's path cannot be resolved (a link loop, an unreadable parent, a blank
        // persisted dir), so no overlap with the runs root can be ruled out (400; also at a
        // project's folder and before a resumed drive).
        public const string WorkingDirUnresolvable = "ERRRUN032";

        public static bool IsShipRefusal(string code) => code is ShipRunActive or ShipNothingChanged or ShipNotGitRepo
            or ShipDetachedHead or ShipGitBusy or ShipNoCommit or ShipConfirmRequired or ShipFilesEdited or ShipFolderBusy
            or ShipGitFailed or ShipRecordsUnverified or ShipBranchMoved or ShipInProgress or ShipDiscardUnfinished;
    }
}
