using AQueen.Types.Enums;

namespace AQueen.App.BackgroundTasks
{
    // ADR-0022 §4 / owner decision 7: a governance_weakening refusal is sent to the owner, who
    // reviews it until AB#712 ships the Human Gate queue. The notice is informational: the run
    // stays refused and no reply reopens it. Unlike IRunCompletionNotifier it reaches the owner
    // for every run origin (an HTTP run goes to the configured owner channel), because this
    // notice IS the review path. True only when the notice was delivered.
    public interface ICompilerRefusalNotifier
    {
        Task<bool> NotifyRefusalAsync(string runId, CompileRefusalCode code, string detail, CancellationToken ct);
    }
}
