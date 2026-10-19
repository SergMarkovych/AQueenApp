namespace AQueen.App.Business.Project
{
    // AB#821: Result error codes the project facade (and the run facade, for a run
    // started by projectId) returns. ProjectsController maps NotFound to 404 and
    // Conflict to 409; everything else surfaces as 400. A run started for an unknown
    // or archived project fails NotFound but surfaces as 400 from POST /api/runs.
    public static class ProjectErrorCodes
    {
        // Invalid input: name, channelId or defaultRunMode, or a run request whose
        // workingDir conflicts with its project.
        public const string Invalid = "ERRPRJ001";

        public const string NotFound = "ERRPRJ404";

        // Name / working dir already claimed, or archiving a project with active runs.
        public const string Conflict = "ERRPRJ409";
    }
}
