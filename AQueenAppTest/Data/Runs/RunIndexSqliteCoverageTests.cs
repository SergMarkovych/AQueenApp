using System.Linq;
using System.Reflection;
using AQueen.App.Data.Runs;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Data.Runs
{
    // Fitness function (AB#541): every IRunIndex method must be exercised against a
    // REAL SQLite provider, not EF-InMemory. The exercise runs through a recording
    // DispatchProxy; the completeness guard then asserts the recorded method set
    // equals the interface surface, so adding a method to IRunIndex fails this test
    // until the new method is covered against real SQLite. This catches the class of
    // bug behind AB#539 (untranslatable DateTimeOffset ORDER BY) structurally.
    [TestClass]
    public class RunIndexSqliteCoverageTests : SqliteIntegrationTestBase
    {
        [TestMethod]
        public void EveryRunIndexMethod_AgainstSqlite_IsCoveredAndDoesNotThrow()
        {
            var clock = SteppingClockFrom(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
            var real = new EfRunIndex(Factory, clock);

            var recorder = new HashSet<string>(StringComparer.Ordinal);
            var index = RecordingRunIndexProxy.Wrap(real, recorder);

            // Register separate runs so each terminal transition lands on its own run
            // (no double-terminalize), and so GetAll has > 1 row to order.
            var running = index.Register("running goal", "wd");
            var completed = index.Register("complete goal", "wd");
            var failed = index.Register("fail goal", "wd");
            var stopped = index.Register("stop goal", "wd");

            // Get — hit + miss.
            var found = index.Get(running.RunId);
            Assert.IsNotNull(found, "Get must return the registered run.");
            Assert.AreEqual(running.RunId, found.RunId);

            var missing = index.Get("nonexistent");
            Assert.IsNull(missing, "Get must return null for an unknown run id.");

            // GetAll — this is the would-be-untranslatable read (AB#539). Ordering is
            // most-recent-first; stopped was registered last, running first.
            var all = index.GetAll();
            Assert.AreEqual(4, all.Count, "GetAll must return every registered run.");
            CollectionAssert.AreEqual(
                new[] { stopped.RunId, failed.RunId, completed.RunId, running.RunId },
                all.Select(r => r.RunId).ToList(),
                "GetAll must return runs most-recent-first by CreatedAt.");

            // AB#857: a keyed run is found by its key with its follow-up lineage; the unique
            // index refuses a second run with the same key (asserted on the unproxied index,
            // whose exception the proxy would wrap).
            var keyed = index.Register("keyed goal", "wd", idempotencyKey: "key-0123456789", followsRunId: running.RunId);
            var byKey = index.FindByIdempotencyKey("key-0123456789");
            Assert.AreEqual(keyed.RunId, byKey?.RunId);
            Assert.AreEqual(running.RunId, byKey.FollowsRunId);
            Assert.IsNull(index.FindByIdempotencyKey("key-never-used"));
            Assert.ThrowsExactly<DuplicateIdempotencyKeyException>(() => real.Register("other goal", "wd", idempotencyKey: "key-0123456789"));

            // Terminal transitions, each on its own run.
            index.MarkRunning(running.RunId);
            Assert.AreEqual(RunStatus.Running, index.Get(running.RunId).Status);

            // ADR-0021 D3: a pause round-trips its columns; a resume ends the Paused status.
            var pausedAt = DateTimeOffset.Parse("2026-01-02T00:00:00Z");
            var pause = new RunPause(3, "which db?", pausedAt, pausedAt.AddDays(7), "tree");
            Assert.IsTrue(index.MarkPaused(running.RunId, pause));
            var pausedRecord = index.Get(running.RunId);
            Assert.AreEqual(RunStatus.Paused, pausedRecord.Status);
            Assert.AreEqual(pause, pausedRecord.Pause);
            Assert.IsTrue(index.ResumePaused(running.RunId));
            var resumedRecord = index.Get(running.RunId);
            Assert.AreEqual(RunStatus.Pending, resumedRecord.Status);
            Assert.IsNull(resumedRecord.Pause);

            // AB#887: the resumed run keeps its pause until the claim; a refused claim puts it
            // back to Paused on it.
            Assert.AreEqual(pause, resumedRecord.ResumedPause);
            Assert.IsTrue(index.ReturnToPaused(running.RunId));
            Assert.AreEqual(pause, index.Get(running.RunId).Pause);
            Assert.IsTrue(index.ResumePaused(running.RunId));
            index.MarkRunning(running.RunId);
            Assert.IsNull(index.Get(running.RunId).ResumedPause);
            Assert.IsFalse(index.ReturnToPaused(running.RunId));

            // AB#882: the resume count goes up to the cap and stops there.
            Assert.IsTrue(index.TryCountResume(running.RunId, 1));
            Assert.IsFalse(index.TryCountResume(running.RunId, 1));
            Assert.AreEqual(1, index.Get(running.RunId).ResumeCount);
            Assert.IsFalse(index.TryCountResume("nonexistent", 1));

            // AB#839: the acceptance summary is written before the run completes and survives it.
            var accepted = new RunAcceptanceSummary(AcceptanceVerdict.Accepted, RunAcceptanceReasons.Passed, true);
            Assert.IsTrue(index.RecordAcceptance(completed.RunId, accepted));

            index.Complete(completed.RunId, MinimalOutcome(OutcomeResult.Success));
            Assert.AreEqual(RunStatus.Succeeded, index.Get(completed.RunId).Status);
            Assert.AreEqual(accepted, index.Get(completed.RunId).Acceptance);

            // ADR-0025 Ship: Keep records from "not shipped" only, so a second Keep loses the
            // compare; Discard of the kept run records from Kept and keeps the branch history.
            var shippedAt = DateTimeOffset.Parse("2026-01-03T00:00:00Z");
            var kept = new RunShip(ShipState.Kept, "aqueen/complete-goal", "main", new string('a', 40), shippedAt);
            Assert.IsTrue(index.RecordShip(completed.RunId, kept, expected: null));
            Assert.IsFalse(index.RecordShip(completed.RunId, kept, expected: null));
            Assert.AreEqual(kept, index.Get(completed.RunId).Ship);
            var discarded = kept with { State = ShipState.Discarded, ShippedAt = shippedAt.AddHours(1) };
            Assert.IsTrue(index.RecordShip(completed.RunId, discarded, expected: ShipState.Kept));
            Assert.AreEqual(discarded, index.Get(completed.RunId).Ship);
            Assert.IsFalse(index.RecordShip("nonexistent", kept, expected: null));

            index.Fail(failed.RunId, "boom");
            var failedRecord = index.Get(failed.RunId);
            Assert.AreEqual(RunStatus.Failed, failedRecord.Status);
            Assert.AreEqual("boom", failedRecord.Error);

            index.MarkStopped(stopped.RunId, RunInterruption.StoppedReason);
            var stoppedRecord = index.Get(stopped.RunId);
            Assert.AreEqual(RunStatus.Stopped, stoppedRecord.Status);
            Assert.AreEqual(RunInterruption.StoppedReason, stoppedRecord.Error);

            // Completeness guard: the recorded set must equal the full interface surface.
            var expected = typeof(IRunIndex)
                .GetMethods()
                .Select(m => m.Name)
                .ToHashSet(StringComparer.Ordinal);

            var uncovered = expected.Except(recorder).OrderBy(n => n, StringComparer.Ordinal).ToList();
            Assert.AreEqual(
                0,
                uncovered.Count,
                $"IRunIndex method(s) not exercised against real SQLite: {string.Join(", ", uncovered)}. "
                    + "Add coverage in this test before merging.");

            CollectionAssert.AreEquivalent(
                expected.ToList(),
                recorder.ToList(),
                "Recorded methods must match the IRunIndex surface exactly.");
        }

        private static Outcome MinimalOutcome(OutcomeResult result) => new(
            RunId: Ulid.New(),
            ContractId: Ulid.New(),
            TaskId: Ulid.New(),
            Result: result,
            TotalSteps: 1,
            TotalDurationMs: 1,
            TotalUsage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0")),
            SuccessCriteria: [],
            CriticVerdict: CriticVerdict.Pass,
            CriticNotes: "ok",
            FailureHandling: null);
    }

    // Records the distinct IRunIndex methods invoked, then forwards to the real
    // implementation. Used by the completeness guard above to prove the SQLite
    // exercise touched the entire interface surface.
    public class RecordingRunIndexProxy : DispatchProxy
    {
        private IRunIndex _inner;
        private HashSet<string> _invoked;

        public static IRunIndex Wrap(IRunIndex inner, HashSet<string> invoked)
        {
            var proxy = Create<IRunIndex, RecordingRunIndexProxy>();
            var recorder = (RecordingRunIndexProxy)(object)proxy;
            recorder._inner = inner;
            recorder._invoked = invoked;
            return proxy;
        }

        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            _invoked.Add(targetMethod.Name);
            return targetMethod.Invoke(_inner, args);
        }
    }
}
