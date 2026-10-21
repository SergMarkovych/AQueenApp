using AQueen.App.Data.Runs;
using AQueen.Messages;

namespace AQueen.App.BackgroundTasks
{
    // The status / verdict a completion notice carries for a run already recorded as
    // finished, the same shape the executor reports for each terminal state.
    internal static class RunCompletionReport
    {
        internal static (string Status, string Verdict) For(RunRecord record) => record.Status switch
        {
            RunStatus.Stopped => (record.Error ?? RunInterruption.StoppedReason, null),
            RunStatus.Failed => (nameof(RunStatus.Failed), record.Error),
            _ => (record.Status.ToString(), record.Outcome?.CriticNotes),
        };
    }
}
