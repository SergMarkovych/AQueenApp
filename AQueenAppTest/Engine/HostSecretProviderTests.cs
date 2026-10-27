using System.Runtime.Versioning;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Tests.Mocks;
using AQueen.Tests.TestBase;
using AQueen.Types.Ids;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0024 D3: the ledger HMAC key resolves from the host-only store. The environment
    // variable stays a fallback, refused when GovernanceLanes:RunCodeIsolationAttested is set.
    [TestClass]
    public class HostSecretProviderTests
    {
        private const string LedgerKey = HmacLedgerChainSigner.KeyName;

        [TestMethod]
        public async Task TheLedgerKey_ComesFromTheStore_BeforeTheEnvironment()
        {
            // Setup
            var store = new InMemoryHostSecretStore().With(LedgerKey, "stored-key");
            var provider = new HostSecretProvider(store, refuseEnvironment: false, new FixedSecretProvider(LedgerKey, "env-key"));

            // Capture
            var key = await provider.GetSecretAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("stored-key", key);
        }

        [TestMethod]
        public async Task TheLedgerKey_FallsBackToTheEnvironment_WhenNotAttested()
        {
            // Setup
            var provider = new HostSecretProvider(new InMemoryHostSecretStore(), refuseEnvironment: false, new FixedSecretProvider(LedgerKey, "env-key"));

            // Capture
            var key = await provider.GetSecretAsync(LedgerKey, CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("env-key", key);
        }

        [TestMethod]
        public async Task TheLedgerKey_FromTheEnvironment_IsRefused_WhenAttested()
        {
            // Setup
            var provider = new HostSecretProvider(new InMemoryHostSecretStore(), refuseEnvironment: true, new FixedSecretProvider(LedgerKey, "env-key"));

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => provider.GetSecretAsync(LedgerKey, CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(thrown.Message, "RunCodeIsolationAttested");
            StringAssert.Contains(thrown.Message, "migrate-ledger-key.ps1");
        }

        [TestMethod]
        public async Task OtherSecrets_StillComeFromTheEnvironment_WhenAttested()
        {
            // Setup
            var provider = new HostSecretProvider(new InMemoryHostSecretStore(), refuseEnvironment: true, new FixedSecretProvider("ANTHROPIC_API_KEY", "model-key"));

            // Capture
            var key = await provider.GetSecretAsync("ANTHROPIC_API_KEY", CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("model-key", key);
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public async Task TheSigner_WorksFromTheDpapiStore_AndVerifiesALedgerSignedFromTheEnvironment()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("DPAPI is Windows-only.");
            }

            // Setup
            var root = Path.Combine(Path.GetTempPath(), $"aqueen-signer-{Guid.NewGuid():N}");
            try
            {
                const string Key = "same-key-bytes-0123456789";
                var runsRoot = Path.Combine(root, "runs");
                var runId = Ulid.New();
                var envSigned = new RunStore(runsRoot, new HmacLedgerChainSigner(new FixedSecretProvider(LedgerKey, Key)));
                await envSigned.AppendLedgerEntryAsync(LedgerEntries.For(runId, 1), CancellationToken.None).ConfigureAwait(false);
                await envSigned.AppendLedgerEntryAsync(LedgerEntries.For(runId, 2), CancellationToken.None).ConfigureAwait(false);
                var store = new DpapiHostSecretStore(Path.Combine(root, "secrets"));
                await store.WriteAsync(LedgerKey, Key, CancellationToken.None).ConfigureAwait(false);
                var fromStore = new HmacLedgerChainSigner(new HostSecretProvider(store, refuseEnvironment: true, new FixedSecretProvider(LedgerKey, "must-not-be-read")));

                // Retrieve
                var storeSigned = new RunStore(runsRoot, fromStore);
                await storeSigned.AppendLedgerEntryAsync(LedgerEntries.For(runId, 3), CancellationToken.None).ConfigureAwait(false);

                // Capture
                var entries = await storeSigned.ReadLedgerAsync(runId, CancellationToken.None).ConfigureAwait(false);

                // Assert
                Assert.AreEqual(3, entries.Count);
                Assert.IsTrue(entries.All(entry => entry.EntryHmac is not null));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            }
        }

        [TestMethod]
        public void AddAgentEngine_ResolvesSecretsThroughTheHostStore_AndGuardsTheKeySourceFirst()
        {
            // Setup
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["ModelGateway:Provider"] = "anthropic" }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddConfigurations(configuration);
            services.AddApplicationServices();

            // Retrieve
            services.AddAgentEngine(configuration);

            // Capture
            var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();

            // Assert
            Assert.AreEqual(typeof(HostSecretProvider), services.Single(d => d.ServiceType == typeof(ISecretProvider)).ImplementationType);
            Assert.IsTrue(services.Any(d => d.ServiceType == typeof(IHostSecretStore)));
            Assert.IsTrue(hosted.IndexOf(typeof(LedgerKeySourceStartupGuard)) >= 0);
            Assert.IsTrue(hosted.IndexOf(typeof(LedgerKeySourceStartupGuard)) < hosted.IndexOf(typeof(LiveCompilerStartupGuard)),
                "The key-source guard runs before anything that reads the key.");
        }
    }

    [TestClass]
    public class LedgerKeySourceStartupGuardTests
    {
        private const string LedgerKey = HmacLedgerChainSigner.KeyName;

        [TestMethod]
        public async Task Attested_WithTheKeyInTheEnvironment_StopsStartup()
        {
            // Setup
            var guard = Guard(attested: true, new InMemoryHostSecretStore().With(LedgerKey, "stored"), environmentKey: "env", new WarningLogger());

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => guard.StartAsync(CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(thrown.Message, "GovernanceLanes:RunCodeIsolationAttested=true");
            StringAssert.Contains(thrown.Message, LedgerKey);
        }

        [TestMethod]
        public async Task Attested_WithoutAStoredKey_StopsStartup()
        {
            // Setup
            var guard = Guard(attested: true, new InMemoryHostSecretStore(), environmentKey: null, new WarningLogger());

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => guard.StartAsync(CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(thrown.Message, "host-only store");
        }

        [TestMethod]
        public async Task Attested_WithOnlyTheStoredKey_Starts()
        {
            // Setup
            var logger = new WarningLogger();
            var guard = Guard(attested: true, new InMemoryHostSecretStore().With(LedgerKey, "stored"), environmentKey: null, logger);

            // Retrieve
            await guard.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, logger.Warnings.Count);
        }

        [TestMethod]
        public async Task NotAttested_WithOnlyTheEnvironmentKey_Starts_AndWarnsToMigrate()
        {
            // Setup
            var logger = new WarningLogger();
            var guard = Guard(attested: false, new InMemoryHostSecretStore(), environmentKey: "env", logger);

            // Retrieve
            await guard.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(logger.Warnings.Single(), "migrate-ledger-key.ps1");
        }

        [TestMethod]
        public async Task NotAttested_WithBothSources_Starts_AndWarnsThatTheEnvironmentCopyRemains()
        {
            // Setup
            var logger = new WarningLogger();
            var guard = Guard(attested: false, new InMemoryHostSecretStore().With(LedgerKey, "stored"), environmentKey: "env", logger);

            // Retrieve
            await guard.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(logger.Warnings.Single(), "still set");
        }

        [TestMethod]
        public async Task NotAttested_WithNeitherSource_StartsSilently()
        {
            // Setup
            var logger = new WarningLogger();
            var guard = Guard(attested: false, new InMemoryHostSecretStore(), environmentKey: null, logger);

            // Retrieve
            await guard.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, logger.Warnings.Count);
        }

        [TestMethod]
        public async Task Attested_WithTheKeyInTheUserScope_StopsStartup_EvenWhenTheProcessEnvironmentIsClean()
        {
            // Setup: a shell started before the HKCU variable was set passes the process check.
            var persisted = new InMemoryUserEnvironmentVariables().With(LedgerKey, "hkcu-key");
            var guard = Guard(attested: true, new InMemoryHostSecretStore().With(LedgerKey, "stored"), environmentKey: null, new WarningLogger(), persisted);

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => guard.StartAsync(CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(thrown.Message, "User");
            StringAssert.Contains(thrown.Message, "migrate-ledger-key.ps1");
        }

        [TestMethod]
        public async Task Attested_WithTheKeyInTheMachineScope_StopsStartup()
        {
            // Setup
            var persisted = new InMemoryUserEnvironmentVariables().WithMachine(LedgerKey, "hklm-key");
            var guard = Guard(attested: true, new InMemoryHostSecretStore().With(LedgerKey, "stored"), environmentKey: null, new WarningLogger(), persisted);

            // Capture
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => guard.StartAsync(CancellationToken.None)).ConfigureAwait(false);

            // Assert
            StringAssert.Contains(thrown.Message, "Machine");
        }

        [TestMethod]
        public async Task NotAttested_NeverReadsThePersistedScopes()
        {
            // Setup
            var persisted = new ThrowingPersistedEnvironment();
            var guard = Guard(attested: false, new InMemoryHostSecretStore().With(LedgerKey, "stored"), environmentKey: null, new WarningLogger(), persisted);

            // Retrieve
            await guard.StartAsync(CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.AreEqual(0, persisted.Reads);
        }

        private static LedgerKeySourceStartupGuard Guard(
            bool attested, IHostSecretStore store, string environmentKey, WarningLogger logger, IUserEnvironmentVariables persisted = null)
            => new(
                store,
                attested,
                name => string.Equals(name, LedgerKey, StringComparison.Ordinal) ? environmentKey : null,
                persisted ?? new InMemoryUserEnvironmentVariables(),
                logger);

        private sealed class ThrowingPersistedEnvironment : IUserEnvironmentVariables
        {
            public int Reads { get; private set; }

            public string Get(string name)
            {
                Reads++;
                throw new InvalidOperationException("The unattested guard must not read HKCU.");
            }

            public string GetMachine(string name)
            {
                Reads++;
                throw new InvalidOperationException("The unattested guard must not read HKLM.");
            }

            public void Remove(string name) => throw new InvalidOperationException("The guard never deletes.");
        }

        private sealed class WarningLogger : ILogger<LedgerKeySourceStartupGuard>
        {
            public List<string> Warnings { get; } = [];

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    Warnings.Add(formatter(state, exception));
                }
            }
        }
    }
}
