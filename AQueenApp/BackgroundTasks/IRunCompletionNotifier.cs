namespace AQueen.App.BackgroundTasks
{
    // Owner-feedback seam for inbox-originated runs (AB#455). The inbox consumer
    // starts a run fire-and-forget: it enqueues the goal and returns, so the run's
    // terminal outcome is produced later by RunExecutionService off the request
    // thread. That executor has no notion of "this run came from the owner", so
    // without a seam the owner hears nothing when a run finishes.
    //
    // The consumer REGISTERS each owner-originated AQueen run id (plus the goal)
    // here on start; the executor calls NotifyCompletedAsync at the terminal seam
    // for EVERY run. Only registered (owner-originated) runs produce a NotifyAsync
    // to the owner — HTTP-started runs are never registered, so their behavior is
    // unchanged. The notify reuses the exact ICommsClient.NotifyAsync + configured
    // ChannelId mechanism AskOwner uses (RunInputAwaiter.SendQuestionAsync), so the
    // result reaches the same Telegram channel.
    public interface IRunCompletionNotifier
    {
        // Records that an owner-originated run started, so its later completion is
        // reported back to the owner. Idempotent on run id (last write wins).
        void Register(string aqueenRunId, string goal);

        // Called by the executor when a run reaches a terminal state. No-ops unless
        // the run was registered as owner-originated. `status` is the terminal run
        // status (e.g. Succeeded / Failed / Stopped); `verdict` is an optional short
        // critic/error note appended to the message when present.
        Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct);

        // AB#806: snapshot of the owner-bound runs registered and not yet reported
        // terminal — the "active Telegram-bound runs" that /control falls back to and
        // RunProgressReporter pings. Default empty so a notifier that does not track
        // owner runs reports none.
        IReadOnlyCollection<string> GetRegisteredRunIds() => [];

        // ADR-0021 D3: the run paused on `question` until `expiresAt`. Posted in the run's
        // topic; NOT a completion notice: the run stays registered and its topic open.
        // No-ops for an unregistered run. Default no-op for a notifier with no owner. True
        // only when the notice was delivered; a false one stays owed (RunPauseService).
        // resumable false: the pause had no working-tree fingerprint, so no answer can resume
        // it and the notice says to stop and restart the run instead, naming
        // notResumableReason (AB#879) when the fingerprint gave one.
        Task<bool> NotifyPausedAsync(string aqueenRunId, string question, DateTimeOffset expiresAt, bool resumable, string notResumableReason, CancellationToken ct) => Task.FromResult(false);

        // ADR-0021 D3: a free-text notice in a registered run's topic (e.g. a refused
        // resume). No-ops for an unregistered run; changes no registration or binding.
        Task NotifyOwnerAsync(string aqueenRunId, string text, CancellationToken ct) => Task.CompletedTask;
    }
}
