using AQueen.App.BackgroundTasks;

namespace AQueen.Tests.Business.Run
{
    // Hand-rolled IRunInputAwaiter for the facade tests (AB#805): Park() simulates a
    // run parked on an owner question; TryResolve answers it once and records the
    // answer. The real awaiter's park/resolve/timeout lifecycle is covered by
    // RunInputAwaiterTests — here only the facade's routing is under test.
    internal sealed class StubRunInputAwaiter : IRunInputAwaiter
    {
        private readonly Dictionary<string, string> _questions = new(StringComparer.Ordinal);

        public List<(string RunId, string Answer)> Resolved { get; } = [];

        public void Park(string runId, string question) => _questions[runId] = question;

        public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            => throw new NotSupportedException("The facade never parks a run; it only answers one.");

        public bool TryResolve(string runId, string answer)
        {
            if (!_questions.Remove(runId))
            {
                return false;
            }

            Resolved.Add((runId, answer));
            return true;
        }

        public bool TryResolveSingle(string answer)
            => throw new NotSupportedException("The facade always answers a specific run.");

        public bool TryGetPendingQuestion(string runId, out string question)
            => _questions.TryGetValue(runId, out question);
    }
}
