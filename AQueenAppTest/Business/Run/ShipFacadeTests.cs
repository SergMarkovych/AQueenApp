using AQueen.App.Business.Run;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
using AQueen.Messages;
using AQueen.Tests.TestBase;
using AQueen.Types.Enums;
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

        private ShipFolderGate _gate;
        private string _previousGlobalConfig;
        private string _previousNoSystem;

        [TestInitialize]
        public void Setup()
        {
            _repo = new ShipTestRepo();
            _runsRoot = Path.Combine(_repo.Root, "runs");
            _index = new InMemoryRunIndex(TimeProvider.System);
            _store = SignedRunStores.Create(_runsRoot);
            _gate = new ShipFolderGate();
            _facade = FacadeWith(ProcessLauncher.Shared);
            _repo.Write("src/a.txt", "a\n");
            _repo.Write("src/b.txt", "b\n");

            // Hermetic host git config: the machine's own system and global config (an
            // identity, core.autocrlf) must not leak into these tests. Tests run sequentially.
            _previousGlobalConfig = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
            _previousNoSystem = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");
            File.WriteAllText(GlobalConfigPath, string.Empty);
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", GlobalConfigPath);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        }

        [TestCleanup]
        public void Cleanup()
        {
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", _previousGlobalConfig);
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", _previousNoSystem);
            _repo.Dispose();
        }

        private string GlobalConfigPath => Path.Combine(_repo.Root, "global.gitconfig");

        private ShipFacade FacadeWith(IProcessLauncher launcher)
            => new(_index, _store, new Compensator(_store), _gate, launcher, TimeProvider.System, NullLogger<ShipFacade>.Instance);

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

        // AB#867 + AB#857: a file the agent made with create_file is one of the run's files, so
        // Keep commits it and lists it as Created.
        [TestMethod]
        public async Task Keep_CommitsAFileTheAgentMadeWithCreateFile()
        {
            // Arrange
            _repo.Init();
            var record = _index.Register(Goal, _repo.Repo);
            var runId = Ulid.Parse(record.RunId);
            Assert.IsTrue(_index.MarkRunning(record.RunId));
            await _repo.ApplyEditAsync(_store, runId, 1, "src/a.txt", "a fixed\n").ConfigureAwait(false);
            await _repo.ApplyEditAsync(_store, runId, 2, "src/d.txt", "d created\n", ActionKind.CreateFile).ConfigureAwait(false);
            Assert.IsTrue(_index.Complete(record.RunId, LedgerEntries.Outcome(runId, OutcomeResult.Success)));

            // Act
            var ship = await _facade.GetShipAsync(record.RunId).ConfigureAwait(false);
            var result = await _facade.KeepAsync(record.RunId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(ship.IsSuccess, ship.Error?.Message);
            CollectionAssert.AreEqual(
                new[] { "src/a.txt:Changed", "src/d.txt:Created" },
                ship.Value.Files.Select(f => $"{f.Path}:{f.Kind}").ToArray());
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            var committed = _repo.GitOut("show", "--name-only", "--format=", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            CollectionAssert.AreEquivalent(new[] { "src/a.txt", "src/d.txt" }, committed);
            Assert.AreEqual(string.Empty, _repo.GitOut("status", "--porcelain=v1"));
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
            Assert.AreEqual($"{Goal} (AQueen task {runId[..8]})", _repo.GitOut("log", "-1", "--format=%s"));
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
            CollectionAssert.AreEqual(new[] { ShipLedger.KeepStarted, ShipLedger.Kept }, events.Select(e => e.Event).ToArray());
            Assert.AreEqual(result.Value.Commit, events[^1].Payload.GetProperty("commit").GetString());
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

        // AB#867 + AB#857: a file the agent made with create_file is one of the run's files, so
        // Discard deletes it along with putting back the files it edited.
        [TestMethod]
        public async Task Discard_DeletesAFileTheAgentMadeWithCreateFile()
        {
            // Arrange
            _repo.Init();
            var record = _index.Register(Goal, _repo.Repo);
            var runId = Ulid.Parse(record.RunId);
            Assert.IsTrue(_index.MarkRunning(record.RunId));
            await _repo.ApplyEditAsync(_store, runId, 1, "src/a.txt", "a fixed\n").ConfigureAwait(false);
            await _repo.ApplyEditAsync(_store, runId, 2, "src/d.txt", "d created\n", ActionKind.CreateFile).ConfigureAwait(false);
            Assert.IsTrue(_index.Complete(record.RunId, LedgerEntries.Outcome(runId, OutcomeResult.Success)));

            // Act
            var result = await _facade.DiscardAsync(record.RunId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("a\n", _repo.Read("src/a.txt"));
            Assert.IsFalse(File.Exists(_repo.PathOf("src/d.txt")));
            Assert.AreEqual(string.Empty, _repo.GitOut("status", "--porcelain=v1"));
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

        // Critic round 2: the unfinished-Keep recovery reads the tip with `git log`. With
        // log.showSignature=true in repo config and a gpgsig header on that commit, git runs
        // gpg.program to verify it. The tip here is Keep's own commit re-written with a
        // signature header, as an agent with write access to the repo could leave it.
        [TestMethod]
        public async Task PlantedShowSignature_UnfinishedKeepRecoveryDoesNotRunGpgProgram()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var dying = FacadeWith(new ScriptedGitLauncher("commit", async (_, _, next) =>
            {
                await next().ConfigureAwait(false);
                throw new SimulatedHostDeathException();
            }));
            await TryAsync(() => dying.KeepAsync(runId, confirm: false)).ConfigureAwait(false);
            var branch = _repo.GitOut("symbolic-ref", "--short", "HEAD");
            var signed = SignedCopyOfHead();
            _repo.Git("update-ref", "refs/heads/" + branch, signed);
            _repo.Git("config", "log.showSignature", "true");
            _repo.Git("config", "gpg.program", _repo.Payload("gpg", passThroughStdin: false, exitCode: 1));

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(signed, result.Value.Commit);
            Assert.IsFalse(File.Exists(_repo.Marker), "the planted gpg.program ran as the host");
            _repo.TryGit(_repo.Repo, "log", "-1", "--format=%H", signed);
            Assert.IsTrue(File.Exists(_repo.Marker), "control: plain git log never verifies the signature, so the test proves nothing");
        }

        // HEAD's commit object with a (fake) gpgsig header after the committer line.
        private string SignedCopyOfHead()
        {
            var lines = ShipTestRepo.RunGit(_repo.Repo, "cat-file", "commit", "HEAD").Output.Split('\n').ToList();
            var committer = lines.FindIndex(l => l.StartsWith("committer ", StringComparison.Ordinal));
            lines.InsertRange(committer + 1, ["gpgsig -----BEGIN PGP SIGNATURE-----", " ", " iQEzBAABCAAdFiEEfakefakefakefakefakefakefakefakefake=", " -----END PGP SIGNATURE-----"]);
            var file = Path.Combine(_repo.Payloads, "signed-commit.txt");
            File.WriteAllText(file, string.Join('\n', lines));
            return _repo.GitOut("hash-object", "-t", "commit", "-w", ShipTestRepo.ShellPath(file));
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

        // ---- critic round 1: failed and resumed Discard ----

        // An editor, antivirus or sync client holding a file without delete sharing makes the
        // restore's replace fail. Discard answers with the file's name instead of throwing.
        [TestMethod]
        public async Task Discard_FileHeldOpenMidRestore_IsRefusedNamingIt_AndLeavesNoTempFile()
        {
            // Arrange
            RequireWindows();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            Result<RunShipMessage> result;

            // Act
            using (new FileStream(_repo.PathOf("src/a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);
            }

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipFilesEdited, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, "src/a.txt");
            Assert.AreEqual(0, Directory.EnumerateFiles(_repo.PathOf("src"), "*.comp.tmp", SearchOption.AllDirectories).Count());
            Assert.IsNull(_index.Get(runId).Ship);
        }

        // The repro: a Discard fails part way (file held open), the owner then edits a task file,
        // and Discards again. The resumed Discard must not overwrite that edit.
        [TestMethod]
        public async Task Discard_ResumedAfterAFailedRestore_RefusesAFileTheOwnerEditedSince()
        {
            // Arrange
            RequireWindows();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            using (new FileStream(_repo.PathOf("src/a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await TryAsync(() => _facade.DiscardAsync(runId, confirm: false)).ConfigureAwait(false);
            }

            _repo.Write("src/a.txt", "owner edit after the failed discard\n");

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipFilesEdited, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, "src/a.txt");
            Assert.AreEqual("owner edit after the failed discard\n", _repo.Read("src/a.txt"));
        }

        [TestMethod]
        public async Task Discard_ResumedAfterAFailedRestore_FinishesWhenNothingWasEdited()
        {
            // Arrange
            RequireWindows();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            using (new FileStream(_repo.PathOf("src/a.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await TryAsync(() => _facade.DiscardAsync(runId, confirm: false)).ConfigureAwait(false);
            }

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("a\n", _repo.Read("src/a.txt"));
            Assert.IsFalse(File.Exists(_repo.PathOf("src/c.txt")));
        }

        // ---- critic round 1: Keep is cancel-, timeout- and crash-safe ----

        // A client that disconnects after the branch exists must not leave the folder on an
        // empty task branch: from the branch on, Keep runs to the end.
        [TestMethod]
        public async Task Keep_RequestCancelledAfterTheBranchIsCreated_StillCommits()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            var facade = FacadeWith(new ScriptedGitLauncher("add", async (launch, ct, next) =>
            {
                await cts.CancelAsync().ConfigureAwait(false);
                return await next().ConfigureAwait(false);
            }));
            Result<RunShipMessage> result = null;

            // Act
            await TryAsync(async () => result = await facade.KeepAsync(runId, confirm: false, cts.Token).ConfigureAwait(false)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result?.IsSuccess == true, result?.Error?.Message ?? "Keep threw");
            Assert.AreEqual("aqueen/add-discount-codes-to-the-invoice", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            CollectionAssert.AreEquivalent(new[] { "src/a.txt", "src/c.txt" }, _repo.GitOut("show", "--name-only", "--format=", "HEAD").Split('\n'));
        }

        [TestMethod]
        public async Task Keep_GitTimesOutBeforeTheCommit_LeavesTheFolderAsItWas()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var facade = FacadeWith(new ScriptedGitLauncher("commit", (_, _, _) => Task.FromResult(ScriptedGitLauncher.TimedOut())));

            // Act
            var result = await facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipGitFailed, result.Error?.Code);
            Assert.AreEqual("main", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual(string.Empty, _repo.GitOut("branch", "--list", "aqueen/*"));
            Assert.AreEqual(" M src/a.txt\n?? src/c.txt", _repo.GitOut("status", "--porcelain=v1"));
        }

        // The host dies right after git committed: the retry adopts that commit (same branch,
        // base taken from the record of the started Keep) instead of failing forever.
        [TestMethod]
        public async Task Keep_HostDiesAfterTheCommit_RetryAdoptsIt()
        {
            // Arrange
            _repo.Init();
            var baseCommit = _repo.GitOut("rev-parse", "HEAD");
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var dying = FacadeWith(new ScriptedGitLauncher("commit", async (_, _, next) =>
            {
                await next().ConfigureAwait(false);
                throw new SimulatedHostDeathException();
            }));
            await TryAsync(() => dying.KeepAsync(runId, confirm: false)).ConfigureAwait(false);
            var committed = _repo.GitOut("rev-parse", "HEAD");

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("aqueen/add-discount-codes-to-the-invoice", result.Value.Branch);
            Assert.AreEqual("main", result.Value.BaseBranch);
            Assert.AreEqual(committed, result.Value.Commit);
            Assert.AreEqual(baseCommit, _repo.GitOut("rev-parse", "HEAD~1"));
            Assert.AreEqual("aqueen/add-discount-codes-to-the-invoice", _repo.GitOut("branch", "--list", "--format=%(refname:short)", "aqueen/*"));
        }

        // The host dies after the branch was created but before the commit: the retry goes
        // back to the base the started Keep recorded, never to the stray branch it is on.
        [TestMethod]
        public async Task Keep_HostDiesBeforeTheCommit_RetryStartsFromTheRecordedBase()
        {
            // Arrange
            _repo.Init();
            var baseCommit = _repo.GitOut("rev-parse", "HEAD");
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var dying = FacadeWith(new ScriptedGitLauncher("add", (_, _, _) => throw new SimulatedHostDeathException()));
            await TryAsync(() => dying.KeepAsync(runId, confirm: false)).ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("main", result.Value.BaseBranch);
            Assert.AreEqual("aqueen/add-discount-codes-to-the-invoice", result.Value.Branch);
            Assert.AreEqual(baseCommit, _repo.GitOut("rev-parse", "HEAD~1"));
        }

        // A client that goes away between switching back and deleting the branch must not leave
        // the task branch behind: from the first git step on, Discard of a kept task runs to the end.
        [TestMethod]
        public async Task DiscardKept_RequestCancelledBetweenSwitchAndDelete_StillDeletesTheBranch()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var kept = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            var facade = FacadeWith(new ScriptedGitLauncher("switch", async (launch, ct, next) =>
            {
                var outcome = await next().ConfigureAwait(false);
                await cts.CancelAsync().ConfigureAwait(false);
                return outcome;
            }));
            Result<RunShipMessage> result = null;

            // Act
            await TryAsync(async () => result = await facade.DiscardAsync(runId, confirm: false, cts.Token).ConfigureAwait(false)).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result?.IsSuccess == true, result?.Error?.Message ?? "Discard threw");
            Assert.AreEqual("main", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual(string.Empty, _repo.GitOut("branch", "--list", kept.Value.Branch));
            Assert.AreEqual(ShipState.Discarded, _index.Get(runId).Ship.State);
        }

        [TestMethod]
        public async Task DiscardKept_HostDiesBeforeTheDelete_RetryFinishesIt()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var kept = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);
            var dying = FacadeWith(new ScriptedGitLauncher("-D", (_, _, _) => throw new SimulatedHostDeathException()));
            await TryAsync(() => dying.DiscardAsync(runId, confirm: false)).ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("main", _repo.GitOut("symbolic-ref", "--short", "HEAD"));
            Assert.AreEqual(string.Empty, _repo.GitOut("branch", "--list", kept.Value.Branch));
        }

        [TestMethod]
        public async Task Keep_CommitCarriesTheRunTrailer()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual(runId, _repo.GitOut("log", "-1", "--format=%(trailers:key=AQueen-Run,valueonly)"));
        }

        [TestMethod]
        public async Task Keep_AnotherTaskStillWorksInTheFolder_IsRefused()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var other = _index.Register("another task", _repo.Repo);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(RunErrorCodes.ShipFolderBusy, result.Error?.Code);
            StringAssert.Contains(result.Error.Message, other.RunId[..8]);
        }

        // ---- critic round 1: the owner's host git settings ----

        // Git for Windows sets core.autocrlf=true in system config; a working tree checked out
        // with it has CRLF files over LF blobs. A one-line change must commit as one line.
        [TestMethod]
        public async Task Keep_HostAutocrlf_OneLineChangeCommitsAsOneLineWithAnLfBlob()
        {
            // Arrange
            await File.WriteAllTextAsync(GlobalConfigPath, "[core]\n\tautocrlf = true\n").ConfigureAwait(false);
            _repo.Write("src/lines.txt", "one\ntwo\nthree\n");
            _repo.Init();
            _repo.Write("src/lines.txt", "one\r\ntwo\r\nthree\r\n");
            var runId = await _repo.FinishedRunAsync(_index, _store, Goal, ("src/lines.txt", "one\r\nTWO\r\nthree\r\n")).ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("1\t1\tsrc/lines.txt", _repo.GitOut("diff", "--numstat", "HEAD~1", "HEAD"));
            Assert.AreEqual("one\nTWO\nthree\n", ShipTestRepo.RunGit(_repo.Repo, "cat-file", "blob", "HEAD:src/lines.txt").Output);
        }

        [TestMethod]
        public async Task Keep_HostGlobalIdentity_IsTheAuthor()
        {
            // Arrange
            await File.WriteAllTextAsync(GlobalConfigPath, "[user]\n\tname = Global Owner\n\temail = global@example.invalid\n").ConfigureAwait(false);
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsTrue(result.IsSuccess, result.Error?.Message);
            Assert.AreEqual("Global Owner <global@example.invalid>", _repo.GitOut("log", "-1", "--format=%an <%ae>"));
        }

        private static void RequireWindows()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Only Windows refuses to replace a file another handle holds without delete sharing.");
            }
        }

        // A step that may throw (the old behaviour, or a simulated host death); the test
        // asserts on the state it leaves.
        private static Task TryAsync<T>(Func<Task<T>> step) => TryAsync(async () => { _ = await step().ConfigureAwait(false); });

        private static async Task TryAsync(Func<Task> step)
        {
            try
            {
                await step().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or SimulatedHostDeathException or InvalidOperationException)
            {
                // Expected for the arrange step.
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

        // AB#888: a run recorded before run binding has ship records nothing ties to it, so Keep and
        // Discard stay refused; the refusal tells the owner where to settle the changes by hand.
        [TestMethod]
        public async Task Keep_LegacyUnboundRun_IsRefused_AndSaysWhereToKeepItByHand()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            await LegacyChains.RechainLedgerAsync(_store.RunDirectory(Ulid.Parse(runId)), SignedRunStores.LedgerSigner()).ConfigureAwait(false);
            var status = _repo.GitOut("status", "--porcelain=v1");

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.ShipRecordsUnverified, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "recorded before AB#888");
            StringAssert.Contains(result.Error.Message, "by hand");
            StringAssert.Contains(result.Error.Message, _repo.Repo);
            Assert.AreEqual(status, _repo.GitOut("status", "--porcelain=v1"), "nothing was changed");
        }

        [TestMethod]
        public async Task Discard_LegacyUnboundRun_IsRefused_AndSaysWhereToDiscardItByHand()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            await LegacyChains.RechainLedgerAsync(_store.RunDirectory(Ulid.Parse(runId)), SignedRunStores.LedgerSigner()).ConfigureAwait(false);

            // Act
            var result = await _facade.DiscardAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.ShipRecordsUnverified, result.Error.Code);
            StringAssert.Contains(result.Error.Message, "recorded before AB#888");
            StringAssert.Contains(result.Error.Message, _repo.Repo);
            Assert.AreEqual("a fixed\n", _repo.Read("src/a.txt"), "the run's edit is still there");
        }

        // AB#888: with a signer, a ledger whose lines are unsigned says nothing about which files
        // are the run's (its writes could be anyone's), so the run is not shipped.
        [TestMethod]
        public async Task Keep_LedgerStrippedOfItsSignatures_IsRefused()
        {
            // Arrange
            _repo.Init();
            var runId = await TaskRunAsync().ConfigureAwait(false);
            var path = Path.Combine(_store.RunDirectory(Ulid.Parse(runId)), "ledger.jsonl");
            var stripped = (await File.ReadAllLinesAsync(path).ConfigureAwait(false))
                .Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => System.Text.Json.JsonSerializer.Serialize(
                    System.Text.Json.JsonSerializer.Deserialize<ExecutionLedgerEntry>(line, AQueen.Types.Serialization.AQueenJson.Options) with { PrevHash = null, EntryHmac = null },
                    AQueen.Types.Serialization.AQueenJson.Options))
                .ToList();
            await File.WriteAllLinesAsync(path, stripped).ConfigureAwait(false);

            // Act
            var result = await _facade.KeepAsync(runId, confirm: false).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(RunErrorCodes.ShipRecordsUnverified, result.Error.Code);
        }

        // The run edits src/a.txt and creates src/c.txt.
        private Task<string> TaskRunAsync()
            => _repo.FinishedRunAsync(_index, _store, Goal, ("src/a.txt", "a fixed\n"), ("src/c.txt", "c new\n"));
    }
}
