using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Business.Run
{
    // ADR-0025 Phase 4 (AB#857 part 2): Keep and Discard against real git in temp repos.
    // The run's files come from its compensation log and ledger, so the owner's own
    // uncommitted changes in the same folder must never be committed, restored or touched.
    [TestClass]
    public class ShipFacadeTests
    {
        private const string Goal = "Add discount codes to the invoice";

        private ShipTestRepo _repo;
        private string _runsRoot;
        private InMemoryRunIndex _index;
        private RunStore _store;
        private ShipFacade _facade;

        [TestInitialize]
        public void Setup()
        {
            _repo = new ShipTestRepo();
            _runsRoot = Path.Combine(_repo.Root, "runs");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = SignedRunStores.Create(_runsRoot);
            _facade = new ShipFacade(_index, _store, new Compensator(_store), new ShipFolderGate(), ProcessLauncher.Shared, TimeProvider.System, NullLogger<ShipFacade>.Instance);
            _repo.Write("src/a.txt", "a\n");
            _repo.Write("src/b.txt", "b\n");
        }

        [TestCleanup]
        public void Cleanup() => _repo.Dispose();

        // ---- Keep ----

        [TestMethod]
        public async Task Keep_CommitsExactlyTheRunsChangedAndCreatedFiles()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            var committed = _repo.GitOut("show", "--name-only", "--format=", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            CollectionAssert.AreEquivalent(new[] { "src/a.txt", "src/c.txt" }, committed);
        }

        [TestMethod]
        public async Task Keep_LeavesTheOwnersOtherChangesUncommittedAndUntouched()
        {
            // Arrange
            _repo.Init();
            _repo.Write("src/b.txt", "owner edit\n");
            _repo.Write("notes.txt", "owner notes\n");
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(" M src/b.txt\n?? notes.txt", _repo.GitOut("status", "--porcelain=v1"));
            Assert.AreEqual("owner edit\n", _repo.Read("src/b.txt"));
            Assert.AreEqual("owner notes\n", _repo.Read("notes.txt"));
        }

        [TestMethod]
        public async Task Keep_LeavesTheFolderOnTheNewBranch_CreatedFromHead()
        {
            // Arrange
            _repo.Init();
            var baseCommit = _repo.GitOut("rev-parse", "HEAD");
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("aqueen/add-discount-codes-to-the-invoice", result.Value.Branch);
            Assert.AreEqual("main", result.Value.BaseBranch);
            Assert.AreEqual(result.Value.Branch, _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual(baseCommit, _repo.GitOut("rev-parse", "HEAD~1"));
            Assert.AreEqual(baseCommit, _repo.GitOut("rev-parse", "main"));
        }

        [TestMethod]
        public async Task Keep_CommitMessageNamesTheGoalAndTask_WithTheDefaultIdentity()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual($"{Goal} (AQueen task {runId[..8]})", _repo.GitOut("log", "-1", "--format=%B"));
            Assert.AreEqual("AQueen <aqueen@localhost>", _repo.GitOut("log", "-1", "--format=%an <%ae>"));
        }

        [TestMethod]
        public async Task Keep_UsesTheReposOwnIdentity_WhenSet()
        {
            // Arrange
            _repo.Init();
            _repo.Git("config", "user.name", "Repo Owner");
            _repo.Git("config", "user.email", "owner@example.invalid");
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("Repo Owner <owner@example.invalid>", _repo.GitOut("log", "-1", "--format=%cn <%ce>"));
        }

        [TestMethod]
        public async Task Keep_Twice_ReturnsTheSameBranch_AndCommitsOnce()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var first = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            var head = _repo.GitOut("rev-parse", "HEAD");

            // Act
            var second = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(second.IsSuccess, second.Error?.Message);
            Assert.AreEqual(first.Value.Branch, second.Value.Branch);
            Assert.AreEqual(first.Value.Commit, second.Value.Commit);
            Assert.AreEqual(head, _repo.GitOut("rev-parse", "HEAD"));
        }

        [TestMethod]
        public async Task Keep_BranchNameTaken_AddsTheShortRunId()
        {
            // Arrange
            _repo.Init();
            _repo.Git("branch", "aqueen/add-discount-codes-to-the-invoice");
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual($"aqueen/add-discount-codes-to-the-invoice-{runId[..8].ToLowerInvariant()}", result.Value.Branch);
        }

        [TestMethod]
        public async Task Keep_RecordsTheShipStateAndALedgerEvent()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            var ship = _index.Get(runId).Ship;
            Assert.AreEqual(ShipState.Kept, ship.State);
            Assert.AreEqual(result.Value.Branch, ship.Branch);
            var events = await _store.ReadShipEventsAsync(Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(ShipLedger.Kept, events.Single().Event);
            Assert.AreEqual(result.Value.Commit, events.Single().Payload.GetProperty("commit").GetString());
        }

        [TestMethod]
        public async Task Keep_TaskFileEditedByTheOwnerAfterTheTask_AsksFirst_AndCommitsNothing()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            _repo.Write("src/a.txt", "owner changed it after\n");

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipConfirmRequired, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, "src/a.txt");
            Assert.AreEqual("main", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
        }

        [TestMethod]
        public async Task Keep_TaskFileWithOwnerChangesFromBeforeTheTask_AsksFirst()
        {
            // Arrange
            _repo.Init();
            _repo.Write("src/a.txt", "owner edit before the task\n");
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipConfirmRequired, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, "src/a.txt");
        }

        [TestMethod]
        public async Task Keep_Confirmed_IncludesTheListedFiles()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            _repo.Write("src/a.txt", "owner changed it after\n");

            // Act
            var result = await _facade.KeepAsync(runId, confirm: true).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("owner changed it after", _repo.GitOut("show", "HEAD:src/a.txt"));
        }

        [TestMethod]
        public async Task Keep_DetachedHead_IsRefused()
        {
            // Arrange
            _repo.Init();
            _repo.Git("checkout", "-q", "--detach");
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipDetachedHead, result.Error?.Code);
            Assert.AreEqual(string.Empty, _repo.GitOut("branch", "--list", "aqueen/*"));
        }

        [TestMethod]
        public async Task Keep_NotAGitRepository_IsRefused()
        {
            // Arrange
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipNotGitRepo, result.Error?.Code);
        }

        [TestMethod]
        public async Task Keep_MergeInProgress_IsRefused()
        {
            // Arrange
            _repo.Init();
            await File.WriteAllTextAsync(Path.Combine(_repo.Repo, ".git", "MERGE_HEAD"), _repo.GitOut("rev-parse", "HEAD") + "\n").ConfigureAwait(false);
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipGitBusy, result.Error?.Code);
        }

        [TestMethod]
        public async Task Keep_RunStillActive_IsRefused()
        {
            // Arrange
            _repo.Init();
            var record = _index.Register(Goal, _repo.Repo);
            Assert.IsTrue(_index.MarkRunning(record.RunId));
            await _repo.ApplyEditAsync(_store, Ulid.Parse(record.RunId), 1, "src/a.txt", "a fixed\n").ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(record.RunId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipRunActive, result.Error?.Code);
        }

        [TestMethod]
        public async Task Keep_NothingChanged_IsRefused()
        {
            // Arrange
            _repo.Init();
            var runId = await _repo.FinishedRunAsync(_index, _store, Goal).ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipNothingChanged, result.Error?.Code);
        }

        [TestMethod]
        public async Task Keep_UnknownRun_IsNotFound()
        {
            // Act
            var result = await _facade.KeepAsync(Ulid.New().Value, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.NotFound, result.Error?.Code);
        }

        // ---- Discard (not kept) ----

        [TestMethod]
        public async Task Discard_RestoresByteIdenticalContent_AndDeletesCreatedFiles()
        {
            // Arrange
            byte[] original = [0xEF, 0xBB, 0xBF, (byte)'a', (byte)'\r', (byte)'\n', (byte)'b', (byte)'\r', (byte)'\n'];
            _repo.WriteBytes("src/a.txt", original);
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(_repo.PathOf("src/a.txt")).ConfigureAwait(false));
            Assert.IsFalse(File.Exists(_repo.PathOf("src/c.txt")));
        }

        [TestMethod]
        public async Task Discard_LeavesTheOwnersOtherChangesUntouched()
        {
            // Arrange
            _repo.Init();
            _repo.Write("src/b.txt", "owner edit\n");
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(" M src/b.txt", _repo.GitOut("status", "--porcelain=v1"));
        }

        [TestMethod]
        public async Task Discard_RecordsTheShipStateAndALedgerEvent()
        {
            // Arrange
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(ShipState.Discarded, _index.Get(runId).Ship.State);
            var events = await _store.ReadShipEventsAsync(Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false);
            CollectionAssert.AreEqual(new[] { ShipLedger.DiscardStarted, ShipLedger.Discarded }, events.Select(e => e.Event).ToArray());
        }

        [TestMethod]
        public async Task Discard_FileEditedByTheOwnerAfterTheTask_IsRefused_AndRestoresNothing()
        {
            // Arrange
            var runId = await TaskRunAsync().ConfigureAwait(false);
            _repo.Write("src/c.txt", "owner kept working on it\n");

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipFilesEdited, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, "src/c.txt");
            Assert.AreEqual("a fixed\n", _repo.Read("src/a.txt"));
            Assert.AreEqual("owner kept working on it\n", _repo.Read("src/c.txt"));
        }

        [TestMethod]
        public async Task Discard_Twice_ReturnsDiscarded()
        {
            // Arrange
            var runId = await TaskRunAsync().ConfigureAwait(false);
            await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Act
            var second = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(second.IsSuccess, second.Error?.Message);
            Assert.AreEqual(ShipState.Discarded, second.Value.State);
        }

        [TestMethod]
        public async Task Discard_RunThatAlreadyUndidItself_IsNothingChanged()
        {
            // Arrange
            var runId = await TaskRunAsync().ConfigureAwait(false);
            await new Compensator(_store).RollbackAsync(Ulid.Parse(runId), _repo.Repo, CancellationToken.None).ConfigureAwait(false);
            await _store.MarkCompensationStartedAsync(Ulid.Parse(runId), CancellationToken.None).ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipNothingChanged, result.Error?.Code);
        }

        // ---- Discard of a kept task ----

        [TestMethod]
        public async Task DiscardKept_SwitchesBackToTheBaseBranch_AndDeletesTheTaskBranch()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var kept = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("main", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual(string.Empty, _repo.GitOut("branch", "--list", kept.Value.Branch));
            Assert.AreEqual("a\n", _repo.Read("src/a.txt"));
            Assert.IsFalse(File.Exists(_repo.PathOf("src/c.txt")));
            Assert.AreEqual(ShipState.Discarded, _index.Get(runId).Ship.State);
        }

        [TestMethod]
        public async Task DiscardKept_BranchWithAnUpstream_AsksFirst_ThenDeletesOnlyTheLocalBranch()
        {
            // Arrange
            _repo.Init();
            var remote = Path.Combine(_repo.Root, "remote.git");
            Assert.IsTrue(_repo.TryGit(_repo.Root, "init", "-q", "--bare", remote));
            _repo.Git("remote", "add", "origin", ShipTestRepo.ShellPath(remote));
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var kept = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            _repo.Git("push", "-q", "-u", "origin", kept.Value.Branch);

            // Act
            var refused = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);
            var stillOnBranch = _repo.GitOut("symbolic-ref", "--short", "HEAD");
            var confirmed = await _facade.DiscardAsync(runId, confirm: true).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipConfirmRequired, refused.Error?.Code);
            Assert.AreEqual(kept.Value.Branch, stillOnBranch);
            Assert.IsTrue(confirmed.IsSuccess, confirmed.Error?.Message);
            Assert.AreEqual("main", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual(kept.Value.Commit, ShipTestRepo.RunGit(remote, "rev-parse", kept.Value.Branch).Output.Trim());
        }

        [TestMethod]
        public async Task DiscardKept_OtherUncommittedChanges_AsksFirst_ThenCarriesThemBack()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            _repo.Write("src/b.txt", "owner edit\n");

            // Act
            var refused = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);
            var confirmed = await _facade.DiscardAsync(runId, confirm: true).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipConfirmRequired, refused.Error?.Code);
            Assert.IsTrue(confirmed.IsSuccess, confirmed.Error?.Message);
            Assert.AreEqual(" M src/b.txt", _repo.GitOut("status", "--porcelain=v1"));
        }

        [TestMethod]
        public async Task DiscardKept_KeepThatIncludedTheOwnersEdits_AsksFirst()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            _repo.Write("src/a.txt", "owner changed it after\n");
            await _facade.KeepAsync(runId, confirm: true).ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipConfirmRequired, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, "src/a.txt");
        }

        [TestMethod]
        public async Task DiscardKept_TaskFileEditedAfterKeep_IsRefused_AndStaysOnTheBranch()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var kept = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            _repo.Write("src/a.txt", "owner edit after keep\n");

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: true).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipFilesEdited, result.Error?.Code);
            Assert.AreEqual(kept.Value.Branch, _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual("owner edit after keep\n", _repo.Read("src/a.txt"));
        }

        [TestMethod]
        public async Task DiscardKept_BranchHasCommitsThatAreNotTheTasks_IsRefused()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var kept = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            _repo.Git("commit", "-q", "--allow-empty", "-m", "owner work");

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: true).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipBranchMoved, result.Error?.Code);
            Assert.AreEqual(kept.Value.Branch, _repo.GitOut("symbolic-ref", "--short", "HEAD"));
        }

        // ---- AB#850: repo-controlled programs never run ----

        // Keep (switch -c, add, commit) and Discard of the kept task (switch, branch -D) with a
        // planted program; then plain git as the control proves the plant was armed.
        [TestMethod]
        [DataRow("fsmonitor")]
        [DataRow("hooks")]
        [DataRow("filter")]
        [DataRow("gpg")]
        public async Task PlantedRepoProgram_KeepAndDiscardDoNotRunIt(string plant)
        {
            // Arrange
            if (plant == "filter")
            {
                _repo.Write(".gitattributes", "*.txt filter=evil\n");
            }

            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            Plant(plant);

            // Act
            var kept = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            var discarded = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(kept.IsSuccess, kept.Error?.Message);
            Assert.IsTrue(discarded.IsSuccess, discarded.Error?.Message);
            Assert.IsFalse(File.Exists(_repo.Marker), $"the planted {plant} ran as the host");
            Control(plant);
            Assert.IsTrue(File.Exists(_repo.Marker), "control: the planted payload never runs, so the test proves nothing");
        }

        private void Plant(string plant)
        {
            switch (plant)
            {
                case "fsmonitor":
                    _repo.Git("config", "core.fsmonitor", _repo.Payload("fsmonitor", passThroughStdin: false, exitCode: 1));
                    break;
                case "hooks":
                    _repo.Git("config", "core.hooksPath", _repo.HooksDirectory());
                    break;
                case "filter":
                    _repo.Git("config", "filter.evil.clean", _repo.Payload("clean", passThroughStdin: true, exitCode: 0));
                    _repo.Git("config", "filter.evil.smudge", _repo.Payload("smudge", passThroughStdin: true, exitCode: 0));
                    break;
                case "gpg":
                    _repo.Git("config", "commit.gpgSign", "true");
                    _repo.Git("config", "gpg.program", _repo.Payload("gpg", passThroughStdin: false, exitCode: 1));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(plant), plant, null);
            }
        }

        private void Control(string plant)
        {
            switch (plant)
            {
                case "fsmonitor":
                    _repo.TryGit(_repo.Repo, "status", "--porcelain");
                    break;
                case "filter":
                    _repo.Write("src/control.txt", "control\n");
                    _repo.TryGit(_repo.Repo, "add", "src/control.txt");
                    break;
                default:
                    _repo.TryGit(_repo.Repo, "commit", "-q", "--allow-empty", "-m", "control");
                    break;
            }
        }

        // ---- GET ship ----

        [TestMethod]
        public async Task GetShip_NotKeptYet_ListsTheTasksFilesByKind()
        {
            // Arrange
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.GetShipAsync(runId).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.IsNull(result.Value.State);
            CollectionAssert.AreEqual(
                new[] { "src/a.txt:Changed", "src/c.txt:Created" },
                result.Value.Files.Select(f => $"{f.Path}:{f.Kind}").ToArray());
        }

        // The run edits src/a.txt and creates src/c.txt.
        private Task<string> TaskRunAsync()
            => _repo.FinishedRunAsync(_index, _store, Goal, ("src/a.txt", "a fixed\n"), ("src/c.txt", "c new\n"));
    }
}
