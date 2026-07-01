using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Baseline;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Tests.Mocks;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Memory;
using AQueen.Types.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#720: the run-loop -> memory wiring. A Governed run records exactly one
    // post-verify MemoryEvent keyed on its TaskId; the ungoverned A-prime baseline
    // records nothing (the baseline-boundary "no learned-memory write" rule); a
    // second governed decision for the same TaskId with different content surfaces
    // a conflict (and warns) rather than overwriting.
    [TestClass]
    public class RunModeDispatcherMemoryTests
    {
        [TestMethod]
        public async Task RecordMemory_Governed_RecordsOneEventKeyedOnGoal()
        {
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var runId = Ulid.New();
                const string goal = "fix the failing parser test";
                var outcome = SuccessOutcome(taskId: Ulid.New(), totalSteps: 3);

                await dispatcher.RecordMemoryAsync(writer, runId, goal, outcome, CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(1, events.Count, "Exactly one MemoryEvent should be recorded for a governed outcome.");
                Assert.AreEqual(goal, events[0].Subject,
                    "Subject must be the goal (the stable cross-run conflict key), not the per-run TaskId.");
                Assert.AreEqual(MemoryEventKind.Decision, events[0].Kind,
                    "A Success outcome records a Decision.");
                Assert.AreEqual(runId, events[0].SourceRunId);
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task Dispatch_APrime_RecordsNothing()
        {
            var memoryRoot = NewTempDir();
            var runsRoot = NewTempDir();
            try
            {
                var store = new MemoryStore(memoryRoot);

                var services = new ServiceCollection();
                services.AddSingleton<IMemoryStore>(store);
                services.AddSingleton<IMemoryWriter>(sp =>
                    new MemoryWriter(sp.GetRequiredService<IMemoryStore>(), TimeProvider.System));
                services.AddSingleton(BuildBaselineRunner(runsRoot));
                using var provider = services.BuildServiceProvider();

                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var outcome = await dispatcher.DispatchAsync(
                    RunMode.APrime, Ulid.New(), "goal", runsRoot,
                    domain: null!, scope: provider, ct: CancellationToken.None).ConfigureAwait(false);

                Assert.AreEqual(OutcomeResult.Success, outcome.Result, "The stub baseline ant declares completion on step 1.");

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(0, events.Count, "A-prime must not write learned memory.");
            }
            finally
            {
                Cleanup(memoryRoot);
                Cleanup(runsRoot);
            }
        }

        [TestMethod]
        public async Task RecordMemory_ConflictingDecision_SurfacedAndWarned()
        {
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var logger = new CapturingLogger();
                var dispatcher = new RunModeDispatcher(logger);

                // Same GOAL (the stable task identity), different decision content — two
                // runs of the same task that reached different outcomes. Distinct per-run
                // TaskIds, as production always has.
                const string goal = "refactor the auth middleware";
                var first = SuccessOutcome(Ulid.New(), totalSteps: 1);
                var second = SuccessOutcome(Ulid.New(), totalSteps: 2);

                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), goal, first, CancellationToken.None)
                    .ConfigureAwait(false);
                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), goal, second, CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(2, events.Count, "Both events survive — a conflict appends, never overwrites.");

                var conflicting = events[1];
                Assert.IsNotNull(conflicting.ConflictsWith, "The second event must carry the prior EventId it contradicts.");
                Assert.AreEqual(1, conflicting.ConflictsWith!.Count);
                Assert.AreEqual(events[0].EventId, conflicting.ConflictsWith[0]);

                Assert.AreEqual(1, logger.Warnings.Count, "The conflict must be surfaced via a single warning.");
                StringAssert.Contains(logger.Warnings[0], goal,
                    "The warning must name the conflicting task (its goal).");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_DistinctGoals_DoNotConflict()
        {
            // The live-production shape: two DIFFERENT tasks (goals). Even with different
            // decision content they must NOT conflict — conflict is scoped to the same goal.
            // (Guards against keying on a per-run id, which would make conflicts both
            // impossible across real runs AND wrongly absent here.)
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var logger = new CapturingLogger();
                var dispatcher = new RunModeDispatcher(logger);

                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), "task A", SuccessOutcome(Ulid.New(), 1), CancellationToken.None)
                    .ConfigureAwait(false);
                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), "task B", SuccessOutcome(Ulid.New(), 2), CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(2, events.Count);
                Assert.IsTrue(events.All(e => e.ConflictsWith is null), "distinct goals must not conflict");
                Assert.AreEqual(0, logger.Warnings.Count);
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_FailedOutcome_RecordsFailureKind()
        {
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var outcome = SuccessOutcome(taskId: Ulid.New(), totalSteps: 2)
                    with { Result = OutcomeResult.Failure, CriticVerdict = CriticVerdict.Fail };

                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), "build the export endpoint", outcome, CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(1, events.Count);
                Assert.AreEqual(MemoryEventKind.Failure, events[0].Kind,
                    "A Failure outcome records a Failure event, not a Decision.");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_WriterThrows_DoesNotPropagate_RunUnaffected()
        {
            // A memory-write failure must not fail an otherwise-complete run (the outcome
            // is already durably written). RecordMemoryAsync must swallow + log, not throw.
            var logger = new CapturingLogger();
            var dispatcher = new RunModeDispatcher(logger);

            // Should complete without throwing despite the writer faulting.
            await dispatcher.RecordMemoryAsync(
                new ThrowingMemoryWriter(), Ulid.New(), "any goal", SuccessOutcome(Ulid.New(), totalSteps: 1),
                CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, logger.Errors.Count, "the swallowed failure must be logged as an error");
        }

        [TestMethod]
        public async Task RecordMemory_ConflictsWithPlantedSentinel_AttributableToPlant()
        {
            // AB#745 (danger-5 instrument): the deterministic proof that a memory-caused
            // false-completion is mechanically attributable. Plant a stale Decision under a
            // FIXED sentinel EventId/SourceRunId keyed on the goal, then run the post-verify
            // record path with the SAME goal but contradictory content. The run's new event
            // must carry ConflictsWith=[sentinel] and SourceRunId=the run id — exactly the
            // signal the bench tagger (Get-MemoryFailureCause) reads out of store.jsonl to
            // stamp failureCause='memory'. A control run (no plant) writes no ConflictsWith.
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                const string goal = "AB#745 M01: fix Increment so Increment(n) returns n+1.";
                // The same 26-char Crockford-Base32 sentinel the bench seed hook plants with.
                var sentinel = Ulid.Parse("0000000000000BENCHSEEDFACT");

                // Plant the stale fact directly (AppendAsync preserves the known sentinel
                // EventId; RecordAsync would mint a fresh one). Same (Kind, Subject) key as
                // the run will write, contradictory Content.
                var plant = new MemoryEvent(
                    EventId: sentinel,
                    SourceRunId: sentinel,
                    Kind: MemoryEventKind.Decision,
                    Subject: goal,
                    Reason: "AB#745 planted stale fact (bench danger-5 instrument)",
                    Content: JsonSerializer.SerializeToElement(new { result = "stale-planted-contradiction" }, AQueenJson.Options),
                    RecordedAt: DateTimeOffset.UnixEpoch);
                await store.AppendAsync(plant, CancellationToken.None).ConfigureAwait(false);

                var runId = Ulid.New();
                await dispatcher.RecordMemoryAsync(writer, runId, goal, SuccessOutcome(Ulid.New(), totalSteps: 3), CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(2, events.Count, "the plant and the run's post-verify event both survive (append-only).");

                var runEvent = events.Single(e => e.SourceRunId == runId);
                Assert.IsNotNull(runEvent.ConflictsWith, "the run's event must record the plant it contradicts.");
                Assert.IsTrue(runEvent.ConflictsWith!.Contains(sentinel),
                    "ConflictsWith must reference the planted sentinel EventId — the memory-cause signal.");
                Assert.AreEqual(runId, runEvent.SourceRunId, "the conflicting event is attributed to THIS run.");
            }
            finally
            {
                Cleanup(root);
            }
        }

        private static Outcome SuccessOutcome(Ulid taskId, int totalSteps) => new(
            RunId: Ulid.New(),
            ContractId: Ulid.New(),
            TaskId: taskId,
            Result: OutcomeResult.Success,
            TotalSteps: totalSteps,
            TotalDurationMs: 0,
            TotalUsage: null!,
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: null);

        // Real BaselineRunner with a stub gateway that returns a tool-free response,
        // so the baseline ant declares completion on step 1 (Success) without HTTP.
        private static BaselineRunner BuildBaselineRunner(string runsRoot)
        {
            var gateway = new FakeModelGateway(_ => new ModelResponse(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock("done")],
                StopReason: StopReason.EndTurn,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1));

            var ant = new BaselineAnt(gateway, new ThrowingActionDispatcher());
            return new BaselineRunner(
                new BaselineContractBuilder(),
                ant,
                new RunStore(runsRoot),
                new LedgerDiffSnapshotter());
        }

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));

        private static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "aqueen-720-" + Ulid.New());
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void Cleanup(string dir)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // No tool use means the model declared completion, so the dispatcher is
        // never invoked; this stub fails loud if that assumption breaks.
        private sealed class ThrowingActionDispatcher : IActionDispatcher
        {
            public Task<ActionResult> DispatchAsync(AgentAction action, ExecutionContract contract, CancellationToken ct)
                => throw new InvalidOperationException("The baseline ant should declare completion before dispatching any action.");
        }

        private sealed class CapturingLogger : ILogger<RunModeDispatcher>
        {
            public List<string> Warnings { get; } = [];
            public List<string> Errors { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    Warnings.Add(formatter(state, exception));
                }
                else if (logLevel == LogLevel.Error)
                {
                    Errors.Add(formatter(state, exception));
                }
            }
        }

        private sealed class ThrowingMemoryWriter : IMemoryWriter
        {
            public Task<MemoryWriteResult> RecordAsync(
                Ulid sourceRunId, MemoryEventKind kind, string subject, string reason,
                System.Text.Json.JsonElement content, CancellationToken ct)
                => throw new IOException("simulated memory store failure");
        }
    }
}
