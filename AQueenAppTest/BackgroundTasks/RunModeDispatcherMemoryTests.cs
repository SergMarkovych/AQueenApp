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
                var phaseRecorder = new RunPhaseRecorder(
                    new RunStore(runsRoot), TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
                services.AddSingleton<IRunPhaseRecorder>(phaseRecorder);
                services.AddSingleton(BuildBaselineRunner(runsRoot, phaseRecorder));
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

        // AB#812: A-prime never enters Memory (it writes no learned memory) but is
        // marked Finished once its outcome is final.
        [TestMethod]
        public async Task Dispatch_APrime_RecordsFinishedWithoutMemoryPhase()
        {
            var runsRoot = NewTempDir();
            try
            {
                // Retrieve
                var runStore = new RunStore(runsRoot);
                var phaseRecorder = new RunPhaseRecorder(runStore, TimeProvider.System, NullLogger<RunPhaseRecorder>.Instance);
                var services = new ServiceCollection();
                services.AddSingleton<IRunPhaseRecorder>(phaseRecorder);
                services.AddSingleton(BuildBaselineRunner(runsRoot, phaseRecorder));
                using var provider = services.BuildServiceProvider();
                var runId = Ulid.New();

                // Capture
                await new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance).DispatchAsync(
                    RunMode.APrime, runId, "goal", runsRoot,
                    domain: null!, scope: provider, ct: CancellationToken.None).ConfigureAwait(false);

                // Assert
                var progress = runStore.TryReadProgress(runId);
                Assert.IsNotNull(progress);
                CollectionAssert.AreEqual(
                    new[] { RunPhase.Planning, RunPhase.Acting, RunPhase.Diff, RunPhase.Finished },
                    progress.History.Select(m => m.Phase).ToArray());
            }
            finally
            {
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
        public async Task RecordMemory_WriterThrows_ReturnsFailureType()
        {
            var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

            var failure = await dispatcher.RecordMemoryAsync(
                new ThrowingMemoryWriter(), Ulid.New(), "any goal", SuccessOutcome(Ulid.New(), totalSteps: 1),
                CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(nameof(IOException), failure);
        }

        [TestMethod]
        public async Task RecordMemory_WriteSucceeds_ReturnsNull()
        {
            var root = NewTempDir();
            try
            {
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var failure = await dispatcher.RecordMemoryAsync(
                    new MemoryWriter(new MemoryStore(root), TimeProvider.System), Ulid.New(), "any goal",
                    SuccessOutcome(Ulid.New(), totalSteps: 1), CancellationToken.None).ConfigureAwait(false);

                Assert.IsNull(failure);
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_WriterCancelled_Propagates()
        {
            var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

            await Assert.ThrowsAsync<OperationCanceledException>(() => dispatcher.RecordMemoryAsync(
                new CancelledMemoryWriter(), Ulid.New(), "any goal", SuccessOutcome(Ulid.New(), totalSteps: 1),
                CancellationToken.None)).ConfigureAwait(false);
        }

        // AB#774: a verdict lifted by a memory outage is tagged with the outage reason, so a
        // later recall can tell infrastructure-driven Concerns from task learning.
        [TestMethod]
        public async Task RecordMemory_MemoryUnavailableOutcome_TagsContentWithReason()
        {
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);
                var outcome = SuccessOutcome(Ulid.New(), totalSteps: 2) with
                {
                    CriticVerdict = CriticVerdict.Concerns,
                    MemoryUnavailableReason = nameof(IOException),
                };

                await dispatcher.RecordMemoryAsync(
                    new MemoryWriter(store, TimeProvider.System), Ulid.New(), "tag the outage", outcome, CancellationToken.None)
                    .ConfigureAwait(false);

                var content = (await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false)).Single().Content;
                Assert.AreEqual(nameof(IOException), content.GetProperty("memoryUnavailable").GetString());
                Assert.AreEqual("Concerns", content.GetProperty("criticVerdict").GetString());
                var raw = content.GetRawText();
                Assert.IsTrue(
                    raw.IndexOf("memoryUnavailable", StringComparison.Ordinal) < raw.IndexOf("failedCriteria", StringComparison.Ordinal),
                    "the tag must sit ahead of the variable-length criteria so recall truncation keeps it");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_MemoryAvailable_OmitsMemoryUnavailable()
        {
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                await dispatcher.RecordMemoryAsync(
                    new MemoryWriter(store, TimeProvider.System), Ulid.New(), "clean run", SuccessOutcome(Ulid.New(), totalSteps: 1),
                    CancellationToken.None).ConfigureAwait(false);

                var content = (await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false)).Single().Content;
                Assert.IsFalse(content.TryGetProperty("memoryUnavailable", out _),
                    "absence over fallback: a run with memory available carries no tag");
            }
            finally
            {
                Cleanup(root);
            }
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

        // AB#772: the recorded content must carry the LESSON, not just the outcome —
        // which criteria failed and what stopped the run. Both are machine-generated
        // (ids + a StopCondition enum), so they add signal without adding an
        // agent-authored-text injection channel.
        [TestMethod]
        public async Task RecordMemory_FailedCriteria_RecordsFailingIdsInContractOrder()
        {
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var outcome = SuccessOutcome(Ulid.New(), totalSteps: 7) with
                {
                    Result = OutcomeResult.Stopped,
                    CriticVerdict = CriticVerdict.Fail,
                    SuccessCriteria =
                    [
                        new CriterionResult("c-tests-green", CriterionStatus.Fail),
                        new CriterionResult("c-builds", CriterionStatus.Pass),
                        new CriterionResult("c-no-todo", CriterionStatus.Fail),
                    ],
                    FailureHandling = MinimalFailure(StopCondition.MaxStepsExceeded),
                };

                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), "make the suite green", outcome, CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                var content = events.Single().Content;

                CollectionAssert.AreEqual(
                    new[] { "c-tests-green", "c-no-todo" },
                    FailedCriteria(content),
                    "Only failing criterion ids are recorded, in contract order (array order is significant to canonicalization).");
                Assert.AreEqual("Stopped", content.GetProperty("result").GetString());
                Assert.AreEqual("Fail", content.GetProperty("criticVerdict").GetString());
                Assert.AreEqual(7, content.GetProperty("totalSteps").GetInt32());
                Assert.AreEqual("MaxStepsExceeded", content.GetProperty("stopCondition").GetString(),
                    "The StopCondition names WHY the run stopped — the other half of the lesson.");

                var raw = content.GetRawText();
                Assert.IsTrue(
                    raw.IndexOf("failedCriteria", StringComparison.Ordinal) > raw.IndexOf("totalSteps", StringComparison.Ordinal),
                    "The original three fields must serialize FIRST so they survive the recall renderer's content truncation.");

                Assert.IsFalse(raw.Contains("criticNotes", StringComparison.OrdinalIgnoreCase),
                    "CriticNotes is deliberately excluded: LLM-authored free text would open an injection channel into future prompts.");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_SuccessfulRun_RecordsEmptyFailedCriteria()
        {
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                await dispatcher.RecordMemoryAsync(
                    writer, Ulid.New(), "add the health endpoint", SuccessOutcome(Ulid.New(), totalSteps: 2), CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                var content = events.Single().Content;

                Assert.IsTrue(content.TryGetProperty("failedCriteria", out var failed),
                    "failedCriteria is always present (an empty array), so a reader never has to distinguish absent from none.");
                Assert.AreEqual(0, failed.GetArrayLength(), "A run with no failing criteria records none.");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_NoFailureHandling_OmitsStopCondition()
        {
            // Absence over fallback: a run that never failed has no StopCondition, so the
            // property is omitted entirely rather than emitted as null/"None".
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var outcome = SuccessOutcome(Ulid.New(), totalSteps: 1);
                Assert.IsNull(outcome.FailureHandling, "precondition: this outcome carries no FailureHandling");

                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), "rename the config key", outcome, CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.IsFalse(events.Single().Content.TryGetProperty("stopCondition", out _),
                    "stopCondition must be absent, not a null or placeholder value.");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_ManyFailedCriteria_CapsAtTen()
        {
            // The recall renderer truncates content; an unbounded criteria list would push
            // the result/verdict/steps fields past the cut.
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var outcome = SuccessOutcome(Ulid.New(), totalSteps: 30) with
                {
                    Result = OutcomeResult.Failure,
                    CriticVerdict = CriticVerdict.Fail,
                    SuccessCriteria = [.. Enumerable.Range(1, 14).Select(i => new CriterionResult($"c-{i:00}", CriterionStatus.Fail))],
                    FailureHandling = MinimalFailure(StopCondition.VerificationFailed),
                };

                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), "migrate the schema", outcome, CancellationToken.None)
                    .ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                var recorded = FailedCriteria(events.Single().Content);

                Assert.AreEqual(10, recorded.Length, "At most ten failing criterion ids are recorded.");
                CollectionAssert.AreEqual(
                    new[] { "c-01", "c-02", "c-03", "c-04", "c-05", "c-06", "c-07", "c-08", "c-09", "c-10" },
                    recorded,
                    "The cap keeps the FIRST ten, deterministically.");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_SameOutcomeTwice_SerializesIdentically()
        {
            // Determinism is load-bearing: the writer canonicalizes content to detect
            // conflicts, so a non-deterministic ordering would manufacture phantom conflicts.
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var dispatcher = new RunModeDispatcher(NullLogger<RunModeDispatcher>.Instance);

                var outcome = SuccessOutcome(Ulid.New(), totalSteps: 5) with
                {
                    Result = OutcomeResult.Failure,
                    CriticVerdict = CriticVerdict.Fail,
                    SuccessCriteria =
                    [
                        new CriterionResult("c-beta", CriterionStatus.Fail),
                        new CriterionResult("c-alpha", CriterionStatus.Fail),
                    ],
                    FailureHandling = MinimalFailure(StopCondition.ContractViolated),
                };

                const string goal = "wire the retry policy";
                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), goal, outcome, CancellationToken.None).ConfigureAwait(false);
                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), goal, outcome, CancellationToken.None).ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(2, events.Count);
                Assert.AreEqual(events[0].Content.GetRawText(), events[1].Content.GetRawText(),
                    "The same Outcome must serialize byte-identically every time.");
                Assert.IsTrue(events.All(e => e.ConflictsWith is null),
                    "Identical content is not a contradiction — a non-deterministic order would show up here as a phantom conflict.");
            }
            finally
            {
                Cleanup(root);
            }
        }

        [TestMethod]
        public async Task RecordMemory_SameGoalDifferentFailedCriteria_SurfacesConflict()
        {
            // Proves the writer's canonicalization still discriminates once the content
            // carries a nested array (it sorts object keys but preserves array order).
            var root = NewTempDir();
            try
            {
                var store = new MemoryStore(root);
                var writer = new MemoryWriter(store, TimeProvider.System);
                var logger = new CapturingLogger();
                var dispatcher = new RunModeDispatcher(logger);

                const string goal = "harden the upload handler";
                var first = FailedOutcome(StopCondition.VerificationFailed, "c-tests-green");
                var second = FailedOutcome(StopCondition.VerificationFailed, "c-no-secrets");

                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), goal, first, CancellationToken.None).ConfigureAwait(false);
                await dispatcher.RecordMemoryAsync(writer, Ulid.New(), goal, second, CancellationToken.None).ConfigureAwait(false);

                var events = await store.ReadAllAsync(CancellationToken.None).ConfigureAwait(false);
                Assert.AreEqual(2, events.Count);
                Assert.IsNotNull(events[1].ConflictsWith,
                    "Two same-goal runs failing on DIFFERENT criteria contradict each other.");
                Assert.AreEqual(events[0].EventId, events[1].ConflictsWith![0]);
                Assert.AreEqual(1, logger.Warnings.Count);
            }
            finally
            {
                Cleanup(root);
            }
        }

        private static string[] FailedCriteria(JsonElement content) =>
            [.. content.GetProperty("failedCriteria").EnumerateArray().Select(e => e.GetString()!)];

        private static Outcome FailedOutcome(StopCondition stopCondition, params string[] failedCriterionIds) =>
            SuccessOutcome(Ulid.New(), totalSteps: 4) with
            {
                Result = OutcomeResult.Failure,
                CriticVerdict = CriticVerdict.Fail,
                SuccessCriteria = [.. failedCriterionIds.Select(id => new CriterionResult(id, CriterionStatus.Fail))],
                FailureHandling = MinimalFailure(stopCondition),
            };

        private static FailureHandling MinimalFailure(StopCondition stopCondition) => new(
            StopCondition: stopCondition,
            CapturedObservedState: new Observation("v1-ide-observation", JsonDocument.Parse("{}").RootElement),
            LastActions: [],
            VerificationFailure: null,
            EnvironmentSnapshotRef: string.Empty,
            LedgerRefs: [],
            EscalationTarget: "queen",
            HealerCandidate: false);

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
        private static BaselineRunner BuildBaselineRunner(string runsRoot, IRunPhaseRecorder phaseRecorder)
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
                new LedgerDiffSnapshotter(),
                phaseRecorder);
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

        private sealed class CancelledMemoryWriter : IMemoryWriter
        {
            public Task<MemoryWriteResult> RecordAsync(
                Ulid sourceRunId, MemoryEventKind kind, string subject, string reason,
                System.Text.Json.JsonElement content, CancellationToken ct)
                => throw new OperationCanceledException("shutdown");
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
