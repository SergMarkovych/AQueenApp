using AQueen.App.BackgroundTasks;

namespace AQueen.Tests.TestBase
{
    // An IRunCompletionNotifier for tests that do not exercise owner feedback.
    internal static class CompletionNotifiers
    {
        public static IRunCompletionNotifier None { get; } = new NoneNotifier();

        private sealed class NoneNotifier : IRunCompletionNotifier
        {
            public void Register(string aqueenRunId, string goal)
            {
            }

            public Task NotifyCompletedAsync(string aqueenRunId, string status, string verdict, CancellationToken ct)
                => Task.CompletedTask;
        }
    }
}
