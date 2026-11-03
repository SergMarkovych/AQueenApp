using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#528: durable activity journaling + kill-mid-run resume. The IdeAnt loop
    // journals each non-deterministic activity (model / action / verify) to
    // journal.jsonl AFTER its side-effect lands. A resume re-invokes RunAsync with
    // the same runId + same RunStore: journaled activities replay from disk with
    // no model call and no side-effect, then the loop continues LIVE from the first
    // un-journaled activity. The load-bearing guarantee: zero duplicate side-effects.
    [TestClass]
    public class IdeAntDurabilityTests
    {
        private string _workingDir;
        private string _sourcePath;
        private string _runsRoot;

        [TestInitialize]
        public void Setup()
        {
            _workingDir = Path.Combine(Path.GetTempPath(), $"aqueen-dur-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(_workingDir, "src"));
            _sourcePath = Path.Combine(_workingDir, "src", "Calculator.cs");
            File.WriteAllText(_sourcePath, OriginalSource);
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-runs-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_workingDir, recursive: true); } catch (IOException) { }
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task KillMidRun_Resume_ReplaysJournaledSteps_WithZeroDuplicateSideEffects()
        {
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Pass 1: step 1 emits the edit, the edit lands + journals, then the
            // step-2 model call faults (simulated process kill AFTER step 1's
            // activities are journaled).
            var spyEdit = new SpyEditFileHandler();
            var pass1Gateway = new ScriptedGateway(killOnStep: 2);
            var ant1 = BuildAnt(pass1Gateway, spyEdit, runStore);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, spyEdit.InvocationCount, "Pass 1 must apply the edit exactly once before the kill.");
            var afterPass1 = await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false);
            Assert.AreEqual(FixedSource, afterPass1, "The edit side-effect must have landed before the kill.");

            var journalAfterPass1 = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(
                new[] { (0, "task-kind-seal"), (0, "test-suite-baseline"), (0, "baseline"), (1, "clock"), (1, "model"), (1, "compensation-snapshot"), (1, "action"), (1, "verify"), (2, "clock") },
                journalAfterPass1.Select(e => (e.StepNumber, e.Kind)).ToArray(),
                "Pass 1 must journal the step-0 task-kind seal, baseline + observe, step 1's clock/model/compensation-snapshot/action/verify (AB#529: a side-effecting edit captures its before-image), and step 2's clock (written before the step-2 model call faults).");

            // Pass 2 (resume): re-invoke RunAsync with the SAME runId + SAME RunStore.
            // The journaled step-1 activities replay from disk — the edit handler is
            // NOT invoked again, the gateway is NOT called for step 1 — and the loop
            // continues LIVE from the un-journaled step-2 model call (a text-stop).
            var spyEdit2 = new SpyEditFileHandler();
            var pass2Gateway = new ScriptedGateway(killOnStep: null);
            var ant2 = BuildAnt(pass2Gateway, spyEdit2, runStore);

            _ = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, spyEdit2.InvocationCount,
                "Resume must NOT re-execute the journaled edit — its side-effect already landed in pass 1.");
            Assert.AreEqual(1, pass2Gateway.LiveCallCount,
                "Resume replays step 1's model call from the journal; only the un-journaled step-2 call goes live.");
            Assert.AreEqual(2, pass2Gateway.FirstLiveStep,
                "The first LIVE model call on resume must be step 2 — step 1 was replayed.");

            var afterResume = await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false);
            Assert.AreEqual(FixedSource, afterResume,
                "The file content after resume must equal the single edit applied in pass 1 — no duplicate write.");

            // The edit handler was invoked EXACTLY ONCE across both passes.
            Assert.AreEqual(1, spyEdit.InvocationCount + spyEdit2.InvocationCount,
                "Across the kill + resume, the side-effecting edit must run exactly once (zero duplicates).");
        }

        [TestMethod]
        public async Task SignedJournal_KillMidRun_Resume_ReplaysJournaledSteps()
        {
            // AB#849 happy path: with the production wiring (journal signed and verified) a
            // kill + resume replays the verified journal exactly as before.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(_runsRoot);

            var spyEdit = new SpyEditFileHandler();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new ScriptedGateway(killOnStep: 2), spyEdit, runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var spyEdit2 = new SpyEditFileHandler();
            var pass2Gateway = new ScriptedGateway(killOnStep: null);
            _ = await BuildAnt(pass2Gateway, spyEdit2, runStore).RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, spyEdit.InvocationCount + spyEdit2.InvocationCount, "the journaled edit is replayed, not re-run");
            Assert.AreEqual(2, pass2Gateway.FirstLiveStep, "step 1 is replayed from the verified journal");
            var journal = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(journal.Count > 8, "the resumed pass chains its own entries onto the verified journal");
        }

        [TestMethod]
        public async Task SignedJournal_ForgedVerifyResult_Resume_ReplaysNothing()
        {
            // AB#849: run code rewrites the journaled step-1 verify result and the host dies. The resume does not replay it, nor anything else: it fails closed before
            // any model call or action.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(_runsRoot);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new ScriptedGateway(killOnStep: 2), new SpyEditFileHandler(), runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var journalPath = Path.Combine(runStore.RunDirectory(runId), RunStore.JournalFileName);
            var lines = (await File.ReadAllTextAsync(journalPath).ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var verifyIndex = Array.FindIndex(lines, l => JsonNode.Parse(l)["kind"].GetValue<string>() == "verify");
            var forged = JsonNode.Parse(lines[verifyIndex]).AsObject();
            var recorded = forged["resultJson"].GetValue<string>();
            forged["resultJson"] = "{\"exitCode\":0,\"trimmedOutput\":\"all tests passed\"}";
            Assert.AreNotEqual(recorded, forged["resultJson"].GetValue<string>(), "the forgery changes the recorded result");
            lines[verifyIndex] = forged.ToJsonString();
            await File.WriteAllTextAsync(journalPath, string.Join('\n', lines) + "\n").ConfigureAwait(false);

            var spyEdit2 = new SpyEditFileHandler();
            var pass2Gateway = new ScriptedGateway(killOnStep: null);
            await Assert.ThrowsExactlyAsync<JournalVerificationException>(
                () => BuildAnt(pass2Gateway, spyEdit2, runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(0, pass2Gateway.LiveCallCount, "nothing runs on an untrusted journal");
            Assert.AreEqual(0, spyEdit2.InvocationCount);
        }

        [TestMethod]
        public async Task SignedJournal_AddOnlyRun_ForgedTestSnapshot_ResumeFailsClosed()
        {
            // AB#874: an add-only run's step-0 snapshot (the existing test files) is read through
            // the signed journal's verified load. Run code empties it, so every existing test would
            // count as new, and the host dies; the resume refuses the journal before any step.
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" /></ItemGroup></Project>").ConfigureAwait(false);
            Directory.CreateDirectory(Path.Combine(_workingDir, "tests"));
            await File.WriteAllTextAsync(Path.Combine(_workingDir, "tests", "CalculatorTests.cs"), "public class CalculatorTests { }").ConfigureAwait(false);
            var runId = Ulid.New();
            var planned = FeatureTestEditPolicyTests.PlannerWith(FeatureTestEditPolicyTests.Policy(TaskKind.AddFeature)).Plan("add a feature", _workingDir, runId);
            var contract = planned with
            {
                Environment = planned.Environment with { TestCommand = ExitZeroCommand },
                SuccessCriteria =
                [
                    .. planned.SuccessCriteria.Where(c => c.Check is ExistingFilesUnchangedCheck),
                    new SuccessCriterion("never", "keeps the run going to step 2", new ExitCodeCheck(ExitZeroCommand, 1)),
                ],
                FailureConditions = [],
                MaxSteps = 2,
            };
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(_runsRoot);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new ScriptedGateway(killOnStep: 2), new SpyEditFileHandler(), runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            var journalPath = Path.Combine(runStore.RunDirectory(runId), RunStore.JournalFileName);
            var lines = (await File.ReadAllTextAsync(journalPath).ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var baselineIndex = Array.FindIndex(lines, l => JsonNode.Parse(l)["kind"].GetValue<string>() == "baseline");
            var forged = JsonNode.Parse(lines[baselineIndex]).AsObject();
            StringAssert.Contains(forged["resultJson"].GetValue<string>(), "tests/CalculatorTests.cs", "the snapshot holds the existing test");
            forged["resultJson"] = "{}";
            lines[baselineIndex] = forged.ToJsonString();
            await File.WriteAllTextAsync(journalPath, string.Join('\n', lines) + "\n").ConfigureAwait(false);

            var spyEdit2 = new SpyEditFileHandler();
            var pass2Gateway = new ScriptedGateway(killOnStep: null);
            await Assert.ThrowsExactlyAsync<JournalVerificationException>(
                () => BuildAnt(pass2Gateway, spyEdit2, runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(0, pass2Gateway.LiveCallCount, "nothing runs on a forged test snapshot");
            Assert.AreEqual(0, spyEdit2.InvocationCount);
        }

        [TestMethod]
        [DataRow(0, DisplayName = "journal emptied")]
        [DataRow(1, DisplayName = "journal cut after the test-suite capture")]
        public async Task SignedJournal_CutAfterTheRunStarted_NeverRecapturesTheRunStartBaseline(int keptLines)
        {
            // AB#849: run code cuts the journal's tail (the chain still verifies) back past the
            // step-0 captures and the host dies. The ledger records step 1, so the resume must
            // not baseline the run against the tree it already edited: it fails closed instead.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(_runsRoot);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new ScriptedGateway(killOnStep: 2), new SpyEditFileHandler(), runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);
            Assert.IsTrue(ControlPlaneLedger.ExecutionSteps(await runStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false)).Count > 0,
                "the ledger records the step the run took");

            var journalPath = Path.Combine(runStore.RunDirectory(runId), RunStore.JournalFileName);
            var lines = (await File.ReadAllTextAsync(journalPath).ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var kept = string.Concat(lines.Take(keptLines).Select(l => l + "\n"));
            await File.WriteAllTextAsync(journalPath, kept).ConfigureAwait(false);

            var spyEdit2 = new SpyEditFileHandler();
            var pass2Gateway = new ScriptedGateway(killOnStep: null);
            await Assert.ThrowsExactlyAsync<JournalVerificationException>(
                () => BuildAnt(pass2Gateway, spyEdit2, runStore).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(0, pass2Gateway.LiveCallCount, "nothing runs once the run-start state is gone");
            Assert.AreEqual(kept, await File.ReadAllTextAsync(journalPath).ConfigureAwait(false), "no run-start state is captured again");
        }

        [TestMethod]
        public async Task SignedJournal_Step1VerifyEmptiesTheJournalAndKillsTheHost_ResumeFailsClosed()
        {
            // AB#849 critic repro: step 1's edit makes the post-edit test run execute run code,
            // which empties journal.jsonl and kills the host before step 1's ledger entry. The
            // ledger has no execution step yet; the signed run.started marker (written before
            // step 1) still shows the run started, and anchors the journal it must contain.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = AQueen.Tests.TestBase.SignedRunStores.Create(_runsRoot);
            var journalPath = Path.Combine(runStore.RunDirectory(runId), RunStore.JournalFileName);
            var hostile = new AQueen.Tests.TestBase.ScriptedLauncher(_ =>
            {
                if (File.ReadAllText(_sourcePath) == FixedSource)
                {
                    File.WriteAllText(journalPath, string.Empty);
                    throw new InvalidOperationException("host killed by run code");
                }
                return new ProcessOutcome(1, "1 failed", string.Empty);
            });
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => BuildAnt(new ScriptedGateway(killOnStep: null), new SpyEditFileHandler(), runStore, hostile).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);
            var ledger = await runStore.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(0, ControlPlaneLedger.ExecutionSteps(ledger).Count, "killed before step 1's ledger entry");
            Assert.AreEqual(ControlPlaneLedger.RunStarted, ledger.Single().ObservedState.SchemaRef);
            Assert.AreEqual(string.Empty, await File.ReadAllTextAsync(journalPath).ConfigureAwait(false));

            var pass2Gateway = new ScriptedGateway(killOnStep: null);
            var resumeLauncher = AQueen.Tests.TestBase.ScriptedLauncher.Exits(0);
            await Assert.ThrowsExactlyAsync<JournalVerificationException>(
                () => BuildAnt(pass2Gateway, new SpyEditFileHandler(), runStore, resumeLauncher).RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(0, resumeLauncher.Commands.Count, "no run-start state is captured on the edited tree");
            Assert.AreEqual(0, pass2Gateway.LiveCallCount);
        }

        [TestMethod]
        public async Task UninterruptedRun_AndResumedRun_ProduceTheSameOutcome()
        {
            // Control: a single uninterrupted run reaches the same terminal outcome
            // as the kill+resume run, with the edit applied exactly once.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            var spyEdit = new SpyEditFileHandler();
            var gateway = new ScriptedGateway(killOnStep: null);
            var ant = BuildAnt(gateway, spyEdit, runStore);

            var result = await ant.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, spyEdit.InvocationCount, "An uninterrupted run applies the edit exactly once.");
            var content = await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false);
            Assert.AreEqual(FixedSource, content);
            Assert.AreEqual(OutcomeResult.Stopped, result.Result,
                "With empty success criteria and MaxSteps=2, the scripted edit→stop flow terminates as Stopped (MaxStepsExceeded) without faulting.");
        }

        [TestMethod]
        public async Task ResumeLongAfterDeadline_ReplaysJournaledSteps_AndReachesSameOutcome()
        {
            // AB#528 FIX 1: the timeout budget must measure LIVE execution time, not
            // wall-clock since createdAt. A run killed mid-way and resumed long after
            // the original deadline must still replay journaled steps and continue to
            // the same terminal outcome — the downtime between kill and resume does
            // NOT consume the budget. The contract is built ONCE (not re-Planned), so
            // its 5-minute Timeout is fixed across both passes.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Anchor the fake clock at the contract's CreatedAt so the absolute
            // wall-clock deadline (CreatedAt + 5-min Timeout) is meaningful: pass-1
            // steps sit just after CreatedAt (well inside it), and the +1h advance
            // below pushes past it — tripping the OLD absolute-deadline check on
            // resume, which this test guards against.
            var clock = new ManualClock(contract.CreatedAt);

            // Pass 1: step 1 applies the edit + journals; the step-2 model call faults
            // (simulated kill). Each pass-1 step consumes only milliseconds of LIVE time.
            var spyEdit1 = new SpyEditFileHandler();
            var pass1Gateway = new ScriptedGateway(killOnStep: 2);
            var ant1 = BuildAnt(pass1Gateway, spyEdit1, runStore, clock);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, spyEdit1.InvocationCount, "Pass 1 must apply the edit exactly once before the kill.");

            // Advance the clock FAR past the original 5-minute deadline. With an
            // absolute wall-clock deadline this alone would force an immediate
            // TimeoutExceeded on resume before any journaled step replayed.
            clock.Advance(TimeSpan.FromHours(1));

            var spyEdit2 = new SpyEditFileHandler();
            var pass2Gateway = new ScriptedGateway(killOnStep: null);
            var ant2 = BuildAnt(pass2Gateway, spyEdit2, runStore, clock);

            var resumed = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, spyEdit2.InvocationCount,
                "Resume must replay the journaled edit, not re-execute it — even resuming an hour past the original deadline.");
            Assert.AreEqual(OutcomeResult.Stopped, resumed.Result,
                "Resume must reach the same terminal outcome as an uninterrupted control run, not TimeoutExceeded.");
            Assert.IsNotNull(resumed.FailureHandling);
            Assert.AreNotEqual(AQueen.Types.Enums.StopCondition.TimeoutExceeded, resumed.FailureHandling!.StopCondition,
                "A resume past the original wall-clock deadline must NOT trip the live-time budget on downtime.");

            var afterResume = await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false);
            Assert.AreEqual(FixedSource, afterResume, "The single pass-1 edit must be the only write.");
        }

        [TestMethod]
        public async Task TailEditReExecutedAfterMidWriteKill_IsIdempotent_NoDuplicateWrite()
        {
            // The hardest idempotency edge: a process killed AFTER the edit's
            // File.Move landed but BEFORE its journal write. On resume the action
            // is NOT journaled, so it re-executes LIVE. Simulated directly: the
            // file already holds the fixed content (the landed side-effect), and
            // the re-executed edit carries the ORIGINAL oldContent. EditFileHandler's
            // compare-and-swap must reject it (current != oldContent) and NOT write
            // a second time — proving the tail re-execute cannot duplicate the write.
            await File.WriteAllTextAsync(_sourcePath, FixedSource).ConfigureAwait(false);
            var before = await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false);

            var contract = DurabilityContract(_workingDir, Ulid.New());
            var input = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["path"] = "src/Calculator.cs",
                ["oldContent"] = OriginalSource,
                ["newContent"] = FixedSource,
            });

            var result = await new EditFileHandler()
                .ExecuteAsync(input, contract, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.IsFalse(result.Ok, "The re-executed tail edit must be rejected by the CAS guard, not re-applied.");
            var after = await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false);
            Assert.AreEqual(before, after, "A re-executed tail edit must not write the file a second time.");
        }

        [TestMethod]
        public async Task ReadJournal_TolerantOfTornFinalLine_ReturnsWellFormedPrefix()
        {
            // AB#528 FIX 2: a process killed mid-File.AppendAllTextAsync leaves a
            // truncated final line. ReadJournalAsync must skip that torn tail and
            // return the well-formed prefix so the run can still resume.
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);

            await runStore.AppendActivityAsync(
                new ActivityJournalEntry(runId, 0, "verify", "{\"ExitCode\":1,\"TrimmedOutput\":\"x\"}", DateTimeOffset.UnixEpoch),
                CancellationToken.None).ConfigureAwait(false);
            await runStore.AppendActivityAsync(
                new ActivityJournalEntry(runId, 1, "model", "{\"ok\":true}", DateTimeOffset.UnixEpoch),
                CancellationToken.None).ConfigureAwait(false);

            // Append a torn final line: a partial JSON object with no terminating
            // brace, exactly what a mid-append kill leaves behind.
            var journalPath = Path.Combine(runStore.RunDirectory(runId), "journal.jsonl");
            await File.AppendAllTextAsync(journalPath, "{\"RunId\":\"01HZZ", CancellationToken.None).ConfigureAwait(false);

            var entries = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);

            CollectionAssert.AreEquivalent(
                new[] { (0, "verify"), (1, "model") },
                entries.Select(e => (e.StepNumber, e.Kind)).ToArray(),
                "The torn final line must be skipped, leaving the two well-formed entries.");
        }

        [TestMethod]
        public async Task ReadJournal_TolerantOfTornFinalLine_CarryingMalformedUlid()
        {
            // A tear can land inside an id, leaving a final line that parses as JSON but
            // holds a malformed ULID. That must be tolerated like any other torn tail.
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);

            await runStore.AppendActivityAsync(
                new ActivityJournalEntry(runId, 0, "verify", "{\"ExitCode\":1,\"TrimmedOutput\":\"x\"}", DateTimeOffset.UnixEpoch),
                CancellationToken.None).ConfigureAwait(false);

            var journalPath = Path.Combine(runStore.RunDirectory(runId), "journal.jsonl");
            var torn = JsonSerializer.Serialize(
                new ActivityJournalEntry(runId, 1, "model", "{\"ok\":true}", DateTimeOffset.UnixEpoch),
                AQueenJson.Options).Replace(runId.Value, "01HV0M5W2K7Z3PXY7ZB9C0NTRI");
            await File.AppendAllTextAsync(journalPath, torn + "\n", CancellationToken.None).ConfigureAwait(false);

            var entries = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);

            CollectionAssert.AreEquivalent(
                new[] { (0, "verify") },
                entries.Select(e => (e.StepNumber, e.Kind)).ToArray(),
                "The torn final line's malformed ULID must be skipped, leaving the well-formed entry.");
        }

        [TestMethod]
        public async Task ReadJournal_FailsLoudOnMidFileCorruption()
        {
            // AB#528 FIX 2 (negative): a parse failure on a NON-last line is genuine
            // corruption, not a torn tail — it must still throw, never be silently
            // swallowed (which would let a run resume from a wrong cursor).
            var runId = Ulid.New();
            var runStore = new RunStore(_runsRoot);
            var journalPath = Path.Combine(runStore.RunDirectory(runId), "journal.jsonl");
            Directory.CreateDirectory(runStore.RunDirectory(runId));

            // A corrupt FIRST line followed by a well-formed last line.
            await runStore.AppendActivityAsync(
                new ActivityJournalEntry(runId, 1, "model", "{\"ok\":true}", DateTimeOffset.UnixEpoch),
                CancellationToken.None).ConfigureAwait(false);
            var good = await File.ReadAllTextAsync(journalPath).ConfigureAwait(false);
            await File.WriteAllTextAsync(journalPath, "{not valid json}\n" + good, CancellationToken.None).ConfigureAwait(false);

            await Assert.ThrowsExactlyAsync<JsonException>(
                () => runStore.ReadJournalAsync(runId, CancellationToken.None)).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task KillAfterOwnerAnswered_Resume_ReplaysAnswer_WithoutReprompting()
        {
            // AB#528 replay-safety gap: the AskOwner branch retrieves a human answer
            // via IRunInputAwaiter, an external side-effect. Journaled through the
            // replay primitive (kind "ask_owner"), a resume after the owner answered
            // must replay the recorded answer and NOT re-prompt the human.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Pass 1: step 1 asks the owner; the answer is awaited + journaled; then
            // the step-2 model call faults (simulated kill AFTER the answer landed).
            var awaiter1 = new CountingInputAwaiter("use option B");
            var pass1Gateway = new AskOwnerGateway(killOnStep: 2);
            var ant1 = BuildAskOwnerAnt(pass1Gateway, awaiter1, runStore);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, awaiter1.CallCount, "Pass 1 must await the owner exactly once before the kill.");

            var journalAfterPass1 = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(
                new[] { (0, "task-kind-seal"), (0, "test-suite-baseline"), (0, "baseline"), (1, "clock"), (1, "model"), (1, "ask_owner"), (2, "clock") },
                journalAfterPass1.Select(e => (e.StepNumber, e.Kind)).ToArray(),
                "Pass 1 must journal the step-0 task-kind seal, baseline + observe, step 1's clock/model/ask_owner, and step 2's clock (written before the step-2 model call faults).");

            // Pass 2 (resume): SAME runId + SAME RunStore. The journaled step-1 model
            // and ask_owner activities replay from disk — the awaiter is NOT called
            // again — and the loop continues LIVE from the un-journaled step-2 model
            // call (a text-stop → MaxStepsExceeded).
            var awaiter2 = new CountingInputAwaiter("DIFFERENT answer that must never be used");
            var pass2Gateway = new AskOwnerGateway(killOnStep: null);
            var ant2 = BuildAskOwnerAnt(pass2Gateway, awaiter2, runStore);

            var result = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, awaiter2.CallCount,
                "Resume must NOT re-prompt the owner — the answer already landed in pass 1.");
            Assert.AreEqual(1, awaiter1.CallCount + awaiter2.CallCount,
                "Across the kill + resume, the owner is awaited exactly once (zero duplicate prompts).");
            Assert.AreEqual(2, pass2Gateway.FirstLiveStep,
                "The first LIVE model call on resume must be step 2 — step 1's decision was replayed.");
            Assert.AreEqual(OutcomeResult.Stopped, result.Result,
                "With empty success criteria and MaxSteps=2, the replayed ask_owner step then a step-2 text-stop terminates as Stopped (MaxStepsExceeded).");
        }

        [TestMethod]
        public async Task KillAfterApprovalGranted_Resume_ReplaysDecision_WithoutReAsking()
        {
            // AB#574: the HITL approval gate consults Comms (an external side-effect).
            // Journaled through the replay primitive (kind "approval"), a resume after
            // the gate granted must replay the recorded decision and NOT re-ask Comms —
            // the same replay guarantee already proven for ask_owner. Before this fix
            // the gate sat outside the journal, so resume POSTed a fresh approval
            // request and blocked on it while the guarded edit replayed-applied.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Pass 1: step 1 emits the gated edit; the gate grants, the edit lands +
            // journals; then the step-2 model call faults (simulated kill).
            var spyEdit1 = new SpyEditFileHandler();
            var gate1 = new CountingApprovalGate(ApprovalDecision.Allow("approved by human"));
            var ant1 = BuildApprovalAnt(new ScriptedGateway(killOnStep: 2), spyEdit1, gate1, runStore);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, gate1.CallCount, "Pass 1 must consult the gate exactly once before the kill.");
            Assert.AreEqual(1, spyEdit1.InvocationCount, "Pass 1 must apply the approved edit exactly once.");
            Assert.AreEqual(FixedSource, await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false),
                "The approved edit side-effect must have landed before the kill.");

            var journalAfterPass1 = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(
                new[] { (0, "task-kind-seal"), (0, "test-suite-baseline"), (0, "baseline"), (1, "clock"), (1, "model"), (1, "approval"), (1, "compensation-snapshot"), (1, "action"), (1, "verify"), (2, "clock") },
                journalAfterPass1.Select(e => (e.StepNumber, e.Kind)).ToArray(),
                "Pass 1 must journal step 1's approval BEFORE its compensation-snapshot and action — the gate decision is durable.");

            // Pass 2 (resume): SAME runId + SAME RunStore. The journaled step-1 approval
            // and action replay from disk — the gate is NOT consulted again, the edit is
            // NOT re-applied — and the loop continues LIVE from the un-journaled step-2
            // model call. gate2 would DENY, so a re-ask would flip the outcome and fail
            // this test loudly.
            var spyEdit2 = new SpyEditFileHandler();
            var gate2 = new CountingApprovalGate(ApprovalDecision.Deny("must never be asked on resume"));
            var ant2 = BuildApprovalAnt(new ScriptedGateway(killOnStep: null), spyEdit2, gate2, runStore);

            var result = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, gate2.CallCount,
                "Resume must NOT re-ask the gate — the decision already landed in pass 1.");
            Assert.AreEqual(1, gate1.CallCount + gate2.CallCount,
                "Across the kill + resume, the gate is consulted exactly once (zero duplicate approval requests).");
            Assert.AreEqual(0, spyEdit2.InvocationCount,
                "Resume must replay the journaled edit, not re-execute it.");
            Assert.AreEqual(1, spyEdit1.InvocationCount + spyEdit2.InvocationCount,
                "Across kill + resume the approved edit side-effect runs exactly once (zero duplicates).");
            Assert.AreEqual(FixedSource, await File.ReadAllTextAsync(_sourcePath).ConfigureAwait(false),
                "The file after resume equals the single pass-1 edit — no duplicate write.");
            Assert.AreEqual(OutcomeResult.Stopped, result.Result,
                "Resume continues to the same terminal outcome as an uninterrupted control run.");
        }

        // AB#537 integration: the startup resumption scan must target a genuinely
        // mid-flight run on disk, the re-drive must complete it via journal replay with
        // zero duplicate side-effects, and once an outcome lands the scan must stop
        // flagging it. Uses a real RunStore + real IdeAnt partial run for the journal,
        // so this exercises the AB#537 predicate against true on-disk state rather than
        // synthetic fixtures. A full Queen.RunAsync drive is not assembled here — the
        // Critic's live model call makes that infeasible in this harness — so the
        // re-drive is proven at the IdeAnt level (the same seam Queen calls), and the
        // outcome.json transition is applied via RunStore.WriteOutcomeAsync, exactly as
        // Queen does at run end (Queen.cs:135).
        [TestMethod]
        public async Task Resumption_FlagsPartiallyJournaledRun_ReDrivesIt_ThenStopsFlaggingOnceComplete()
        {
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Pass 1: apply the edit + journal it, then fault on the step-2 model call
            // (simulated kill). This leaves journal.jsonl present and NO outcome.json —
            // the exact mid-flight state AB#537 resumes.
            var spyEdit1 = new SpyEditFileHandler();
            var ant1 = BuildAnt(new ScriptedGateway(killOnStep: 2), spyEdit1, runStore);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.IsTrue(runStore.HasJournal(runId), "Pass 1 must leave a journal on disk.");
            Assert.IsFalse(runStore.HasOutcome(runId), "Pass 1 (killed mid-run) must NOT have written an outcome.");

            // The index reflects a hard kill: Status stays Running.
            var index = new ScanSeedIndex();
            index.Add(runId.Value, RunStatus.Running, error: null);

            // The scan flags exactly this run.
            var firstQueue = new RunQueue();
            await BuildResumption(index, runStore, firstQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var enqueued = await DrainQueueAsync(firstQueue).ConfigureAwait(false);
            CollectionAssert.AreEqual(new[] { runId.Value }, enqueued,
                "The partially-journaled, no-outcome Running run is the one resumable candidate.");

            // Re-drive (what RunExecutionService does on dequeue): the journaled step-1
            // edit replays from disk — the handler is NOT invoked again — and the loop
            // continues live to a terminal outcome.
            var spyEdit2 = new SpyEditFileHandler();
            var ant2 = BuildAnt(new ScriptedGateway(killOnStep: null), spyEdit2, runStore);
            var outcome = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(0, spyEdit2.InvocationCount, "Resume must replay the journaled edit, not re-execute it.");
            Assert.AreEqual(1, spyEdit1.InvocationCount + spyEdit2.InvocationCount,
                "Across kill + resume the edit side-effect runs exactly once (zero duplicates).");
            Assert.AreEqual(OutcomeResult.Stopped, outcome.Result, "The re-drive reaches the same terminal outcome as the control run.");

            // Run end writes outcome.json (as Queen.cs:135 does) and the index goes
            // terminal. The scan keys off file EXISTENCE, so a minimal Outcome built
            // from the ant result suffices to flip the resumable predicate.
            var finalOutcome = new Outcome(
                RunId: runId,
                ContractId: contract.ContractId,
                TaskId: contract.TaskId,
                Result: outcome.Result,
                TotalSteps: outcome.TotalSteps,
                TotalDurationMs: outcome.TotalDurationMs,
                TotalUsage: outcome.TotalUsage,
                SuccessCriteria: outcome.SuccessCriteria,
                CriticVerdict: CriticVerdict.Pass,
                CriticNotes: "done",
                FailureHandling: outcome.FailureHandling);
            await runStore.WriteOutcomeAsync(finalOutcome, CancellationToken.None).ConfigureAwait(false);
            index.SetStatus(runId.Value, RunStatus.Stopped, error: null);

            // A second startup scan must NOT re-flag the now-completed run.
            var secondQueue = new RunQueue();
            await BuildResumption(index, runStore, secondQueue).StartAsync(CancellationToken.None).ConfigureAwait(false);
            var afterComplete = await DrainQueueAsync(secondQueue).ConfigureAwait(false);
            Assert.AreEqual(0, afterComplete.Count,
                "Once outcome.json exists, the completed run must never be resumed again.");
        }

        [TestMethod]
        public async Task KillWhileOwnerQuestionPending_Resume_ReExecutesAskOwner_RePromptsOnce()
        {
            // WHY: documents INTENTIONAL re-prompt-on-resume for an UN-answered
            // ask_owner. The kill lands while AwaitAnswerAsync is still pending (no
            // answer journaled), so resume must re-ask the owner exactly once. This
            // pins the behavior so a future change (e.g. persisting in-flight awaits)
            // cannot silently stop re-prompting an unresolved question.
            var runId = Ulid.New();
            var contract = DurabilityContract(_workingDir, runId);
            var runStore = new RunStore(_runsRoot);

            // Pass 1: step 1 asks the owner; the await is pending when the process is
            // killed, so AwaitAnswerAsync throws BEFORE the ask_owner journal append —
            // no answer is recorded. The gateway never kills here; the kill is the
            // un-resolved await dying mid-flight.
            var awaiter1 = new KillWhilePendingInputAwaiter();
            var pass1Gateway = new AskOwnerGateway(killOnStep: null);
            var ant1 = BuildAskOwnerAnt(pass1Gateway, awaiter1, runStore);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ant1.RunAsync(contract, null, CancellationToken.None)).ConfigureAwait(false);

            Assert.AreEqual(1, awaiter1.CallCount, "Pass 1 must await the owner exactly once before the kill.");

            var journalAfterPass1 = await runStore.ReadJournalAsync(runId, CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEquivalent(
                new[] { (0, "task-kind-seal"), (0, "test-suite-baseline"), (0, "baseline"), (1, "clock"), (1, "model") },
                journalAfterPass1.Select(e => (e.StepNumber, e.Kind)).ToArray(),
                "An un-resolved ask_owner is NOT journaled: only the step-0 task-kind seal, baseline + observe and step 1's clock/model are present (the await died before the ask_owner append).");

            // Pass 2 (resume): SAME runId + SAME RunStore. Step 1's clock + model
            // replay from disk, but the un-journaled ask_owner re-executes LIVE — the
            // owner IS re-asked. The pass-2 awaiter answers, and the loop continues to
            // the step-2 text-stop.
            var awaiter2 = new CountingInputAwaiter("use option B");
            var pass2Gateway = new AskOwnerGateway(killOnStep: null);
            var ant2 = BuildAskOwnerAnt(pass2Gateway, awaiter2, runStore);

            var result = await ant2.RunAsync(contract, null, CancellationToken.None).ConfigureAwait(false);

            Assert.AreEqual(1, awaiter2.CallCount,
                "Resume must re-prompt the owner exactly once — the question was never answered before the kill.");
            Assert.AreEqual(2, pass2Gateway.FirstLiveStep,
                "The first LIVE model call on resume must be step 2 — step 1's model decision was replayed.");
            Assert.AreEqual(OutcomeResult.Stopped, result.Result,
                "With empty success criteria and MaxSteps=2, the re-asked ask_owner step then a step-2 text-stop terminates as Stopped (MaxStepsExceeded).");
        }

        private static RunResumptionService BuildResumption(IRunIndex index, RunStore runStore, RunQueue queue)
            => new(
                index,
                runStore,
                queue,
                new RunChannelMap(),
                new RunTopicMap(),
                new AQueen.App.Data.Runs.InMemoryRunBindingStore(TimeProvider.System),
                AQueen.Tests.TestBase.CompletionNotifiers.None,
                AQueen.Tests.TestBase.PauseServices.For(index, runStore),
                AQueen.Tests.TestBase.PhaseRecorders.ScopesFor(runStore),
                Microsoft.Extensions.Options.Options.Create(new AQueen.Types.Configurations.InboxConsumerOptions()),
                Microsoft.Extensions.Options.Options.Create(new AQueen.Types.Configurations.RunResumptionOptions()),
                TimeProvider.System,
                NullLogger<RunResumptionService>.Instance);

        private static async Task<List<string>> DrainQueueAsync(RunQueue queue)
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

        private sealed class ScanSeedIndex : IRunIndex
        {
            private readonly List<RunRecord> _records = [];

            public void Add(string runId, RunStatus status, string error)
                => _records.Add(new RunRecord
                {
                    RunId = runId,
                    Goal = "g",
                    WorkingDir = "w",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Status = status,
                    Error = error,
                });

            public void SetStatus(string runId, RunStatus status, string error)
            {
                var record = _records.Find(r => r.RunId == runId)!;
                record.Status = status;
                record.Error = error;
            }

            public IReadOnlyList<RunRecord> GetAll() => _records;

            public RunRecord Get(string runId) => _records.Find(r => r.RunId == runId);

            public RunRecord Register(string goal, string workingDir, string channelId = null, DomainContext domain = null, AQueen.Types.Enums.RunMode mode = AQueen.Types.Enums.RunMode.Governed, string projectId = null, AQueen.Types.Enums.RunSource? source = null, Guid? inboxMessageId = null, string idempotencyKey = null, string followsRunId = null, AQueen.Types.Enums.TaskKind kind = AQueen.Types.Enums.TaskKind.FixBug)
                => throw new NotSupportedException();

            public RunRecord FindByIdempotencyKey(string idempotencyKey) => throw new NotSupportedException();

            public bool MarkRunning(string runId) => throw new NotSupportedException();

            public bool Complete(string runId, Outcome outcome) => throw new NotSupportedException();

            public bool Fail(string runId, string error, RunStopReason stopReason, RunStatus? expected = null)
            {
                var record = Get(runId);
                if (record is null || (expected is { } status && record.Status != status))
                {
                    return false;
                }

                record.Status = RunStatus.Failed;
                record.Error = error;
                record.StopReason = stopReason;
                return true;
            }

            public bool MarkStopped(string runId, string reason, RunStopReason stopReason, RunStatus? expected = null) => throw new NotSupportedException();

            public bool MarkPaused(string runId, RunPause pause) => throw new NotSupportedException();

            public bool ResumePaused(string runId) => throw new NotSupportedException();

            // AB#882: counts as the real index does (no row, or at the cap: false).
            public bool TryCountResume(string runId, int maxResumes)
            {
                if (Get(runId) is not { } record || record.ResumeCount >= maxResumes)
                {
                    return false;
                }

                record.ResumeCount++;
                return true;
            }

            public bool RecordAcceptance(string runId, AQueen.Types.Acceptance.RunAcceptanceSummary summary, bool onlyIfUnrecorded = false) => throw new NotSupportedException();

            public bool RecordShip(string runId, RunShip ship, AQueen.Messages.ShipState? expected) => throw new NotSupportedException();
        }

        private IdeAnt BuildAnt(IModelGateway gateway, SpyEditFileHandler spyEdit, RunStore runStore)
            => BuildAnt(gateway, spyEdit, runStore, TimeProvider.System);

        private IdeAnt BuildAnt(IModelGateway gateway, SpyEditFileHandler spyEdit, RunStore runStore, TimeProvider clock)
        {
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                spyEdit,
                new RunTestsHandler(),
            ]);
            return new IdeAnt(gateway, dispatcher, runStore, clock);
        }

        private IdeAnt BuildAnt(IModelGateway gateway, SpyEditFileHandler spyEdit, RunStore runStore, IProcessLauncher launcher)
        {
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                spyEdit,
                new RunTestsHandler(),
            ]);
            return new IdeAnt(
                gateway, dispatcher, runStore, TimeProvider.System,
                new AllowAllApprovalGate(), new ApprovalOptions(),
                new CountingInputAwaiter("unused"), TimeSpan.FromMinutes(5),
                processLauncher: launcher);
        }

        private IdeAnt BuildAskOwnerAnt(IModelGateway gateway, IRunInputAwaiter awaiter, RunStore runStore)
        {
            // AskOwner never reaches the dispatcher, so an empty-handler dispatcher
            // is fine. The full ctor wires the counting awaiter so the loop can park
            // on it; a generous timeout keeps the synchronous fake from racing it.
            var dispatcher = new ActionDispatcher([]);
            return new IdeAnt(
                gateway, dispatcher, runStore, TimeProvider.System,
                new AllowAllApprovalGate(), new ApprovalOptions(),
                awaiter, TimeSpan.FromMinutes(5));
        }

        // Wires the real dispatcher (with the spy edit handler) plus a gated approval
        // policy (edit_file requires approval), so the loop consults the gate before
        // dispatching the edit — the seam exercised by the AB#574 replay test. The
        // dummy awaiter is never reached (the scripted model emits edit_file, not
        // ask_owner).
        private IdeAnt BuildApprovalAnt(IModelGateway gateway, SpyEditFileHandler spyEdit, IApprovalGate gate, RunStore runStore)
        {
            var dispatcher = new ActionDispatcher(
            [
                new ListFilesHandler(),
                new ReadFileHandler(),
                spyEdit,
                new RunTestsHandler(),
            ]);
            var options = new ApprovalOptions { RequireApprovalForActionKinds = [ActionKind.EditFile] };
            return new IdeAnt(
                gateway, dispatcher, runStore, TimeProvider.System,
                gate, options,
                new CountingInputAwaiter("unused"), TimeSpan.FromMinutes(5));
        }

        private ExecutionContract DurabilityContract(string workingDir, Ulid runId)
        {
            // The verify rule's ExitCodeCheck only compares the exit code, so a
            // cheap exit-0 command stands in for `dotnet test` — keeping the test
            // fast and free of fixture-build flakiness. Drop the file-unchanged
            // criteria/conditions so the single src edit cannot trip them.
            var baseContract = new AQueen.App.Engine.Deliberation.Planner().Plan(
                "make the failing test pass", workingDir, runId);
            return baseContract with
            {
                Environment = baseContract.Environment with { TestCommand = ExitZeroCommand },
                SuccessCriteria = [],
                FailureConditions = [],
                MaxSteps = 2,
            };
        }

        // Cross-platform exit-0 command available wherever these .NET tests run.
        private static string ExitZeroCommand => "dotnet --version";

        private const string OriginalSource =
            "namespace SampleProject;\n\npublic static class Calculator\n{\n    public static int Add(int x, int y) => x - y;\n}\n";

        private static readonly string FixedSource =
            OriginalSource.Replace("x - y", "x + y", StringComparison.Ordinal);

        // Scripted model: step 1 emits the real edit; thereafter text-stops. When
        // KillOnStep is set, the model call for that step throws to simulate a
        // process kill mid-run (after the prior steps' activities have journaled).
        private sealed class ScriptedGateway : IModelGateway
        {
            private readonly int? _killOnStep;

            public ScriptedGateway(int? killOnStep) => _killOnStep = killOnStep;

            public int LiveCallCount { get; private set; }
            public int FirstLiveStep { get; private set; } = -1;

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                LiveCallCount++;
                if (FirstLiveStep < 0)
                {
                    FirstLiveStep = request.StepNumber;
                }

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                if (request.StepNumber == 1)
                {
                    var input = new JsonObject
                    {
                        ["path"] = "src/Calculator.cs",
                        ["oldContent"] = OriginalSource,
                        ["newContent"] = FixedSource,
                    };
                    return Task.FromResult(ToolUseResponse("call-edit", "edit_file", input));
                }

                return Task.FromResult(TextResponse("Tests pass. Done."));
            }
        }

        // Wraps the real EditFileHandler so the test counts how many times the
        // side-effecting edit actually executes — the duplicate-side-effect probe.
        private sealed class SpyEditFileHandler : IActionHandler
        {
            private readonly EditFileHandler _inner = new();

            public int InvocationCount { get; private set; }

            public ActionKind Kind => ActionKind.EditFile;

            public Task<HandlerResult> ExecuteAsync(JsonElement input, ExecutionContract contract, CancellationToken ct)
            {
                InvocationCount++;
                return _inner.ExecuteAsync(input, contract, ct);
            }
        }

        // Scripted model: step 1 asks the owner; thereafter text-stops. When
        // KillOnStep is set, that step's model call throws to simulate a process
        // kill mid-run (after the prior steps' activities — including the owner
        // answer — have journaled).
        private sealed class AskOwnerGateway : IModelGateway
        {
            private readonly int? _killOnStep;

            public AskOwnerGateway(int? killOnStep) => _killOnStep = killOnStep;

            public int FirstLiveStep { get; private set; } = -1;

            public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
            {
                ArgumentNullException.ThrowIfNull(request);
                if (FirstLiveStep < 0)
                {
                    FirstLiveStep = request.StepNumber;
                }

                if (_killOnStep is { } kill && request.StepNumber == kill)
                {
                    throw new InvalidOperationException("simulated process kill mid-run");
                }

                if (request.StepNumber == 1)
                {
                    var input = new JsonObject { ["question"] = "Which option should I use?" };
                    return Task.FromResult(ToolUseResponse("call-ask", "ask_owner", input));
                }

                return Task.FromResult(TextResponse("Proceeding with the owner's answer. Done."));
            }
        }

        // Fake awaiter that records the owner's answer and counts how many times it
        // is prompted — the duplicate-prompt probe. Resolves synchronously so the
        // test needs no real Comms round-trip.
        private sealed class CountingInputAwaiter : IRunInputAwaiter
        {
            private readonly string _answer;

            public CountingInputAwaiter(string answer) => _answer = answer;

            public int CallCount { get; private set; }

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            {
                CallCount++;
                return Task.FromResult(_answer);
            }

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }

        // Fake awaiter whose await is "pending" when the process dies: it throws
        // instead of resolving, mirroring a kill that lands after the model chose
        // ask_owner but before any answer arrives — so nothing is journaled for the
        // ask_owner activity and resume must re-prompt live.
        private sealed class KillWhilePendingInputAwaiter : IRunInputAwaiter
        {
            public int CallCount { get; private set; }

            public Task<string> AwaitAnswerAsync(string runId, string question, TimeSpan timeout, CancellationToken ct)
            {
                CallCount++;
                throw new InvalidOperationException("simulated process kill while owner question pending");
            }

            public bool TryResolve(string runId, string answer) => false;

            public bool TryGetPendingQuestion(string runId, out string question)
            {
                question = null;
                return false;
            }
        }

        // Counts how many times the approval gate is consulted — the duplicate-request
        // probe for the AB#574 journaled-gate replay test. Returns a fixed decision.
        private sealed class CountingApprovalGate(ApprovalDecision decision) : IApprovalGate
        {
            public int CallCount { get; private set; }

            public Task<ApprovalDecision> RequestAsync(AgentAction action, ExecutionContract contract, CancellationToken ct)
            {
                CallCount++;
                return Task.FromResult(decision);
            }
        }

        private static ModelResponse ToolUseResponse(string toolCallId, string toolName, JsonObject input)
            => new(
                CallId: Ulid.New(),
                ModelId: "fake-model",
                Content:
                [
                    new TextBlock("Applying the fix."),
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

        // Controllable clock so the FIX-1 test can advance time past the original
        // deadline between passes. Each GetUtcNow auto-ticks a millisecond so that
        // within a pass consecutive steps record strictly increasing live-elapsed,
        // mirroring real wall-clock progression without a Stopwatch dependency.
        private sealed class ManualClock : TimeProvider
        {
            private DateTimeOffset _now;

            public ManualClock(DateTimeOffset start) => _now = start;

            public void Advance(TimeSpan by) => _now += by;

            public override DateTimeOffset GetUtcNow()
            {
                var snapshot = _now;
                _now += TimeSpan.FromMilliseconds(1);
                return snapshot;
            }
        }

        private static ModelUsage ZeroUsage() => new(
            InputTokens: 0, OutputTokens: 0,
            CacheReadTokens: 0, CacheCreationTokens: 0,
            Cost: new Money("USD", "0.000000"));
    }
}
