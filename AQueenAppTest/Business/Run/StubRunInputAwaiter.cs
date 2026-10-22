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

        private readonly HashSet<string> _ownerOnly = new(StringComparer.Ordinal);

        public void Park(string runId, string question) => _questions[runId] = question;

        // ADR-0022 Phase 4: a compile clarify, which only the run's owner channel may answer.
        public void ParkOwnerOnly(string runId, string question)
        {
            _questions[runId] = question;
            _ownerOnly.Add(runId);
        }

        public bool IsOwnerChannelOnly(string runId) => _ownerOnly.Contains(runId);

        public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            => throw new NotSupportedException("The facade never parks a run; it only answers one.");

        public bool TryResolve(string runId, string answer)
        {
            if (_ownerOnly.Contains(runId) || !_questions.Remove(runId))
            {
                return false;
            }

            Resolved.Add((runId, answer));
            return true;
        }

        public bool TryGetPendingQuestion(string runId, out string question)
            => _questions.TryGetValue(runId, out question);
    }
}
