using System.Collections.Concurrent;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Data.Runs
{
    // In-memory run index. Thread-safe (the background runner and HTTP requests
    // touch it concurrently). Run records do not survive a process restart at
    // v1 — Phase E's EF-backed index makes them durable.
    public sealed class InMemoryRunIndex : IRunIndex
    {
        private readonly ConcurrentDictionary<string, RunRecord> _runs = new(StringComparer.Ordinal);
        private readonly TimeProvider _clock;

        public InMemoryRunIndex(TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(clock);
            _clock = clock;
        }

        public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null)
        {
            var record = new RunRecord
            {
                RunId = Ulid.New().Value,
                Goal = goal,
                WorkingDir = workingDir,
                ChannelId = channelId,
                CreatedAt = _clock.GetUtcNow(),
                Status = RunStatus.Pending,
                Domain = domain,
                Mode = mode,
                ProjectId = projectId,
            };
            _runs[record.RunId] = record;
            return record;
        }

        public RunRecord Get(string runId)
            => _runs.TryGetValue(runId, out var record) ? record : null;

        public IReadOnlyList<RunRecord> GetAll() => _runs.Values.OrderByDescending(r => r.CreatedAt).ToList();

        // AB#821: InMemoryProjectStore's half of archive pinning — sets the project only
        // on a run that has none, as EfProjectStore.Archive does.
        internal void PinProject(string runId, string projectId)
        {
            if (_runs.TryGetValue(runId, out var record) && record.ProjectId is null)
            {
                record.ProjectId = projectId;
            }
        }

        public void MarkRunning(string runId)
        {
            if (_runs.TryGetValue(runId, out var record))
            {
                record.Status = RunStatus.Running;
            }
        }

        public void Complete(string runId, Outcome outcome)
        {
            ArgumentNullException.ThrowIfNull(outcome);
            if (_runs.TryGetValue(runId, out var record))
            {
                record.Outcome = outcome;
                record.Status = outcome.Result switch
                {
                    OutcomeResult.Success => RunStatus.Succeeded,
                    OutcomeResult.Failure => RunStatus.Failed,
                    OutcomeResult.Stopped => RunStatus.Stopped,
                    _ => RunStatus.Failed,
                };
                record.CompletedAt = _clock.GetUtcNow();
            }
        }

        public void Fail(string runId, string error)
        {
            if (_runs.TryGetValue(runId, out var record))
            {
                record.Error = error;
                record.Status = RunStatus.Failed;
                record.CompletedAt = _clock.GetUtcNow();
            }
        }

        public void MarkStopped(string runId, string reason)
        {
            if (_runs.TryGetValue(runId, out var record))
            {
                record.Error = reason;
                record.Status = RunStatus.Stopped;
                record.CompletedAt = _clock.GetUtcNow();
            }
        }
    }
}
