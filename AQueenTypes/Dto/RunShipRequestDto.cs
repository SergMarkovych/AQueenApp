namespace AQueen.Dto
{
    // POST /api/runs/{runId}/keep and /discard body (ADR-0025 Ship). Confirm is the owner's
    // yes to the question a first attempt answered with 409 ERRRUN018: Keep includes task
    // files that hold changes that are not the task's; Discard of a kept task deletes a
    // branch that has an upstream or switches a folder with other uncommitted changes. The
    // body is optional; without it Confirm is false.
    public class RunShipRequestDto
    {
        public bool Confirm { get; set; }
    }
}
