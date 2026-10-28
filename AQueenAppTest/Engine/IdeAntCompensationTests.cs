using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#529 saga compensation: a side-effecting step snapshots the target file's
    // before-image to a durable log immediately before dispatch; a triggered
    // FailureCondition rolls every snapshotted file back to its pre-run state, in
    // reverse order, all-or-nothing. The before-image is journaled
    // (compensation-snapshot) so a kill-and-resume replays the ORIGINAL snapshot
    // rather than re-capturing the already-mutated file — the load-bearing
    // correctness property.
    //
    // The FailureCondition glob (src/B.txt) is mirrored into SuccessCriteria so the
    // run-start baseline (FindFileUnchangedGlob reads it from SuccessCriteria)
    // hashes src/B.txt at its ORIGINAL content. Editing B then trips the
    // FileUnchanged failure trigger — reaching the saga abort path that the
    // forbidden-action gate would otherwise pre-empt for a tests/** edit.
    [TestClass]
    public class IdeAntCompensationTests
    {
        private string _workingDir;
        private string _runsRoot;
        private string _pathA;
        private string _pathB;
        private string _pathT;

        private const string OriginalA = "alpha original\n";
        private const string OriginalB = "beta original\n";
        private const string OriginalT = "trigger original\n";
        private const string EditedA = "alpha edited\n";
        private const string EditedB = "beta edited\n";
        private const string EditedT = "trigger edited\n";

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-comp-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            _pathA = Path.Combine(_workingDir, "src", "A.txt");
            _pathB = Path.Combine(_workingDir, "src", "B.txt");
            _pathT = Path.Combine(_workingDir, "src", "T.txt");
            File.WriteAllText(_pathA, OriginalA);
            File.WriteAllText(_pathB, OriginalB);
            File.WriteAllText(_pathT, OriginalT);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task FailureTrigger_AfterEdits_RestoresAllFiles_AllOrNothing()
        {
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Steps 1+2 edit A and B; step 3 edits the trigger file T, which trips the
            // FileUnchanged(src/T.txt) failure condition → saga rollback restores ALL
            // three files to their before-images.
            var gateway = new EditABThenTriggerGateway();
            var ant = BuildAnt(gateway, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Failure, result.Result, "Editing src/T.txt must trip the failure condition.");
            Assert.IsTrue(result.CompensationApplied, "Compensation must have run on the failure trigger.");

            Assert.AreEqual(OriginalA, await File.ReadAllTextAsync(_pathA).ConfigureAwait(false),
                "File A must be restored to its before-image.");
            Assert.AreEqual(OriginalB, await File.ReadAllTextAsync(_pathB).ConfigureAwait(false),
                "File B must be restored to its before-image (all-or-nothing).");
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false),
                "The trigger file T must also be restored to its before-image.");

            var log = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var byPath = log.ToDictionary(e => e.FilePath, e => e);
            Assert.AreEqual(OriginalA, Decode(byPath["src/A.txt"].PriorContentBase64), "A's snapshot must hold the original content.");
            Assert.AreEqual(OriginalB, Decode(byPath["src/B.txt"].PriorContentBase64), "B's snapshot must hold the original content.");
            Assert.AreEqual(OriginalT, Decode(byPath["src/T.txt"].PriorContentBase64), "T's snapshot must hold the original content.");
            Assert.IsTrue(byPath["src/A.txt"].ExistedBefore);
            Assert.IsTrue(byPath["src/B.txt"].ExistedBefore);
            Assert.IsTrue(byPath["src/T.txt"].ExistedBefore);
        }

        [TestMethod]
        public async Task KillMidRun_Resume_RollsBackUsingDurableBeforeImages_NotPostEditContent()
        {
            // The load-bearing kill test. Pass 1: edit A + edit B land and their
            // before-images journal, then a kill BEFORE the loop checks the failure
            // condition. Pass 2: resume the SAME runId — steps 1+2 replay (no
            // re-snapshot, no re-edit), the loop reaches FailureConditionTriggered and
            // rolls back using the DURABLE before-images. If the snapshot guard were
            // missing, resume would re-capture the EDITED content as the "before"
            // image and the files would NOT be restored.
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // killOnStep:3 → after steps 1+2 fully journal (edit + snapshot + verify),
            // the step-3 model call faults BEFORE T is edited and the failure trips.
            var pass1 = new EditABThenTriggerGateway(killOnStep: 3);
            var ant1 = BuildAnt(pass1, runStore);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(EditedA, await File.ReadAllTextAsync(_pathA).ConfigureAwait(false),
                "Pass 1 must have applied edit A before the kill.");
            Assert.AreEqual(EditedB, await File.ReadAllTextAsync(_pathB).ConfigureAwait(false),
                "Pass 1 must have applied edit B before the kill.");

            var logAfterPass1 = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var byPath1 = logAfterPass1.ToDictionary(e => e.FilePath, e => e);
            Assert.AreEqual(OriginalA, Decode(byPath1["src/A.txt"].PriorContentBase64),
                "The durable before-image for A must hold the ORIGINAL content even after the edit landed.");
            Assert.AreEqual(OriginalB, Decode(byPath1["src/B.txt"].PriorContentBase64),
                "The durable before-image for B must hold the ORIGINAL content even after the edit landed.");

            // Pass 2 (resume): SAME runId + SAME RunStore.
            var pass2 = new EditABThenTriggerGateway(killOnStep: null);
            var ant2 = BuildAnt(pass2, runStore);
            var result = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Failure, result.Result);
            Assert.IsTrue(result.CompensationApplied, "Resume must compensate on the failure trigger.");
            Assert.AreEqual(OriginalA, await File.ReadAllTextAsync(_pathA).ConfigureAwait(false),
                "After kill+resume, A must be restored to its ORIGINAL content via the durable before-image.");
            Assert.AreEqual(OriginalB, await File.ReadAllTextAsync(_pathB).ConfigureAwait(false),
                "After kill+resume, B must be restored to its ORIGINAL content via the durable before-image.");
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false),
                "After kill+resume, the trigger file T must be restored to its ORIGINAL content.");

            var logAfterResume = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(1, logAfterResume.Count(e => e.FilePath == "src/A.txt"),
                "A's before-image must be captured exactly once across kill + resume (not re-snapshotted post-edit).");
            Assert.AreEqual(1, logAfterResume.Count(e => e.FilePath == "src/B.txt"),
                "B's before-image must be captured exactly once across kill + resume.");
        }

        // AB#867: a file create_file added has no before-image, so it is logged as not
        // existing before and the saga rollback deletes it.
        [TestMethod]
        public async Task FailureTrigger_AfterCreateFile_DeletesTheCreatedFile()
        {
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);
            var created = Path.Combine(_workingDir, "src", "Added", "New.cs");

            var result = await BuildAnt(new CreateThenTriggerGateway("src/Added/New.cs"), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            var createStep = result.Ledger.Single(e => e.ChosenAction.Kind == ActionKind.CreateFile);
            Assert.AreEqual(ActionResultStatus.Ok, createStep.ActualResult.Status, createStep.ActualResult.Error);
            Assert.AreEqual(OutcomeResult.Failure, result.Result);
            Assert.IsTrue(result.CompensationApplied, "Compensation must have run on the failure trigger.");
            Assert.IsFalse(File.Exists(created), "Rollback must delete the file create_file added.");
            Assert.IsFalse(Directory.Exists(Path.Combine(_workingDir, "src", "Added")), "Rollback must remove the directory create_file made.");
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false));

            var log = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var entry = log.Single(e => e.FilePath == "src/Added/New.cs");
            Assert.IsFalse(entry.ExistedBefore, "A created file is logged as not existing before.");
            Assert.IsNull(entry.PriorContentBase64);
        }

        // The directories create_file made for the file are logged and removed by the
        // rollback; a directory that existed before stays, even when it is empty.
        [TestMethod]
        public async Task FailureTrigger_AfterCreateFile_RemovesOnlyTheDirectoriesTheRunCreated()
        {
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);
            var preExisting = Path.Combine(_workingDir, "src", "Empty");
            Directory.CreateDirectory(preExisting);

            var result = await BuildAnt(new CreateThenTriggerGateway("src/Empty/Made/Deeper/New.cs"), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(result.CompensationApplied);
            Assert.IsFalse(Directory.Exists(Path.Combine(preExisting, "Made")), "the directories the run created must be removed");
            Assert.IsTrue(Directory.Exists(preExisting), "an empty directory that existed before must stay");
            Assert.IsTrue(Directory.Exists(Path.Combine(_workingDir, "src")));

            var log = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(
                new[] { "src/Empty/Made/Deeper", "src/Empty/Made" },
                log.Single(e => e.FilePath == "src/Empty/Made/Deeper/New.cs").CreatedDirectories?.ToArray());
        }

        [TestMethod]
        public async Task FailureTrigger_AfterCreateFileIntoAnExistingDirectory_LogsNoCreatedDirectories()
        {
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);

            await BuildAnt(new CreateThenTriggerGateway("src/New.cs"), runStore)
                .RunAsync(CompensationContract(_workingDir, runId), null, CancellationToken.None).ConfigureAwait(false);

            var log = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsNull(log.Single(e => e.FilePath == "src/New.cs").CreatedDirectories);
            Assert.IsTrue(Directory.Exists(Path.Combine(_workingDir, "src")));
        }

        // A created directory that is no longer empty at rollback (something outside the
        // log wrote into it) is kept with its content.
        [TestMethod]
        public async Task Rollback_CreatedDirectoryNotEmpty_IsKept()
        {
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);
            var made = Path.Combine(_workingDir, "src", "Made");
            Directory.CreateDirectory(made);
            await File.WriteAllTextAsync(Path.Combine(made, "New.cs"), "class New { }").ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(made, "Foreign.txt"), "keep me").ConfigureAwait(false);
            await runStore.AppendCompensationAsync(
                new CompensationEntry(runId, 1, "src/Made/New.cs", null, false, DateTimeOffset.UnixEpoch, ["src/Made"]),
                CancellationToken.None).ConfigureAwait(false);

            await new Compensator(runStore).RollbackAsync(runId, _workingDir, CancellationToken.None).ConfigureAwait(false);

            Assert.IsFalse(File.Exists(Path.Combine(made, "New.cs")));
            Assert.AreEqual("keep me", await File.ReadAllTextAsync(Path.Combine(made, "Foreign.txt")).ConfigureAwait(false));
        }

        // A logged directory outside the working dir is never touched.
        [TestMethod]
        public async Task Rollback_CreatedDirectoryOutsideTheWorkingDir_IsIgnored()
        {
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);
            var outside = _workingDir + "-sibling";
            Directory.CreateDirectory(outside);
            try
            {
                await runStore.AppendCompensationAsync(
                    new CompensationEntry(runId, 1, "src/New.cs", null, false, DateTimeOffset.UnixEpoch, ["../" + Path.GetFileName(outside)]),
                    CancellationToken.None).ConfigureAwait(false);

                await new Compensator(runStore).RollbackAsync(runId, _workingDir, CancellationToken.None).ConfigureAwait(false);

                Assert.IsTrue(Directory.Exists(outside));
            }
            finally
            {
                Directory.Delete(outside);
            }
        }

        [TestMethod]
        public async Task KillMidRollback_Resume_CompletesRollback_AllOrNothing()
        {
            // AB#575 sub-item 1: a process killed PARTWAY THROUGH rollback (the
            // trigger file restored, A and B not yet) leaves a resumable run (journal,
            // no outcome). FIX: the fire site writes a durable compensation.started
            // marker before rollback and compensation.complete after; a resume detects
            // the started-without-complete marker and finishes the idempotent rollback
            // BEFORE the broken live-trigger recompute → all-or-nothing holds.
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var ant1 = new IdeAnt(
                new EditABThenTriggerGateway(), Dispatcher(), runStore,
                new KillAfterFirstRestoreCompensator(runStore));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            // After the partial rollback: T restored, A + B still edited.
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false),
                "Pass 1's partial rollback restored the trigger file T first.");

            // Pass 2 (resume): same runId + RunStore, the REAL idempotent compensator.
            var ant2 = BuildAnt(new EditABThenTriggerGateway(), runStore);
            var result = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Failure, result.Result,
                "Resume must re-reach the failure trigger.");
            Assert.IsTrue(result.CompensationApplied, "Resume must re-run rollback to completion.");
            Assert.AreEqual(OriginalA, await File.ReadAllTextAsync(_pathA).ConfigureAwait(false),
                "A must end at its before-image after kill-mid-rollback + resume.");
            Assert.AreEqual(OriginalB, await File.ReadAllTextAsync(_pathB).ConfigureAwait(false),
                "B must end at its before-image after kill-mid-rollback + resume (all-or-nothing).");
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false),
                "T must end at its before-image.");
        }

        [TestMethod]
        public async Task KillAfterRollbackBeforeOutcome_Resume_TerminatesFailure_AllOrNothing()
        {
            // AB#575: the adjacent crash window. A hard kill can land AFTER rollback
            // wrote compensation.complete but BEFORE outcome.json is written (the Queen
            // writes outcome later — past a Critic call + reference tests, a multi-second
            // gap). State then: BOTH markers + journal-through-trigger + NO outcome.json,
            // and the tree already restored. The run is still resumable (HasJournal &&
            // !HasOutcome) and already committed to terminal Failure. A started-without-
            // complete gate would SKIP recovery here, let the step loop replay against
            // the restored (un-firing) trigger, and silently continue past the failure
            // — converting a committed Failure into a non-Failure. The started-ONLY gate
            // re-runs the idempotent rollback and terminates as Failure.
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Pass 1: a full real run reaches the trigger, writes compensation.started +
            // compensation.complete, rolls every file back, and returns Failure — but
            // does NOT write outcome.json (only the Queen does, later). That is exactly
            // the after-rollback/pre-outcome kill window.
            var pass1 = await BuildAnt(new EditABThenTriggerGateway(), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(OutcomeResult.Failure, pass1.Result);
            Assert.IsTrue(pass1.CompensationApplied);

            var runDir = runStore.RunDirectory(runId);
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "compensation.started")), "started marker must be present.");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "compensation.complete")), "complete marker must be present.");
            Assert.IsTrue(File.Exists(Path.Combine(runDir, "journal.jsonl")), "journal through the trigger step must be present.");
            Assert.IsFalse(runStore.HasOutcome(runId), "outcome.json must NOT exist (the kill landed before the Queen wrote it).");

            // Pass 2 (resume): SAME runId + RunStore. Under started-only recovery, the
            // hook re-runs the idempotent rollback and terminates as committed Failure.
            var result = await BuildAnt(new EditABThenTriggerGateway(), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Failure, result.Result,
                "A resume in the post-rollback/pre-outcome window must terminate as the committed Failure, not continue live.");
            Assert.IsTrue(result.CompensationApplied, "Resume must re-run (idempotent) rollback to completion.");
            Assert.AreEqual(OriginalA, await File.ReadAllTextAsync(_pathA).ConfigureAwait(false),
                "A must remain at its before-image after the post-rollback kill + resume.");
            Assert.AreEqual(OriginalB, await File.ReadAllTextAsync(_pathB).ConfigureAwait(false),
                "B must remain at its before-image (all-or-nothing).");
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false),
                "T must remain at its before-image.");
        }

        [TestMethod]
        public async Task CompensationRecoveryResume_LeavesNonAdvancingStreakUnmeasured()
        {
            // The recovery branch returns before any step replays, so it cannot know the
            // streak the original pass saw: it must report "not measured" (null), not 0.
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var pass1 = await BuildAnt(new EditABThenTriggerGateway(), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            var resumed = await BuildAnt(new EditABThenTriggerGateway(), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.IsTrue(pass1.CompensationApplied);
            Assert.IsNotNull(pass1.MaxNonAdvancingStreak, "A run that executed its steps is measured.");
            Assert.IsTrue(resumed.CompensationApplied, "The resume must take the compensation-recovery branch.");
            Assert.IsNull(resumed.MaxNonAdvancingStreak);
        }

        [TestMethod]
        public async Task CompensatedRun_Journal_HoldsTokenNotBeforeImageBytes()
        {
            // AB#575 sub-item 2: the before-image bytes must live ONLY in
            // compensation.jsonl. journal.jsonl's compensation-snapshot activity must
            // carry a lightweight token, not a duplicate of the payload — while
            // rollback still restores correctly.
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var result = await BuildAnt(new EditABThenTriggerGateway(), runStore)
                .RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(result.CompensationApplied);
            Assert.AreEqual(OriginalA, await File.ReadAllTextAsync(_pathA).ConfigureAwait(false),
                "rollback must still restore A.");

            var runDir = runStore.RunDirectory(runId);
            var journalText = await File.ReadAllTextAsync(Path.Combine(runDir, "journal.jsonl")).ConfigureAwait(false);
            var compensationText = await File.ReadAllTextAsync(Path.Combine(runDir, "compensation.jsonl")).ConfigureAwait(false);

            var beforeImageA = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(OriginalA));
            Assert.IsTrue(compensationText.Contains(beforeImageA, StringComparison.Ordinal),
                "compensation.jsonl must still hold the full before-image bytes.");
            Assert.IsFalse(journalText.Contains(beforeImageA, StringComparison.Ordinal),
                "journal.jsonl must NOT duplicate the before-image bytes.");
            Assert.IsFalse(journalText.Contains("priorContentBase64", StringComparison.OrdinalIgnoreCase),
                "journal.jsonl must not carry the PriorContentBase64 field at all.");
            Assert.IsTrue(journalText.Contains("compensation-snapshot", StringComparison.Ordinal),
                "the compensation-snapshot activity must still be journaled (the replay no-op guard).");
        }

        [TestMethod]
        public async Task SideEffectingAction_WithNoExtractablePath_FailsLoud()
        {
            // AB#575 sub-item 3: a side-effecting action whose input lacks a target
            // path is uncompensable — the run must fail loud (naming the action kind),
            // not silently proceed with an empty-path no-restore entry.
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new PathlessEditGateway(), runStore).RunAsync(contract, null, CancellationToken.None))
                .ConfigureAwait(false);
            StringAssert.Contains(ex.Message, "EditFile",
                "the failure must name the action kind whose target path could not be extracted.");
            StringAssert.Contains(ex.Message, "cannot guarantee compensation",
                "the failure must state that compensation cannot be guaranteed.");
        }

        [TestMethod]
        public async Task RollbackAsync_CalledTwice_IsIdempotent()
        {
            // Calling RollbackAsync twice must yield the same final state — no
            // exception, no corruption (re-writing identical content / deleting an
            // already-absent file are both safe).
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var gateway = new EditABThenTriggerGateway();
            var ant = BuildAnt(gateway, runStore);
            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(result.CompensationApplied);

            var compensator = new Compensator(runStore);
            await compensator.RollbackAsync(runId, _workingDir, CancellationToken.None).ConfigureAwait(false);
            await compensator.RollbackAsync(runId, _workingDir, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OriginalA, await File.ReadAllTextAsync(_pathA).ConfigureAwait(false),
                "A must remain restored after a double rollback.");
            Assert.AreEqual(OriginalB, await File.ReadAllTextAsync(_pathB).ConfigureAwait(false),
                "B must remain restored after a double rollback.");
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false),
                "T must remain restored after a double rollback.");
        }

        [TestMethod]
        public async Task Rollback_OfCreatedFile_DeletesIt_AndIsIdempotent()
        {
            // A snapshot whose ExistedBefore is false (the file did not exist before
            // the action) must, on rollback, DELETE the file the action created — and
            // deleting an already-absent file on a second rollback must not throw.
            // Exercises the Compensator restore logic directly (the prescribed seam):
            // edit_file cannot create a file, so the loop cannot produce this entry,
            // but the durable log can carry it (e.g. a future creating handler).
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);
            var createdPath = Path.Combine(_workingDir, "src", "C.txt");
            await File.WriteAllTextAsync(createdPath, "created during run\n").ConfigureAwait(false);

            await runStore.AppendCompensationAsync(
                new CompensationEntry(runId, 1, "src/C.txt", null, false, DateTimeOffset.UtcNow),
                CancellationToken.None).ConfigureAwait(false);

            var compensator = new Compensator(runStore);
            await compensator.RollbackAsync(runId, _workingDir, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(createdPath), "A file with no before-image must be deleted on rollback.");

            await compensator.RollbackAsync(runId, _workingDir, CancellationToken.None).ConfigureAwait(false);
            Assert.IsFalse(File.Exists(createdPath), "Deleting an already-absent file on a second rollback must be a no-op.");
        }

        [TestMethod]
        public async Task Rollback_PreservesBomAndCrlf_ByteForByte()
        {
            // The before-image is captured and restored as raw bytes, so a file
            // with a UTF-8 BOM and CRLF endings round-trips byte-for-byte. A string
            // round-trip (the original implementation) would strip the BOM and could
            // rewrite the line endings — a tree that looks restored but is not.
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);
            var path = Path.Combine(_workingDir, "src", "bom.txt");
            var original = new byte[] { 0xEF, 0xBB, 0xBF }
                .Concat(System.Text.Encoding.UTF8.GetBytes("first\r\nsecond\r\n")).ToArray();
            await File.WriteAllBytesAsync(path, original).ConfigureAwait(false);

            await runStore.AppendCompensationAsync(
                new CompensationEntry(runId, 1, "src/bom.txt", Convert.ToBase64String(original), true, DateTimeOffset.UtcNow),
                CancellationToken.None).ConfigureAwait(false);

            // The action mutates the file (BOM dropped, LF endings, different text).
            await File.WriteAllTextAsync(path, "mutated\n").ConfigureAwait(false);

            var compensator = new Compensator(runStore);
            await compensator.RollbackAsync(runId, _workingDir, CancellationToken.None).ConfigureAwait(false);

            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(path).ConfigureAwait(false),
                "Rollback must restore the before-image byte-for-byte (BOM + CRLF preserved).");
        }

        [TestMethod]
        public async Task ReplaceInFile_AcrossNestedDirs_FailureTrigger_RestoresAllByteExact()
        {
            // A category-C scenario through the REAL loop: replace_in_file mutates
            // two source files in nested dirs (src/core, src/util), then editing the
            // trigger file trips the FailureCondition → saga restores every file to
            // its before-image, byte-for-byte, all-or-nothing. Covers the
            // replace_in_file side-effecting path (edit_file is covered above).
            var runId = Ulid.New();
            var contract = CompensationContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var pathCore = Path.Combine(_workingDir, "src", "core", "A.cs");
            var pathUtil = Path.Combine(_workingDir, "src", "util", "B.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(pathCore)!);
            Directory.CreateDirectory(Path.GetDirectoryName(pathUtil)!);
            const string OriginalCore = "public class A { int X = 1; }\n";
            const string OriginalUtil = "public class B { int Y = 9; }\n";
            await File.WriteAllTextAsync(pathCore, OriginalCore).ConfigureAwait(false);
            await File.WriteAllTextAsync(pathUtil, OriginalUtil).ConfigureAwait(false);

            var ant = BuildAnt(new ReplaceThenTriggerGateway(), runStore);
            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(OutcomeResult.Failure, result.Result);
            Assert.IsTrue(result.CompensationApplied, "replace_in_file edits must be compensated on the failure trigger.");
            CollectionAssert.AreEqual(System.Text.Encoding.UTF8.GetBytes(OriginalCore),
                await File.ReadAllBytesAsync(pathCore).ConfigureAwait(false),
                "src/core/A.cs must be restored byte-for-byte after a replace_in_file edit.");
            CollectionAssert.AreEqual(System.Text.Encoding.UTF8.GetBytes(OriginalUtil),
                await File.ReadAllBytesAsync(pathUtil).ConfigureAwait(false),
                "src/util/B.cs must be restored byte-for-byte after a replace_in_file edit.");
            Assert.AreEqual(OriginalT, await File.ReadAllTextAsync(_pathT).ConfigureAwait(false),
                "The trigger file must also be restored.");

            var log = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);
            var paths = log.Select(e => e.FilePath).ToHashSet();
            Assert.IsTrue(paths.Contains("src/core/A.cs"), "core file must be snapshotted.");
            Assert.IsTrue(paths.Contains("src/util/B.cs"), "util file must be snapshotted.");
        }

        [TestMethod]
        public async Task ReadCompensationLog_TolerantOfTornFinalLine_CarryingMalformedUlid()
        {
            // A kill mid-append can tear inside an id, leaving a final line that parses as
            // JSON but holds a malformed ULID. The rollback log must skip it like any other
            // torn tail instead of failing the whole read.
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);

            await runStore.AppendCompensationAsync(
                new CompensationEntry(runId, 1, "src/A.txt", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(OriginalA)), true, DateTimeOffset.UnixEpoch),
                CancellationToken.None).ConfigureAwait(false);

            var logPath = Path.Combine(runStore.RunDirectory(runId), "compensation.jsonl");
            var torn = JsonSerializer.Serialize(
                new CompensationEntry(runId, 2, "src/B.txt", null, false, DateTimeOffset.UnixEpoch),
                AQueenJson.Options).Replace(runId.Value, "01HV0M5W2K7Z3PXY7ZB9C0NTRI");
            await File.AppendAllTextAsync(logPath, torn + "\n", CancellationToken.None).ConfigureAwait(false);

            var log = await runStore.ReadCompensationLogAsync(runId, CancellationToken.None).ConfigureAwait(false);

            CollectionAssert.AreEqual(
                new[] { "src/A.txt" },
                log.Select(e => e.FilePath).ToArray(),
                "The torn final line's malformed ULID must be skipped, leaving the well-formed snapshot.");
        }

        private static string Decode(string? base64)
            => base64 is null ? string.Empty : System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64));

        private IdeAnt BuildAnt(IModelGateway gateway, RunStore runStore)
            => new(gateway, Dispatcher(), runStore, TimeProvider.System);

        private static ActionDispatcher Dispatcher()
            => new(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                new EditFileHandler(),
                new ReplaceInFileHandler(),
                new CreateFileHandler(),
                new RunTestsHandler(),
            ]);

        // Step 1 creates a new file in a new directory; step 2 edits the trigger file T,
        // tripping the FileUnchanged(src/T.txt) failure condition.
        private sealed class CreateThenTriggerGateway(string path) : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                return request.StepNumber switch
                {
                    1 => Task.FromResult(ToolUseResponse("c1", "create_file", new JsonObject
                    {
                        ["path"] = path,
                        ["content"] = "class New { }\n",
                    })),
                    2 => Task.FromResult(EditResponse("c2", "src/T.txt", OriginalT, EditedT)),
                    _ => Task.FromResult(TextResponse("Done.")),
                };
            }
        }

        // Restores the FIRST reverse-order entry (faithful to Compensator's reverse
        // iteration — the most recent snapshot is the trigger file), then throws to
        // simulate a process killed PARTWAY THROUGH rollback before A and B restore.
        private sealed class KillAfterFirstRestoreCompensator : ICompensator
        {
            private readonly RunStore _runStore;

            public KillAfterFirstRestoreCompensator(RunStore runStore) => _runStore = runStore;

            public Task RollbackGuardedAsync(Ulid runId, string workingDir, Func<string, string, bool> mayTouch, CancellationToken ct)
                => throw new NotSupportedException();

            public async Task RollbackAsync(Ulid runId, string workingDir, CancellationToken ct)
            {
                var log = await _runStore.ReadCompensationLogAsync(runId, ct).ConfigureAwait(false);
                if (log.Count > 0)
                {
                    var entry = log[^1];
                    var fullPath = Path.Combine(workingDir, entry.FilePath.Replace('/', Path.DirectorySeparatorChar));
                    if (entry.ExistedBefore && entry.PriorContentBase64 is not null)
                    {
                        await File.WriteAllBytesAsync(fullPath, Convert.FromBase64String(entry.PriorContentBase64), ct).ConfigureAwait(false);
                    }
                    else if (File.Exists(fullPath))
                    {
                        File.Delete(fullPath);
                    }
                }
                throw new InvalidOperationException("simulated process kill mid-rollback");
            }
        }

        // FailureCondition + a mirrored SuccessCriterion both key on src/B.txt so the
        // run-start baseline hashes B at its original content and editing B trips the
        // failure trigger. The verify command is a cheap exit-0.
        private ExecutionContract CompensationContract(string workingDir, Ulid runId)
        {
            var baseContract = new AQueen.App.Engine.Deliberation.Planner().Plan(
                "make the failing test pass", workingDir, runId);
            return baseContract with
            {
                Environment = baseContract.Environment with { TestCommand = "dotnet --version" },
                SuccessCriteria =
                [
                    // Mirrors the FailureCondition glob so FindFileUnchangedGlob makes
                    // the run-start baseline hash src/T.txt at its original content.
                    new SuccessCriterion("t-unchanged", "src/T.txt unchanged", new FileUnchangedCheck("src/T.txt")),
                    // A criterion that can never pass (the verify command exits 0, not
                    // 99) so the run never converges early — it must proceed to the
                    // step that trips the failure condition.
                    new SuccessCriterion("never", "never converges", new ExitCodeCheck("dotnet --version", 99)),
                ],
                FailureConditions =
                [
                    new FailureCondition("edit-t", "src/T.txt modified", new FileUnchangedCheck("src/T.txt")),
                ],
                MaxSteps = 5,
            };
        }

        // Step 1 edits A, step 2 edits B (neither trips), step 3 edits the trigger
        // file T (trips the FileUnchanged(src/T.txt) failure condition). With
        // killOnStep set, that step's model call throws (simulated kill) AFTER the
        // prior steps' activities — edits + before-image snapshots — journaled.
        private sealed class EditABThenTriggerGateway : IModelGateway
        {
            private readonly int? _killOnStep;

            public EditABThenTriggerGateway() : this(null) { }

            public EditABThenTriggerGateway(int? killOnStep) => _killOnStep = killOnStep;

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                return request.StepNumber switch
                {
                    1 => Task.FromResult(EditResponse("call-1", "src/A.txt", OriginalA, EditedA)),
                    2 => Task.FromResult(EditResponse("call-2", "src/B.txt", OriginalB, EditedB)),
                    3 => Task.FromResult(EditResponse("call-3", "src/T.txt", OriginalT, EditedT)),
                    _ => Task.FromResult(TextResponse("Done.")),
                };
            }
        }

        private static ModelResponse EditResponse(string callId, string path, string oldContent, string newContent)
        {
            var input = new JsonObject
            {
                ["path"] = path,
                ["oldContent"] = oldContent,
                ["newContent"] = newContent,
            };
            return ToolUseResponse(callId, "edit_file", input);
        }

        // Steps 1+2 replace_in_file in nested source files (neither trips); step 3
        // edits the trigger file T, tripping the FileUnchanged(src/T.txt) failure
        // condition → the saga rolls every snapshotted file back.
        private sealed class ReplaceThenTriggerGateway : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                return request.StepNumber switch
                {
                    1 => Task.FromResult(ReplaceResponse("r1", "src/core/A.cs", "int X = 1;", "int X = 2;")),
                    2 => Task.FromResult(ReplaceResponse("r2", "src/util/B.cs", "int Y = 9;", "int Y = 8;")),
                    3 => Task.FromResult(EditResponse("r3", "src/T.txt", OriginalT, EditedT)),
                    _ => Task.FromResult(TextResponse("Done.")),
                };
            }
        }

        // A side-effecting edit_file tool call whose input carries NO "path" property —
        // ExtractFilePath returns null, so the before-image snapshot is uncompensable.
        private sealed class PathlessEditGateway : IModelGateway
        {
            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                var input = new JsonObject
                {
                    ["oldContent"] = OriginalA,
                    ["newContent"] = EditedA,
                };
                return Task.FromResult(ToolUseResponse("pathless-1", "edit_file", input));
            }
        }

        private static ModelResponse ReplaceResponse(string callId, string path, string oldString, string newString)
        {
            var input = new JsonObject
            {
                ["path"] = path,
                ["oldString"] = oldString,
                ["newString"] = newString,
            };
            return ToolUseResponse(callId, "replace_in_file", input);
        }

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock("Applying."),
                    new ToolUseBlock(toolCallId, toolName, JsonSerializer.SerializeToElement(input)),
                ],
                StopReason: StopReason.ToolUse,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelResponse TextResponse(string text)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content: [new TextBlock(text)],
                StopReason: StopReason.EndTurn,
                Usage: ZeroUsage(),
                Attempt: 1,
                DurationMs: 1,
                TotalDurationMs: 1);

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));
    }
}
