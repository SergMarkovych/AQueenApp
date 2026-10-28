using AQueen.Messages;

namespace AQueen.App.Business.Run
{
    // ADR-0025 D0 Ship: what the owner does with a finished task's changes. Every git command
    // runs through HostGit (AB#850). The file set is the run's own records (compensation log
    // and ledger), never git status, so the owner's other changes are never touched.
    public interface IShipFacade
    {
        // The ship state and the files the task changed or created. NotFound for an unknown run.
        Task<Result<RunShipMessage>> GetShipAsync(string runId, CancellationToken ct = default);

        // Commits only the task's files on a new branch named after the task, created from the
        // folder's HEAD, and leaves the folder on it. A kept run returns the same branch again.
        // confirm includes task files that hold changes that are not the task's (the owner's
        // uncommitted edits from before the task, or edits made since).
        Task<Result<RunShipMessage>> KeepAsync(string runId, bool confirm, CancellationToken ct = default);

        // Not kept: restores the task's files from the compensation log and deletes the files it
        // created, only while every one still holds what the task left. Kept: switches the folder
        // back to the branch it was on and deletes the task branch; confirm is required when the
        // branch has an upstream or the folder has other uncommitted changes. A discarded run
        // returns its state again.
        Task<Result<RunShipMessage>> DiscardAsync(string runId, bool confirm, CancellationToken ct = default);
    }
}
