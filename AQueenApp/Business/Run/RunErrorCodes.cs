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
    }
}
