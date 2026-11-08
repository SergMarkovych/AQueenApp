using System.Collections.Concurrent;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Acceptance;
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

        // AB#857: Idempotency-Key -> run id, the stand-in for EfRunIndex's unique index. The
        // register gate makes "key claimed" and "run visible" one step, as a commit is.
        private readonly Dictionary<string, string> _idempotencyKeys = new(StringComparer.Ordinal);
        private readonly Lock _registerGate = new();
        private readonly TimeProvider _clock;
        private readonly InMemoryInboxReceiptStore _receipts;
        private readonly Lock _transitionGate = new();

        // ADR-0021 D2: receipts is where a Register with an inboxMessageId records the
        // Goal receipt, as EfRunIndex does in the run insert's transaction.
        public InMemoryRunIndex(TimeProvider clock, InMemoryInboxReceiptStore receipts = null)
        {
            ArgumentNullException.ThrowIfNull(clock);
            _clock = clock;
            _receipts = receipts;
        }

        public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, RunMode mode = RunMode.Governed, string projectId = null, RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, TaskKind kind = TaskKind.FixBug)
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
                Source = source,
                IdempotencyKey = idempotencyKey,
                FollowsRunId = followsRunId,
                Kind = kind,
            };

            lock (_registerGate)
            {
                if (idempotencyKey is not null && _idempotencyKeys.ContainsKey(idempotencyKey))
                {
                    throw new DuplicateIdempotencyKeyException(idempotencyKey);
                }

                if (inboxMessageId is { } messageId)
                {
                    if (_receipts is null)
                    {
                        throw new InvalidOperationException("This InMemoryRunIndex has no receipt store; construct it with one to register inbound runs.");
                    }

                    if (!_receipts.TryRecord(messageId, InboxReceiptKind.Goal, record.RunId))
                    {
                        throw new DuplicateInboundMessageException(messageId);
                    }
                }

                if (idempotencyKey is not null)
                {
                    _idempotencyKeys[idempotencyKey] = record.RunId;
                }

                _runs[record.RunId] = record;
            }

            return record;
        }

        public RunRecord Get(string runId)
            => _runs.TryGetValue(runId, out var record) ? record : null;

        public RunRecord FindByIdempotencyKey(string idempotencyKey)
        {
            if (idempotencyKey is null)
            {
                return null;
            }

            lock (_registerGate)
            {
                return _idempotencyKeys.TryGetValue(idempotencyKey, out var runId) ? Get(runId) : null;
            }
        }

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

        // As EfRunIndex: the claim clears a resumed run's stop reason and end time, and the
        // pause a resumed run kept for the executor's check (AB#887).
        public bool MarkRunning(string runId)
            => Transition(runId, expected: null, record =>
            {
                record.Status = RunStatus.Running;
                record.Error = null;
                record.CompletedAt = null;
                record.ResumedPause = null;
            });

        public bool Complete(string runId, Outcome outcome)
        {
            ArgumentNullException.ThrowIfNull(outcome);
            return Transition(runId, expected: null, record =>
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
            });
        }

        public bool Fail(string runId, string error, RunStatus? expected = null)
            => Transition(runId, expected, record =>
            {
                record.Error = error;
                record.Status = RunStatus.Failed;
                record.CompletedAt = _clock.GetUtcNow();
                record.Pause = null;
                record.ResumedPause = null;
            });

        public bool MarkStopped(string runId, string reason, RunStatus? expected = null)
            => Transition(runId, expected, record =>
            {
                record.Error = reason;
                record.Status = RunStatus.Stopped;
                record.CompletedAt = _clock.GetUtcNow();
                record.Pause = null;
                record.ResumedPause = null;
            });

        public bool MarkPaused(string runId, RunPause pause)
        {
            ArgumentNullException.ThrowIfNull(pause);
            return Transition(runId, RunStatus.Running, record =>
            {
                record.Status = RunStatus.Paused;
                record.Error = null;
                record.CompletedAt = null;
                record.Pause = pause;
            });
        }

        // As EfRunIndex: the pause is kept as ResumedPause until the claim (AB#887).
        public bool ResumePaused(string runId)
            => Transition(runId, RunStatus.Paused, record =>
            {
                record.Status = RunStatus.Pending;
                record.ResumedPause = record.Pause;
                record.Pause = null;
                record.ResumedAt = _clock.GetUtcNow();
            });

        public bool ReturnToPaused(string runId)
            => Transition(runId, RunStatus.Pending, record => record.ResumedPause is not null, record =>
            {
                record.Status = RunStatus.Paused;
                record.Pause = record.ResumedPause;
                record.ResumedPause = null;
            });

        public bool TryCountResume(string runId, int maxResumes)
        {
            if (!_runs.TryGetValue(runId, out var record))
            {
                return false;
            }

            lock (_transitionGate)
            {
                if (record.ResumeCount >= maxResumes)
                {
                    return false;
                }

                record.ResumeCount++;
                return true;
            }
        }

        public bool RecordAcceptance(string runId, RunAcceptanceSummary summary, bool onlyIfUnrecorded = false)
        {
            if (!_runs.TryGetValue(runId, out var record))
            {
                return false;
            }

            lock (_transitionGate)
            {
                if (onlyIfUnrecorded && record.Acceptance is not null)
                {
                    return false;
                }

                record.Acceptance = summary;
            }

            return true;
        }

        public bool RecordShip(string runId, RunShip ship, ShipState? expected)
        {
            ArgumentNullException.ThrowIfNull(ship);
            if (!_runs.TryGetValue(runId, out var record))
            {
                return false;
            }

            lock (_transitionGate)
            {
                if (record.Ship?.State != expected)
                {
                    return false;
                }

                record.Ship = ship;
            }

            return true;
        }

        // The in-memory compare-and-swap: one lock makes the status check and the write a
        // single step, the same guarantee EfRunIndex gets from a conditioned UPDATE.
        private bool Transition(string runId, RunStatus? expected, Action<RunRecord> apply)
            => Transition(runId, expected, static _ => true, apply);

        // As above, also conditioned on the record (as EfRunIndex adds a column condition).
        private bool Transition(string runId, RunStatus? expected, Func<RunRecord, bool> condition, Action<RunRecord> apply)
        {
            if (expected is { } status)
            {
                RunIndexTransitions.EnsureExpectable(status);
            }

            if (!_runs.TryGetValue(runId, out var record))
            {
                return false;
            }

            lock (_transitionGate)
            {
                var matches = expected is { } exact
                    ? RunIndexTransitions.Matches(exact, record.Status, record.Error)
                    : RunInterruption.IsLive(record.Status, record.Error);
                if (!matches || !condition(record))
                {
                    return false;
                }

                apply(record);
                return true;
            }
        }
    }
}
