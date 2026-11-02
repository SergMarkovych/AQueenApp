using System.Runtime.Versioning;
using AQueen.App.Business.Run;
using AQueen.App.Cli;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0024 D3 migration: read the key from the User environment, write it to the host-only
    // store, re-verify every chained ledger with the STORED key, and only then delete the
    // User variable. Every test uses an in-memory User environment and a temp DPAPI store, never
    // the owner's real HKCU or store.
    [TestClass]
    [SupportedOSPlatform("windows")]
    public class LedgerKeyMigrationTests
    {
        private const string LedgerKey = HmacLedgerChainSigner.KeyName;
        private const string Key = "the-owners-ledger-key-0123456789";

        private string _root;
        private string _runsRoot;
        private DpapiHostSecretStore _store;

        [TestInitialize]
        public void Setup()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("DPAPI is Windows-only.");
            }

            _root = Path.Combine(Path.GetTempPath(), $"aqueen-migrate-{Guid.NewGuid():N}");
            _runsRoot = Path.Combine(_root, "runs");
            _store = new DpapiHostSecretStore(Path.Combine(_root, "secrets"));
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (_root is null)
            {
                return;
            }

            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task Migrate_MovesTheKeyIntoTheStore_AndDeletesTheUserVariable()
        {
            // Setup
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Migrated, result.Outcome, result.Message);
            Assert.AreEqual(Key, await _store.ReadAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(user.Has(LedgerKey));
        }

        [TestMethod]
        public async Task ExistingLedgers_StillVerify_AfterMigration()
        {
            // Setup
            var older = await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var newer = await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);
            await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Retrieve
            var fromStore = new RunStore(_runsRoot, new HmacLedgerChainSigner(
                new HostSecretProvider(_store, refuseEnvironment: true, new FixedSecretProvider(LedgerKey, "must-not-be-read"))));

            // Capture
            var olderEntries = await fromStore.ReadLedgerAsync(older, CancellationToken.None).ConfigureAwait(false);
            var newerEntries = await fromStore.ReadLedgerAsync(newer, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, olderEntries.Count);
            Assert.AreEqual(2, newerEntries.Count);
        }

        [TestMethod]
        public async Task Migrate_AbortsAndDeletesNothing_WhenTheNewestLedgerDoesNotVerify()
        {
            // Setup: the ledger was signed with a different key than the one in HKCU.
            await WriteChainedLedgerAsync("a-different-key-that-signed-the-ledger").ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome);
            Assert.AreEqual(Key, user.Get(LedgerKey), "The User variable must survive a failed verification.");
            Assert.AreEqual(0, user.RemoveCalls);
            Assert.IsFalse(_store.Contains(LedgerKey), "The store write is rolled back, so the host is left as it was found.");
            StringAssert.Contains(result.Message, "verify");
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task Migrate_Aborts_WhenAnyChainedLedgerDoesNotVerify_WhateverItsWriteTime(bool plantedIsNewest)
        {
            // Setup: run code planted a ledger chained with ITS key and put that key in HKCU. The
            // owner's real ledgers were signed with the real key.
            const string AttackerKey = "attacker-chosen-key-0123456789";
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var planted = await WriteChainedLedgerAsync(AttackerKey).ConfigureAwait(false);
            File.SetLastWriteTimeUtc(
                Path.Combine(_runsRoot, planted.Value, "ledger.jsonl"),
                plantedIsNewest ? DateTime.UtcNow.AddHours(1) : DateTime.UtcNow.AddYears(-1));
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, AttackerKey);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome, result.Message);
            Assert.AreEqual(AttackerKey, user.Get(LedgerKey), "HKCU is untouched.");
            Assert.AreEqual(0, user.RemoveCalls);
            Assert.IsFalse(_store.Contains(LedgerKey), "The attacker's key is not left in the store.");
        }

        // AB#888: a ledger chained before run binding (legacy format) proves the key as well as a
        // run-bound one, so the migration verifies both.
        [TestMethod]
        public async Task Migrate_VerifiesLegacyAndRunBoundLedgers()
        {
            // Setup
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            await WriteLegacyLedgerAsync(Key).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Migrated, result.Outcome, result.Message);
            StringAssert.Contains(result.Message, "all 2 chained ledgers");
            Assert.IsFalse(user.Has(LedgerKey));
        }

        // A run resumed across the AB#754 upgrade: unsigned steps, then signed ones. The signed lines
        // prove the key; the unsigned prefix proves nothing and is not held against it.
        [TestMethod]
        public async Task Migrate_VerifiesALedgerWithAnUnsignedPrefix()
        {
            // Setup
            await WriteLegacyLedgerAsync(Key, unsignedPrefix: 2).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Migrated, result.Outcome, result.Message);
            Assert.IsFalse(user.Has(LedgerKey));
        }

        [TestMethod]
        public async Task Migrate_Aborts_WhenALedgerWithAnUnsignedPrefixWasSignedWithAnotherKey()
        {
            // Setup
            await WriteLegacyLedgerAsync("a-different-key-that-signed-the-ledger", unsignedPrefix: 2).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome, result.Message);
            Assert.AreEqual(Key, user.Get(LedgerKey));
            Assert.AreEqual(0, user.RemoveCalls);
        }

        [TestMethod]
        public async Task Migrate_Aborts_WhenALegacyLedgerDoesNotVerify()
        {
            // Setup: the legacy ledger was signed with a different key than the one in HKCU.
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            await WriteLegacyLedgerAsync("a-different-key-that-signed-the-ledger").ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome, result.Message);
            Assert.AreEqual(Key, user.Get(LedgerKey));
            Assert.AreEqual(0, user.RemoveCalls);
        }

        [TestMethod]
        public async Task Migrate_ReportsHowManyChainedLedgersVerified()
        {
            // Setup
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Migrated, result.Outcome, result.Message);
            StringAssert.Contains(result.Message, "all 3 chained ledgers");
        }

        [TestMethod]
        public async Task Migrate_IsIdempotent()
        {
            // Setup
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);
            var migration = new LedgerKeyMigration(_store, user);
            await migration.MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Retrieve
            var second = await migration.MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.AlreadyMigrated, second.Outcome, second.Message);
            Assert.AreEqual(Key, await _store.ReadAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false));
            Assert.AreEqual(1, user.RemoveCalls, "The second run deletes nothing.");
        }

        [TestMethod]
        public async Task Migrate_FinishesARunThatStoppedAfterTheStoreWrite()
        {
            // Setup: the store already holds the same key, the User variable is still there.
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            await _store.WriteAsync(LedgerKey, Key, CancellationToken.None).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Migrated, result.Outcome, result.Message);
            Assert.IsFalse(user.Has(LedgerKey));
        }

        [TestMethod]
        public async Task Migrate_Aborts_WhenTheStoreHoldsADifferentKey()
        {
            // Setup
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            await _store.WriteAsync(LedgerKey, "another-key", CancellationToken.None).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome);
            Assert.AreEqual(Key, user.Get(LedgerKey));
            Assert.AreEqual("another-key", await _store.ReadAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false), "A stored key is never overwritten.");
        }

        [TestMethod]
        public async Task Migrate_Aborts_WhenThereIsNoChainedLedgerToVerifyAgainst()
        {
            // Setup
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome);
            Assert.AreEqual(Key, user.Get(LedgerKey));
            Assert.IsFalse(_store.Contains(LedgerKey));
            StringAssert.Contains(result.Message, "--allow-no-ledger");
        }

        [TestMethod]
        public async Task Migrate_WithAllowNoLedger_MigratesOnTheStoreRoundTripAlone()
        {
            // Setup
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Migrated, result.Outcome, result.Message);
            Assert.AreEqual(Key, await _store.ReadAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false));
            Assert.IsFalse(user.Has(LedgerKey));
        }

        [TestMethod]
        public async Task Migrate_SkipsUnchainedLedgers()
        {
            // Setup: an older chained ledger, then a newer legacy (unchained) one.
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var legacyRun = Ulid.New();
            await new RunStore(_runsRoot).AppendLedgerEntryAsync(LedgerEntries.For(legacyRun, 1), CancellationToken.None).ConfigureAwait(false);
            File.SetLastWriteTimeUtc(Path.Combine(_runsRoot, legacyRun.Value, "ledger.jsonl"), DateTime.UtcNow.AddMinutes(5));
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Migrated, result.Outcome, result.Message);
        }

        [TestMethod]
        public async Task Migrate_Aborts_WhenNeitherSourceHoldsAKey()
        {
            // Setup
            var user = new InMemoryUserEnvironmentVariables();

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).MigrateAsync(_runsRoot, allowNoLedger: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome);
            StringAssert.Contains(result.Message, "init");
        }

        [TestMethod]
        public async Task Migrate_NeverPutsTheKeyInItsMessage()
        {
            // Setup
            await WriteChainedLedgerAsync("a-different-key-that-signed-the-ledger").ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);
            var migration = new LedgerKeyMigration(_store, user);

            // Retrieve
            var aborted = await migration.MigrateAsync(_runsRoot, allowNoLedger: false, CancellationToken.None).ConfigureAwait(false);
            var migrated = await migration.MigrateAsync(Path.Combine(_root, "no-runs"), allowNoLedger: true, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.IsFalse(aborted.Message.Contains(Key, StringComparison.Ordinal));
            Assert.IsFalse(migrated.Message.Contains(Key, StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task Init_GeneratesAKeyIntoTheStore_OnAFreshHost()
        {
            // Setup
            var user = new InMemoryUserEnvironmentVariables();

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).InitializeAsync(_runsRoot, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Initialized, result.Outcome, result.Message);
            var key = await _store.ReadAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false);
            Assert.IsTrue(key.Length >= 40, "A 32-byte random key, base64-encoded.");
            Assert.IsFalse(user.Has(LedgerKey), "Init never creates a User variable.");
        }

        [TestMethod]
        public async Task Init_Refuses_WhenTheUserVariableHoldsAKey()
        {
            // Setup
            var user = new InMemoryUserEnvironmentVariables().With(LedgerKey, Key);

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).InitializeAsync(_runsRoot, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome);
            Assert.IsFalse(_store.Contains(LedgerKey));
            StringAssert.Contains(result.Message, "migrate");
        }

        [TestMethod]
        public async Task Init_Refuses_WhenAChainedLedgerAlreadyExists()
        {
            // Setup: a new key would orphan every existing chained ledger.
            await WriteChainedLedgerAsync(Key).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables();

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).InitializeAsync(_runsRoot, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.Aborted, result.Outcome);
            Assert.IsFalse(_store.Contains(LedgerKey));
        }

        [TestMethod]
        public async Task Init_LeavesAnExistingStoredKeyAlone()
        {
            // Setup
            await _store.WriteAsync(LedgerKey, Key, CancellationToken.None).ConfigureAwait(false);
            var user = new InMemoryUserEnvironmentVariables();

            // Retrieve
            var result = await new LedgerKeyMigration(_store, user).InitializeAsync(_runsRoot, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(LedgerKeyMigrationOutcome.AlreadyMigrated, result.Outcome);
            Assert.AreEqual(Key, await _store.ReadAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false));
        }

        private async Task<Ulid> WriteChainedLedgerAsync(string key)
        {
            var runId = Ulid.New();
            var store = new RunStore(_runsRoot, new HmacLedgerChainSigner(new FixedSecretProvider(LedgerKey, key)));
            await store.AppendLedgerEntryAsync(LedgerEntries.For(runId, 1), CancellationToken.None).ConfigureAwait(false);
            await store.AppendLedgerEntryAsync(LedgerEntries.For(runId, 2), CancellationToken.None).ConfigureAwait(false);
            return runId;
        }

        private async Task<Ulid> WriteLegacyLedgerAsync(string key, int unsignedPrefix = 0)
        {
            var runId = Ulid.New();
            await LegacyChains.WriteLedgerAsync(
                Path.Combine(_runsRoot, runId.Value), new HmacLedgerChainSigner(new FixedSecretProvider(LedgerKey, key)), runId, unsignedPrefix: unsignedPrefix)
                .ConfigureAwait(false);
            return runId;
        }
    }

    // The owner-run CLI verb. Driven with the in-memory User environment and a temp store.
    [TestClass]
    [SupportedOSPlatform("windows")]
    public class LedgerKeyCommandTests
    {
        private const string Key = "cli-ledger-key-0123456789";

        private string _root;

        [TestInitialize]
        public void Setup()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("DPAPI is Windows-only.");
            }

            _root = Path.Combine(Path.GetTempPath(), $"aqueen-cli-{Guid.NewGuid():N}");
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (_root is null)
            {
                return;
            }

            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        [DataRow("ledger-key", true)]
        [DataRow("LEDGER-KEY", false)]
        [DataRow("--urls", false)]
        public void IsInvocation_MatchesOnlyTheVerb(string first, bool expected)
            => Assert.AreEqual(expected, LedgerKeyCommand.IsInvocation([first]));

        [TestMethod]
        public async Task Migrate_ReturnsZero_AndNeverPrintsTheKey()
        {
            // Setup
            var store = new DpapiHostSecretStore(Path.Combine(_root, "secrets"));
            var user = new InMemoryUserEnvironmentVariables().With(HmacLedgerChainSigner.KeyName, Key);
            using var output = new StringWriter();

            // Retrieve
            var exit = await LedgerKeyCommand.RunAsync(
                ["ledger-key", "migrate", "--runs-root", Path.Combine(_root, "runs"), "--allow-no-ledger"], DefaultRunsRoot(), store, user, output, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, exit, output.ToString());
            Assert.IsFalse(output.ToString().Contains(Key, StringComparison.Ordinal));
            Assert.IsFalse(user.Has(HmacLedgerChainSigner.KeyName));
        }

        [TestMethod]
        public async Task AnAbortedMigration_ReturnsOne()
        {
            // Setup
            var store = new DpapiHostSecretStore(Path.Combine(_root, "secrets"));
            var user = new InMemoryUserEnvironmentVariables().With(HmacLedgerChainSigner.KeyName, Key);
            using var output = new StringWriter();

            // Retrieve
            var exit = await LedgerKeyCommand.RunAsync(
                ["ledger-key", "migrate", "--runs-root", Path.Combine(_root, "runs")], DefaultRunsRoot(), store, user, output, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(1, exit);
            Assert.IsTrue(user.Has(HmacLedgerChainSigner.KeyName));
        }

        // AB#820: without --runs-root the verb works on the host's runs root, not its own "runs".
        [TestMethod]
        public async Task Migrate_WithoutRunsRoot_UsesTheHostRunsRoot()
        {
            // Setup
            var store = new DpapiHostSecretStore(Path.Combine(_root, "secrets"));
            var user = new InMemoryUserEnvironmentVariables().With(HmacLedgerChainSigner.KeyName, Key);
            using var output = new StringWriter();

            // Retrieve
            var exit = await LedgerKeyCommand.RunAsync(
                ["ledger-key", "migrate"], DefaultRunsRoot(), store, user, output, CancellationToken.None).ConfigureAwait(false);

            // Assert — it names the root first, then aborts: nothing to verify under it.
            Assert.AreEqual(1, exit);
            StringAssert.StartsWith(output.ToString(), $"Runs root: {DefaultRunsRoot().Real}{Environment.NewLine}");
        }

        [TestMethod]
        public async Task Migrate_WithRunsRoot_PrintsThatRootFirst()
        {
            // Setup
            var store = new DpapiHostSecretStore(Path.Combine(_root, "secrets"));
            var user = new InMemoryUserEnvironmentVariables().With(HmacLedgerChainSigner.KeyName, Key);
            var explicitRoot = Path.Combine(_root, "runs");
            using var output = new StringWriter();

            // Retrieve
            await LedgerKeyCommand.RunAsync(
                ["ledger-key", "migrate", "--runs-root", explicitRoot], DefaultRunsRoot(), store, user, output, CancellationToken.None).ConfigureAwait(false);

            // Assert
            StringAssert.StartsWith(output.ToString(), $"Runs root: {explicitRoot}{Environment.NewLine}");
        }

        // AB#820: the verb reads Runs:Root from the host's appsettings in its folder; unset, it
        // is "runs" under the current directory, like the host.
        [TestMethod]
        [DataRow(true, DisplayName = "Runs:Root configured")]
        [DataRow(false, DisplayName = "Runs:Root unset")]
        public void HostRunsRoot_ReadsTheHostsSetting(bool configured)
        {
            // Setup
            var contentRoot = Directory.CreateDirectory(Path.Combine(_root, "host")).FullName;
            var configuredRoot = Path.Combine(_root, "configured-runs");
            if (configured)
            {
                File.WriteAllText(
                    Path.Combine(contentRoot, "appsettings.json"),
                    System.Text.Json.JsonSerializer.Serialize(new { Runs = new { Root = configuredRoot } }));
            }

            // Retrieve
            var root = LedgerKeyCommand.HostRunsRoot(contentRoot, "AB820-test");

            // Assert
            var expected = configured ? configuredRoot : Path.Combine(Environment.CurrentDirectory, "runs");
            Assert.AreEqual(WorkingDirPolicy.RealPathOf(expected), root.Real);
        }

        [TestMethod]
        [DataRow("ledger-key")]
        [DataRow("ledger-key rotate")]
        [DataRow("ledger-key migrate --runs-root")]
        [DataRow("ledger-key migrate --bogus")]
        public async Task BadUsage_ReturnsTwo_AndTouchesNothing(string commandLine)
        {
            // Setup
            var store = new DpapiHostSecretStore(Path.Combine(_root, "secrets"));
            var user = new InMemoryUserEnvironmentVariables().With(HmacLedgerChainSigner.KeyName, Key);
            using var output = new StringWriter();

            // Retrieve
            var exit = await LedgerKeyCommand.RunAsync(commandLine.Split(' '), DefaultRunsRoot(), store, user, output, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(2, exit);
            Assert.IsTrue(user.Has(HmacLedgerChainSigner.KeyName));
            Assert.IsFalse(store.Contains(HmacLedgerChainSigner.KeyName));
            StringAssert.Contains(output.ToString(), "Usage");
        }

        private RunsRootPath DefaultRunsRoot()
            => RunsRootPath.Resolve(new RunsRootOptions { Root = Path.Combine(_root, "host-runs") });
    }
}
