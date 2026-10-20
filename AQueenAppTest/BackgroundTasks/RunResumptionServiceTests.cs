using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#537: on host startup, RunResumptionService re-enqueues runs that were
    // interrupted by a previous shutdown/kill so the executor re-drives them via
    // the AB#528 journal replay. The resumable predicate is the load-bearing logic:
    //   (Status == Running) OR (Status == Stopped AND Error == "Interrupted")
    //   AND journal.jsonl exists AND outcome.json does NOT exist.
    // Terminal runs (Succeeded/Failed), owner-stops, never-started runs (no journal),
    // and already-finished runs (outcome present) must NOT be re-enqueued — a spurious
    // resume would re-drive a completed run at every host startup.
    [TestClass]
    public class RunResumptionServiceTests
    {
        private string _runsRoot;
        private RunStore _store;
        private SeedableIndex _index;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-resume-{Guid.NewGuid():N}");
            _store = new RunStore(_runsRoot);
            _index = new SeedableIndex();
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task Scan_EnqueuesOnlyResumableRuns()
        {
            // Retrieve — one run per scenario, seeded into the index + run tree.
            var running = await Seed(RunStatus.Running, error: null, journal: true, outcome: false).ConfigureAwait(false);
            var interrupted = await Seed(RunStatus.Stopped, "Interrupted", journal: true, outcome: false).ConfigureAwait(false);
            var ownerStopped = await Seed(RunStatus.Stopped, "Stopped", journal: true, outcome: false).ConfigureAwait(false);
            var succeeded = await Seed(RunStatus.Succeeded, null, journal: true, outcome: true).ConfigureAwait(false);
            var failed = await Seed(RunStatus.Failed, "boom", journal: true, outcome: false).ConfigureAwait(false);
            var runningNoJournal = await Seed(RunStatus.Running, null, journal: false, outcome: false).ConfigureAwait(false);
            var runningHasOutcome = await Seed(RunStatus.Running, null, journal: true, outcome: true).ConfigureAwait(false);

            var queue = new RunQueue();

            // Capture — run the one-shot startup scan, then drain everything queued.
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            // Assert — exactly the two genuinely-mid-flight runs, nothing else.
            CollectionAssert.AreEquivalent(
                new[] { running, interrupted },
                enqueued,
                "Only Running and Stopped+Interrupted runs with a journal and no outcome are resumable.");
            CollectionAssert.DoesNotContain(enqueued, ownerStopped, "Owner-requested stop must not resume.");
            CollectionAssert.DoesNotContain(enqueued, succeeded, "A succeeded run must not resume.");
            CollectionAssert.DoesNotContain(enqueued, failed, "A failed run must not resume.");
            CollectionAssert.DoesNotContain(enqueued, runningNoJournal, "A run that never started (no journal) must not resume.");
            CollectionAssert.DoesNotContain(enqueued, runningHasOutcome, "A run with an outcome (finished) must not resume.");
        }

        [TestMethod]
        public async Task Scan_EmptyJournalRun_IsStillResumable()
        {
            // A run whose journal exists but holds no steps yet is mid-flight: it
            // started, was interrupted before journaling anything, and re-driving from
            // step 1 (nothing to replay) is correct.
            var runId = Ulid.New();
            _index.Add(runId.Value, RunStatus.Running, error: null);
            Directory.CreateDirectory(_store.RunDirectory(runId));
            await File.WriteAllTextAsync(Path.Combine(_store.RunDirectory(runId), "journal.jsonl"), string.Empty).ConfigureAwait(false);

            var queue = new RunQueue();
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            Assert.AreEqual(1, enqueued.Count);
            Assert.AreEqual(runId.Value, enqueued[0]);
        }

        [TestMethod]
        public async Task Scan_NoResumableRuns_EnqueuesNothing()
        {
            await Seed(RunStatus.Succeeded, null, journal: true, outcome: true).ConfigureAwait(false);
            await Seed(RunStatus.Stopped, "Stopped", journal: true, outcome: false).ConfigureAwait(false);

            var queue = new RunQueue();
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            Assert.AreEqual(0, enqueued.Count, "No mid-flight run means nothing is re-enqueued.");
        }

        [TestMethod]
        public async Task Scan_EnqueuesEachCandidateExactlyOnce()
        {
            var a = await Seed(RunStatus.Running, null, journal: true, outcome: false).ConfigureAwait(false);
            var b = await Seed(RunStatus.Stopped, "Interrupted", journal: true, outcome: false).ConfigureAwait(false);

            var queue = new RunQueue();
            await Build(queue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainAsync(queue).ConfigureAwait(false);

            Assert.AreEqual(2, enqueued.Count, "Each candidate is enqueued exactly once per startup scan.");
            CollectionAssert.AreEquivalent(new[] { a, b }, enqueued);
        }

        // Re-resume safety: after a host restarts AGAIN mid-resume, the run is still
        // Running / has-journal / no-outcome, so a second scan re-enqueues it. The
        // journal replay makes the re-drive idempotent (proven by IdeAntDurabilityTests),
        // so re-resuming is correct, not a special case.
        [TestMethod]
        public async Task Scan_RunStillMidFlight_ResumesAgainOnNextStartup()
        {
            var runId = await Seed(RunStatus.Running, null, journal: true, outcome: false).ConfigureAwait(false);

            var firstQueue = new RunQueue();
            await Build(firstQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(1, (await DrainAsync(firstQueue).ConfigureAwait(false)).Count);

            // Simulate a second restart with a fresh queue; index + disk state unchanged.
            var secondQueue = new RunQueue();
            await Build(secondQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var second = await DrainAsync(secondQueue).ConfigureAwait(false);

            Assert.AreEqual(1, second.Count, "A still-mid-flight run is re-resumed on the next startup.");
            Assert.AreEqual(runId, second[0]);
        }

        // AB#729: a resumed run is re-bound to its project channel by reverse-mapping
        // its persisted WorkingDir through ProjectChannels, so its outbound (approval /
        // notify) keeps going to the project channel after a host restart instead of
        // falling back to the single configured channel.
        [TestMethod]
        public async Task Resume_RebindsChannelFromWorkingDir()
        {
            // Retrieve — a mid-flight run persisted with WorkingDir D:\Git\Comms.
            var runId = await Seed(RunStatus.Running, null, journal: true, outcome: false, workingDir: @"D:\Git\Comms")
                .ConfigureAwait(false);
            var channelMap = new RunChannelMap();
            var options = new InboxConsumerOptions
            {
                ProjectChannels = new(StringComparer.Ordinal)
                {
                    ["comms"] = @"D:\Git\Comms",
                    ["aqueen"] = @"D:\Git\AQueenApp",
                },
            };

            // Capture
            await Build(new RunQueue(), channelMap, options).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — the resumed run is bound back to its project channel.
            Assert.AreEqual("comms", channelMap.Get(runId), "A resumed run must re-bind to its project channel.");
        }

        // AB#744: a run persisted with an explicit ChannelId restores to THAT channel,
        // beating the WorkingDir reverse-map. Here the persisted channel ("comms")
        // differs from what the reverse-map would produce for the WorkingDir
        // (D:\Git\AQueenApp -> "aqueen"), so this proves the persisted value wins.
        [TestMethod]
        public async Task Resume_RestoresPersistedChannelId()
        {
            // Retrieve — a mid-flight run whose persisted ChannelId ("comms") does NOT
            // match its WorkingDir's reverse-mapped channel ("aqueen").
            var runId = await Seed(
                    RunStatus.Running, null, journal: true, outcome: false,
                    workingDir: @"D:\Git\AQueenApp", channelId: "comms")
                .ConfigureAwait(false);
            var channelMap = new RunChannelMap();
            var options = new InboxConsumerOptions
            {
                ProjectChannels = new(StringComparer.Ordinal)
                {
                    ["comms"] = @"D:\Git\Comms",
                    ["aqueen"] = @"D:\Git\AQueenApp",
                },
            };

            // Capture
            await Build(new RunQueue(), channelMap, options).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — the persisted channel wins over the WorkingDir reverse-map.
            Assert.AreEqual("comms", channelMap.Get(runId),
                "A persisted ChannelId must be restored exactly, not inferred from WorkingDir.");
        }

        // AB#729: a run whose WorkingDir matches no ProjectChannels entry (started in
        // DefaultWorkingDir) has no project channel to restore — it stays unbound and
        // correctly falls back to the configured single channel.
        [TestMethod]
        public async Task Resume_UnmappedWorkingDir_LeavesChannelUnbound()
        {
            // Retrieve — a run whose dir is not in the map.
            var runId = await Seed(RunStatus.Running, null, journal: true, outcome: false, workingDir: @"D:\Git\Other")
                .ConfigureAwait(false);
            var channelMap = new RunChannelMap();
            var options = new InboxConsumerOptions
            {
                ProjectChannels = new(StringComparer.Ordinal) { ["comms"] = @"D:\Git\Comms" },
            };

            // Capture
            await Build(new RunQueue(), channelMap, options).StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert — no binding restored.
            Assert.IsNull(channelMap.Get(runId), "An unmapped working dir must leave the run unbound.");
        }

        private RunResumptionService Build(RunQueue queue, IRunChannelMap channelMap = null, InboxConsumerOptions options = null)
            => new(
                _index,
                _store,
                queue,
                channelMap ?? new RunChannelMap(),
                Options.Create(options ?? new InboxConsumerOptions()),
                NullLogger<RunResumptionService>.Instance);

        private async Task<string> Seed(RunStatus status, string error, bool journal, bool outcome, string workingDir = "wd", string channelId = null)
        {
            var runId = Ulid.New();
            _index.Add(runId.Value, status, error, workingDir, channelId);
            var dir = _store.RunDirectory(runId);
            Directory.CreateDirectory(dir);
            if (journal)
            {
                await File.WriteAllTextAsync(Path.Combine(dir, "journal.jsonl"), "{}\n").ConfigureAwait(false);
            }

            if (outcome)
            {
                await File.WriteAllTextAsync(Path.Combine(dir, "outcome.json"), "{}").ConfigureAwait(false);
            }

            return runId.Value;
        }

        // The startup scan enqueues synchronously before we drain, so every queued id
        // is already buffered. The unbounded channel never completes, so we drain under
        // a short timeout: ReadAllAsync surfaces buffered items, then the cancellation
        // (no further item) ends the loop via OperationCanceledException.
        private static async Task<List<string>> DrainAsync(RunQueue queue)
        {
            var result = new List<string>();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                await foreach (var id in queue.DequeueAllAsync(cts.Token).ConfigureAwait(false))
                {
                    result.Add(id);
                }
            }
            catch (OperationCanceledException)
            {
            }
            return result;
        }

        // Test index seeded with arbitrary (runId, status, error) tuples — mirrors the
        // states production transitions produce, without driving the full lifecycle.
        private sealed class SeedableIndex : IRunIndex
        {
            private readonly List<RunRecord> _records = [];

            public void Add(string runId, RunStatus status, string error, string workingDir = "wd", string channelId = null)
                => _records.Add(new RunRecord
                {
                    RunId = runId,
                    Goal = "goal",
                    WorkingDir = workingDir,
                    ChannelId = channelId,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Status = status,
                    Error = error,
                });

            public IReadOnlyList<RunRecord> GetAll() => _records;

            public RunRecord Get(string runId) => _records.Find(r => r.RunId == runId);

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, AQueen.Types.Enums.RunMode mode = AQueen.Types.Enums.RunMode.Governed, string projectId = null)
                => throw new NotSupportedException();

            public void MarkRunning(string runId) => throw new NotSupportedException();

            public void Complete(string runId, Outcome outcome) => throw new NotSupportedException();

            public void Fail(string runId, string error) => throw new NotSupportedException();

            public void MarkStopped(string runId, string reason) => throw new NotSupportedException();
        }
    }
}
